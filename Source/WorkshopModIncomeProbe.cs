using System;
using System.Text;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Settlements.Workshops;

namespace WorkshopMod
{
    /// <summary>
    /// 【量具】工坊收益探针：累计**当日**的产出 / 收入 / 原料成本 / **原料件数** / 停产次数，并**每天打印一行汇总**。
    ///
    /// 【它解决什么问题（2026-09-28）】
    ///   P1 落地时漏了量具 ⇒ 维护者反馈"利润不太够 / 赚到接近 500 就不动了"时，我们手上没有数字。
    ///   本探针就是那把尺子：跑一天游戏，日志里就有一行完整账目。
    ///
    /// 【2026-09-28 第一次实测后修正的两处】
    ///   ① **原料成本口径**：第一版成本探针**没限定"玩家自己的工坊"**，把 NPC 工坊的原料采购也算进来了
    ///      （收入侧有 `IsPlayerWorkshop` 限定、成本侧漏了）⇒ 出现"成本 18831 / 收入 803"这种失真数字。
    ///      现在成本探针同样只统计玩家工坊，且**直接按原生同一算法取价**（不再用 Capital 差值法）。
    ///   ② **新增"停产次数"**：实测发现"生产线日 13 / 产出只有 8~10 件"⇒ 大量工坊压根没在生产。
    ///      原生 `CanPlayerWorkshopProduceThisCycle` 返回 false 时**静默停产**（玩家只看到"工坊不动了"），
    ///      所以这里专门计数，直接回答"为什么不动"。
    ///
    /// 【2026-10-07 维护者要求"补个买料，看看情况"时补的两处】
    ///   ③ **新增「市场买料件数」** —— 回答"满级工坊一天到底吃掉几件原料"
    ///      （原始需求：改出口补件后，消耗是否真的回到原生 —— 原生陶器店 = 2 件/天，可对账）。
    ///   ④ ⚠️ **接上「仓库取料件数」** —— `AddWarehouseInput` 此前**全项目没有任何调用点**
    ///      ⇒ 汇总里那句"仓库取料 0 件"一直是**假数据**（不是"没取料"，是根本没接线）。
    ///      现在两条路都接了：走原生扣料的由量具 Postfix 记，被我们补丁接管的由补丁自己记。
    ///
    /// 【2026-10-07 维护者指出"日志信息不全，没打出玩家工坊类型/数量"后补的两处】
    ///   ⑤ **汇总带上「游戏日 + 距上次汇总的跨度」** —— 否则"生产线日 71"没法换算成天数，
    ///      而"每天消耗几件"必须除以天数才有意义。
    ///   ⑥ **首次汇总附一行「工坊清单」**：每间工坊的 定居点 · 类型 · 等级 · **该类型的生产线条数**，
    ///      外加"几间工坊 / 共几条线"合计。
    ///      ⚠️ 为什么必须打条数：**不同工坊类型的生产线数差别极大** ——
    ///        陶器店 / 酿酒厂 / 制革厂 / 榨油厂 / 榨酒厂 / 亚麻纺织 / 丝绒纺织 / 银器店 = **1 条**；
    ///        羊毛纺织 = 2 条；**铁匠铺 = 9 条**；**木工坊 = 11 条**。
    ///      ⇒ "生产线日"的基数是「生产线条数 × 天数」，**不是「工坊数 × 天数」**，
    ///        不打清楚就没法把 71 换算成天数（不同组合能差 4 倍）。
    ///
    /// 【输出门控】汇总**刻意不受 MCM 调试开关控制**（否则维护者看不到数据）；
    ///   一天最多一行（清单只在首次附一行），当天没有任何工坊活动时自动跳过（不刷屏）。
    /// </summary>
    internal static class WorkshopModIncomeProbe
    {
        /// <summary>生产线条·日数（每条生产线每天走一次 `GetEffectiveConversionSpeedOfProduction`）</summary>
        private static int _productionLineTicks;

        /// <summary>卖给城镇的产出件数</summary>
        private static int _outputCount;

        /// <summary>原生结算金额合计（不含等级加成）</summary>
        private static int _incomeNative;

        /// <summary>等级加成金额合计</summary>
        private static int _incomeBonus;

        /// <summary>从城镇市场买原料花掉的钱（**只统计玩家工坊**）</summary>
        private static int _inputCost;

