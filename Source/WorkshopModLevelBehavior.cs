using System;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.Settlements.Workshops;
using TaleWorlds.Core;
using TaleWorlds.Library;

namespace WorkshopMod
{
    /// <summary>
    /// 工坊等级的**战役层载体**：负责存档同步 + 升级事务。
    ///
    /// 【为什么必须有这个 Behavior】等级要随存档走，而 `CampaignBehaviorBase.SyncData` 是原生的存档入口。
    ///   注册于 `WorkshopModSubModule.OnGameStart` 的**扩展点 A**（受「启用工坊扩展功能」总开关门控）。
    ///
    /// 【存档铁律（核心记忆「存档三件事」）】
    ///   · 只存 `Dictionary&lt;string,int&gt;`（原生已注册的容器，无需 TypeDefiner）；
    ///   · **读档前先 Clear**，防上一个档的等级残留到新档；
    ///   · 读档后 `Prune()` 清掉"世界里已不存在的工坊"的记录；
    ///   · 整段 try/catch，**绝不让异常冒泡坏档**；失败留日志。
    /// </summary>
    public class WorkshopModLevelBehavior : CampaignBehaviorBase
    {
        public override void RegisterEvents()
        {
            // 读档后再校验一次（SyncData 已做还原，这里补 Prune 与统计日志）
            CampaignEvents.OnGameLoadedEvent.AddNonSerializedListener(this, OnGameLoaded);

            // 【量具】每天打印一行工坊收益汇总（产出 / 收入 / 原料成本 / 日开支 / 净利）。
            //   ⚠️ 与城镇 tick 的先后顺序不保证 ⇒ 打印的是「自上次打印以来」的累计值（近似一天），与顺序无关。
            CampaignEvents.DailyTickEvent.AddNonSerializedListener(this, OnDailyTick);
        }

        /// <summary>
        /// 【量具】每日汇总一行账目。
        ///
        /// ⚠️ **刻意不受 MCM 调试开关门控**：维护者要拿它评估"利润到底够不够"，
        ///   而调试开关默认关闭 ⇒ 若受门控就会"看不到数据"。
        ///   它**一天最多一行**、当天没有工坊活动时探针内部直接跳过（不刷屏），属于状态级日志（`LogInfo` 永远输出）。
        /// </summary>
        private void OnDailyTick()
        {
            try
            {
                WorkshopModIncomeProbe.PrintAndReset();
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[量具] 每日收益汇总失败", ex);
            }
        }

        public override void SyncData(IDataStore dataStore)
        {
            try
            {
                if (dataStore.IsSaving)
                {
                    // 存的是**副本**（Snapshot 内部已 new 一份），避免存档器直接抓内部字典
                    int level = WorkshopModLevelTable.MaxLevel;   // 仅用于日志可读性，不入档
                    System.Collections.Generic.Dictionary<string, int> snapshot = WorkshopModLevelStore.Snapshot();
                    dataStore.SyncData(WorkshopModLevelStore.SaveDataKey, ref snapshot);
                    WorkshopModSubModule.LogInfo(string.Format(
                        "[等级] 存档写入 {0} 条工坊等级记录（最高等级上限 Lv.{1}）", snapshot.Count, level));

                    // 【出口补件】零头（不足一件的进度）—— **独立键** ⇒ 老键不动、老档照旧能读
                    System.Collections.Generic.Dictionary<string, float> creditSnapshot =
                        WorkshopModOutputCreditStore.Snapshot();
                    dataStore.SyncData(WorkshopModOutputCreditStore.SaveDataKey, ref creditSnapshot);
                    WorkshopModSubModule.LogInfo(string.Format(
                        "[出口补件] 存档写入 {0} 条零头记录", creditSnapshot.Count));
                    return;
                }

                if (dataStore.IsLoading)
                {
                    // ⚠️ 必须先清空：否则上一个档的记录会残留（MeritMod 栽过同类坑）
                    WorkshopModLevelStore.Clear();
                    WorkshopModOutputCreditStore.Clear();

                    System.Collections.Generic.Dictionary<string, int> loaded =
                        new System.Collections.Generic.Dictionary<string, int>();
                    bool hasData = false;
                    try
                    {
                        hasData = dataStore.SyncData(WorkshopModLevelStore.SaveDataKey, ref loaded);
                    }
                    catch (Exception exInner)
                    {
                        // 单键读取失败：按"这个档没我们的数据"处理，绝不坏档
                        WorkshopModSubModule.LogError("[等级] 读取存档键失败（按无数据继续）", exInner);
                        WorkshopModLevelStore.Clear();
                        WorkshopModOutputCreditStore.Clear();
                        return;
                    }

                    if (hasData && loaded != null && loaded.Count > 0)
                    {
                        WorkshopModLevelStore.Restore(loaded);
                    }
                    else
                    {
                        WorkshopModSubModule.LogInfo("[等级] 本存档没有工坊等级数据（老档 / 新档），全部按 Lv.1 处理");
                    }

                    // 【出口补件】零头：读失败也绝不坏档 —— 按"没有零头"继续
                    System.Collections.Generic.Dictionary<string, float> credits =
                        new System.Collections.Generic.Dictionary<string, float>();
                    bool hasCreditData = false;
                    try
                    {
                        hasCreditData = dataStore.SyncData(WorkshopModOutputCreditStore.SaveDataKey, ref credits);
                    }
                    catch (Exception exCredit)
                    {
                        WorkshopModSubModule.LogError("[出口补件] 读取存档键失败（按无零头继续）", exCredit);
                        WorkshopModOutputCreditStore.Clear();
                        return;
                    }

                    if (hasCreditData && credits != null && credits.Count > 0)
                    {
                        WorkshopModOutputCreditStore.Restore(credits);
                        WorkshopModSubModule.LogInfo(string.Format(
                            "[出口补件] 读档还原完成：{0} 条零头", WorkshopModOutputCreditStore.Count));
                    }
                    else
                    {
                        WorkshopModSubModule.LogInfo("[出口补件] 本存档没有零头数据（老档 / 新档），从 0 开始");
                    }
                }
            }
            catch (Exception ex)
            {
                // 绝不冒泡：坏档比丢等级严重得多
                WorkshopModSubModule.LogError("[等级] 存档同步失败（本次等级可能未持久化）", ex);
            }
        }