        /// <summary>从城镇市场买走的原料**件数**（只统计玩家工坊）—— 2026-10-07 新增</summary>
        private static int _marketInputCount;

        /// <summary>从仓库取走的原料件数（不计钱）</summary>
        private static int _warehouseInputCount;

        /// <summary>生产周期被原生门槛挡掉的次数（静默停产的次数）</summary>
        private static int _suspendedCount;

        /// <summary>累计打印次数</summary>
        private static int _printCount;

        /// <summary>上次汇总时的游戏日（`CampaignTime.Now.ToDays`）；&lt; 0 = 还没汇总过。跨汇总保留，用于算跨度。</summary>
        private static float _lastPrintDay = -1f;

        private static bool IsEmpty
        {
            get
            {
                return _productionLineTicks == 0 && _outputCount == 0 && _incomeNative == 0
                       && _incomeBonus == 0 && _inputCost == 0 && _marketInputCount == 0
                       && _warehouseInputCount == 0 && _suspendedCount == 0;
            }
        }

        /// <summary>生产线条·日 +1</summary>
        public static void AddProductionLineTick()
        {
            _productionLineTicks++;
        }

        /// <summary>
        /// 记一次「卖给城镇」的产出。
        /// <paramref name="native"/> = 原生结算金额；<paramref name="bonus"/> = 我们实际补出去的等级加成。
        /// </summary>
        public static void AddOutput(int native, int bonus)
        {
            try
            {
                _outputCount++;
                _incomeNative += native;
                _incomeBonus += bonus;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("收益探针 AddOutput 失败", ex);
            }
        }

        /// <summary>记一笔原料采购成本（从城镇市场买，只统计玩家工坊）</summary>
        public static void AddInputCost(int cost)
        {
            try
            {
                _inputCost += cost;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("收益探针 AddInputCost 失败", ex);
            }
        }

        /// <summary>记一笔「从城镇市场买走的原料**件数**」（只统计玩家工坊）。</summary>
        public static void AddMarketInput(int count)
        {
            try
            {
                if (count <= 0) return;
                _marketInputCount += count;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("收益探针 AddMarketInput 失败", ex);
            }
        }

        /// <summary>记一笔仓库取料（件数，不计钱）</summary>
        public static void AddWarehouseInput(int count)
        {
            try
            {
                if (count <= 0) return;
                _warehouseInputCount += count;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("收益探针 AddWarehouseInput 失败", ex);
            }
        }

        /// <summary>记一次"被原生门槛挡掉、静默停产"（`CanPlayerWorkshopProduceThisCycle` 返回 false）</summary>
        public static void AddSuspended()
        {
            try
            {
                _suspendedCount++;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("收益探针 AddSuspended 失败", ex);
            }
        }

        /// <summary>
        /// 打印一行完整账目并清零。格式刻意做成**可检索**（`[收益]` 前缀）且**一行写完**（方便直接贴给助手）。
        /// 首次汇总会**额外**跟一行 `[工坊清单]`（含类型与生产线条数）—— 见类注释 ⑥。
        /// </summary>
        public static void PrintAndReset()
        {
            try
            {
                if (IsEmpty) return;   // 当天没有任何工坊活动就不打（避免空跑刷屏）

                _printCount++;
                int expense = WorkshopModLevelTable.DailyExpenseOverride;
                int totalIncome = _incomeNative + _incomeBonus;
                int net = totalIncome - _inputCost - expense;
                int totalInput = _marketInputCount + _warehouseInputCount;

                // ⑤ 游戏日 + 跨度（读不到就整段省略 —— 日志问题绝不影响主流程）
                float nowDay = ReadNowDay();
                string spanText = "首段";
                if (nowDay >= 0f && _lastPrintDay >= 0f)
                {
                    float span = nowDay - _lastPrintDay;
                    spanText = (span > 0f) ? string.Format("{0:F1} 天", span) : "首段（换档 / 新战役）";
                }
                if (nowDay >= 0f) _lastPrintDay = nowDay;

                // ⑥ 玩家工坊规模（现算：生产线条数按工坊类型差别极大，不打清楚就没法换算天数）
                int workshopCount;
                int lineCount;
                string listText = BuildPlayerWorkshopList(out workshopCount, out lineCount);

                StringBuilder sb = new StringBuilder();
                sb.Append("[收益] 汇总第 ").Append(_printCount).Append(" 次");
                if (nowDay >= 0f)
                {
                    sb.Append("（游戏日 ").Append(nowDay.ToString("F1")).Append("，距上次 ").Append(spanText).Append("）");
                }
                sb.Append("：")
                  .Append("玩家工坊 ").Append(workshopCount).Append(" 间 / 生产线 ").Append(lineCount).Append(" 条")
                  .Append(" / 生产线日 ").Append(_productionLineTicks)
                  .Append(" / 产出 ").Append(_outputCount).Append(" 件")
                  .Append(" / 收入 ").Append(totalIncome)
                  .Append("（原生 ").Append(_incomeNative).Append(" + 等级加成 ").Append(_incomeBonus).Append("）")
                  .Append(" / 原料成本 ").Append(_inputCost)
                  .Append("（买料 ").Append(_marketInputCount).Append(" 件 + 仓库取料 ").Append(_warehouseInputCount)
                  .Append(" 件 = 总消耗 ").Append(totalInput).Append(" 件）")
                  .Append(" / 日开支 ").Append(expense)
                  .Append(" / 净利 ").Append(net)
                  .Append(" / 停产 ").Append(_suspendedCount).Append(" 次");

                WorkshopModSubModule.LogInfo(sb.ToString());

                // 清单只在首次汇总附一行（工坊买卖不频繁；之后的汇总里有"几间 / 几条线"也能看出变化）
                if (_printCount == 1 && !string.IsNullOrEmpty(listText))
                {
                    WorkshopModSubModule.LogInfo("[工坊清单] " + listText);
                }

                Reset();
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("收益探针打印失败", ex);
                Reset();
            }
        }