        private void OnGameLoaded(CampaignGameStarter starter)
        {
            try
            {
                WorkshopModLevelStore.Prune();
                WorkshopModSubModule.LogInfo(string.Format(
                    "[等级] 读档校验完成：有效记录 {0} 条", WorkshopModLevelStore.Count));
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[等级] 读档校验失败", ex);
            }
        }

        // ==================================================================
        // 升级事务（供 UI 调用）
        // ==================================================================

        /// <summary>
        /// **判据唯一出口**：这个工坊是不是"玩家的工坊"。
        ///
        /// ⚠️ 核心记忆铁律：同一概念若有多处判据，只改一处就会口径分裂且**零报错**。
        ///   ⇒ 取等级 / 算倍率 / 菜单可用性 / 升级执行**全部**走这一个方法，任何一处都不许自己判 `Owner == Hero.MainHero`。
        /// </summary>
        public static bool IsPlayerWorkshop(Workshop workshop)
        {
            try
            {
                if (workshop == null) return false;
                Hero owner = workshop.Owner;
                if (owner == null) return false;
                return owner == Hero.MainHero;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("判定玩家工坊失败（按否处理）", ex);
                return false;
            }
        }

        /// <summary>
        /// 试升级：失败时通过 <paramref name="failReason"/> 给出**玩家看得懂的中文原因**（供 UI 置灰提示 / 局内消息）。
        /// 成功时扣工坊资金、写等级、打局内消息与运行日志。
        ///
        /// ⚠️ **花费从「玩家金币」扣**（2026-09-28 维护者实测后指定；最初设计是扣工坊资金，已改）。
        ///   直接改 `Hero.MainHero.Gold` —— 与原生 `HandlePlayerWorkshopExpense`（`:737`）扣玩家钱的做法一致。
        ///   ⇒ 因为不动工坊的运营资金，**不再需要**「保留 `CapitalLowLimit` 下限」那层破产保护。
        /// </summary>
        public static bool TryUpgrade(Workshop workshop, out string failReason)
        {
            failReason = null;
            try
            {
                if (!WorkshopModSettings.EnableFeaturesCached)
                {
                    failReason = "工坊扩展功能已关闭（Mod 选项里可开启）";
                    return false;
                }
                if (!IsPlayerWorkshop(workshop))
                {
                    failReason = "这不是你的工坊";
                    return false;
                }

                int level = WorkshopModLevelStore.GetLevel(workshop);
                if (!WorkshopModLevelTable.CanUpgrade(level))
                {
                    failReason = string.Format("已经是最高等级 {0}", WorkshopModLevelTable.GetLevelText(level));
                    return false;
                }

                int cost = WorkshopModLevelTable.GetUpgradeCost(level);

                if (cost <= 0)
                {
                    failReason = "等级表异常（花费为 0），已跳过";
                    WorkshopModSubModule.LogInfo("[等级] 升级中止：" + failReason);
                    return false;
                }

                // ⚠️ 花费从**玩家金币**扣（维护者 2026-09-28 指定），不动工坊资金
                Hero player = Hero.MainHero;
                if (player == null)
                {
                    failReason = "取不到玩家角色，升级中止";
                    WorkshopModSubModule.LogInfo("[等级] " + failReason);
                    return false;
                }
                if (player.Gold < cost)
                {
                    failReason = string.Format("金币不足（需要 {0}，你只有 {1}）", cost, player.Gold);
                    return false;
                }

                // 扣钱 → 升级。顺序固定：先扣钱，写等级失败则**回滚金币**
                player.Gold -= cost;
                int newLevel = level + 1;
                bool saved = WorkshopModLevelStore.SetLevel(workshop, newLevel);
                if (!saved)
                {
                    // 写等级失败 ⇒ **回滚金币**（核心记忆：写失败必须回滚）
                    player.Gold += cost;
                    failReason = "等级数据写入失败，已退回金币（详见运行日志）";
                    WorkshopModSubModule.LogInfo("[等级] " + failReason);
                    return false;
                }

                string workshopName = workshop.Name != null ? workshop.Name.ToString() : workshop.Tag;
                float speedMult = WorkshopModLevelTable.GetSpeedMultiplier(newLevel);
                float incomeMult = WorkshopModLevelTable.GetIncomeMultiplier(newLevel);

                // 局内消息（玩家可见：如实写明两个倍率，避免"产出涨了钱没涨"被当成 bug）
                InformationManager.DisplayMessage(new InformationMessage(
                    string.Format("[工坊升级] {0} → {1}：产量 ×{2:F2}、收益 ×{3:F2}（花费 {4}）",
                        workshopName, WorkshopModLevelTable.GetLevelText(newLevel), speedMult, incomeMult, cost),
                    Colors.Green));

                WorkshopModSubModule.LogInfo(string.Format(
                    "[等级] 升级成功：{0} {1}→{2} 花费 {3}（玩家金币），产量 ×{4:F2}、收益 ×{5:F2}，玩家金币余 {6}",
                    workshopName, level, newLevel, cost, speedMult, incomeMult, player.Gold));
                return true;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("升级工坊失败", ex);
                failReason = "内部错误（详见运行日志）";
                return false;
            }
        }