        /// <summary>读当前游戏日（`CampaignTime.Now.ToDays`）。没有战役时返回 -1（调用方据此省略这一段）。</summary>
        private static float ReadNowDay()
        {
            try
            {
                if (Campaign.Current == null) return -1f;
                return (float)CampaignTime.Now.ToDays;   // ⚠️ `ToDays` 是 **double**（编译期实测），显式转 float
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("收益探针读取游戏日失败", ex);
                return -1f;
            }
        }

        /// <summary>
        /// 现算「玩家自己的工坊」清单：`定居点 · 类型 Lv.N（X 条线，在补件）`，用 ` | ` 分隔。
        /// ⚠️ 用 `Hero.MainHero.OwnedWorkshops`（原生就是"玩家拥有的工坊"集合）⇒ 与 `IsPlayerWorkshop` 同口径。
        /// </summary>
        private static string BuildPlayerWorkshopList(out int workshopCount, out int lineCount)
        {
            workshopCount = 0;
            lineCount = 0;
            try
            {
                Hero player = Hero.MainHero;
                if (player == null || player.OwnedWorkshops == null) return null;

                StringBuilder sb = new StringBuilder();
                foreach (Workshop w in player.OwnedWorkshops)
                {
                    if (w == null) continue;
                    workshopCount++;

                    string town = (w.Settlement != null && w.Settlement.Name != null)
                        ? w.Settlement.Name.ToString() : "?";
                    string type = (w.WorkshopType != null && w.WorkshopType.Name != null)
                        ? w.WorkshopType.Name.ToString() : "?";
                    int lines = (w.WorkshopType != null && w.WorkshopType.Productions != null)
                        ? w.WorkshopType.Productions.Count : 0;
                    lineCount += lines;

                    int level = WorkshopModLevelStore.GetLevel(w);

                    if (sb.Length > 0) sb.Append(" | ");
                    sb.Append(town).Append(' ').Append(type)
                      .Append(" Lv.").Append(level)
                      .Append("（").Append(lines).Append(" 条线");
                    if (level > WorkshopModLevelTable.MinLevel) sb.Append("，在补件");
                    sb.Append("）");
                }
                return sb.ToString();
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("收益探针生成工坊清单失败", ex);
                return null;
            }
        }

        /// <summary>清零本轮累计（⚠️ **不重置** `_lastPrintDay` —— 它是跨汇总的"跨度基准"）</summary>
        public static void Reset()
        {
            _productionLineTicks = 0;
            _outputCount = 0;
            _incomeNative = 0;
            _incomeBonus = 0;
            _inputCost = 0;
            _marketInputCount = 0;
            _warehouseInputCount = 0;
            _suspendedCount = 0;
        }
    }
}