        /// <summary>
        /// 给 UI 用的升级可用性查询（不产生副作用，只读）。
        /// 返回 true 时 <paramref name="okText"/> 是按钮悬浮提示，false 时是**置灰原因**。
        /// </summary>
        public static bool CanUpgradeForUi(Workshop workshop, out string okText)
        {
            okText = null;
            try
            {
                if (!WorkshopModSettings.EnableFeaturesCached)
                {
                    okText = "工坊扩展功能已关闭";
                    return false;
                }
                if (!IsPlayerWorkshop(workshop))
                {
                    okText = "这不是你的工坊";
                    return false;
                }
                int level = WorkshopModLevelStore.GetLevel(workshop);
                if (!WorkshopModLevelTable.CanUpgrade(level))
                {
                    okText = string.Format("已是最高等级 {0}", WorkshopModLevelTable.GetLevelText(level));
                    return false;
                }
                int cost = WorkshopModLevelTable.GetUpgradeCost(level);

                // 花费从玩家金币扣 ⇒ 可用性判据也看玩家金币
                Hero player = Hero.MainHero;
                if (player == null || player.Gold < cost)
                {
                    int have = player != null ? player.Gold : 0;
                    okText = string.Format("金币不足（需要 {0}，你只有 {1}）", cost, have);
                    return false;
                }
                okText = string.Format("升级到 {0}：花费 {1}（产量 ×{2:F2}、收益 ×{3:F2}）",
                    WorkshopModLevelTable.GetLevelText(level + 1), cost,
                    WorkshopModLevelTable.GetSpeedMultiplier(level + 1),
                    WorkshopModLevelTable.GetIncomeMultiplier(level + 1));
                return true;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("查询升级可用性失败", ex);
                okText = "状态异常（详见运行日志）";
                return false;
            }
        }
    }
}
