using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.CampaignBehaviors;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.Settlements.Workshops;
using TaleWorlds.Core;
using WorkshopMod.Core;

namespace WorkshopMod
{
    /// <summary>
    /// 【按等级降低原料消耗】—— 实现方式是 **出口补件**（输入侧一行都不碰）。
    ///
    /// ==================== 一句话 ====================
    ///   转换速度已还原成原生（`WorkshopModWorkshopModel` 撤掉了等级倍率）
    ///   ⇒ **每天的生产周期数 = 原生** ⇒ **原料消耗精确等于原生**；
    ///   产量则在**出口**按等级补足到 ×A。
    ///   玩家可见效果：**产得更多（×A），料还是原来那么吃** ⇒ 相当于「耗料 −(1−1/A)」。
    ///
    /// ==================== 为什么挂这里最省 ====================
    ///   原生 `GetItemsToProduce`（`WorkshopsCampaignBehavior:820-842`）是"这一周期该产哪些件"的**唯一出处**，
    ///   两个生产周期方法都从它取件（玩家 `:610` / 名人 `:759`）。而它的返回值之后由原生 `:627-666` 收尾：
    ///     · 按 `StockProductionInWarehouseRatio` 分流仓库 / 市场（各自的进度累积、装不下转市场）
    ///     · `ProduceAnOutputToWarehouse` / `ProduceAnOutputToTown` 真正入库 / 结算
    ///       （**含本 mod 的杠杆 B 结算倍率** —— 它按件触发 ⇒ 我们补出来的件自动吃到加成）
    ///     · `OnItemProduced` 事件、`SkillLevelingManager` 经验
    ///   ⇒ 我们**只往返回的 List 里追加件**，其余全部由原生自动完成（零复刻、零口径分裂）。
    ///
    /// ==================== 为什么不去输入侧打折 ====================
    ///   在 `ConsumeInputFromTownMarket` / `ConsumeInputFromWarehouse` 上打折，要同时改
    ///   「判够料 / 算成本 / 实扣」三处（读的是同一份 `production.Inputs`），还会与已有两条补丁
    ///   （混合取料、修超扣）抢同一个方法；而"补产出"把整数问题挪到**输出侧**，
    ///   输入侧三处判据（够不够料 / 亏损保护 / 资本检查）**全部保持原生口径**。
    ///
    /// ==================== 零头（不足一件的部分） ====================
    ///   件数是整数 ⇒ 每周期只能补 `floor(件数 × (A−1))`，零头由 `WorkshopModOutputCreditStore` 跨周期记。
    ///   ⚠️ 不记零头会让**输出 1 件的配方一件都补不上**（详见那个类的注释）。
    ///
    /// ==================== 安全纪律 ====================
    ///   · **只服务玩家自己的工坊**（判据唯一出口 `WorkshopModLevelBehavior.IsPlayerWorkshop`）——
    ///     名人工坊也走 `:759` 调用本方法，必须挡；
    ///   · `GetItemsToProduce` 只在**生产真正要发生时**被调用（在 `:607` 的 `if (flag)` 之内）
    ///     ⇒ 停产不会攒零头（原生自己也不会攒）；
    ///   · 任何异常 ⇒ **一件都不补**（原生结果原样返回）+ 错误日志；
    ///   · 补件留**正面日志**：首次永远输出（保证"我跑到了"可见），之后受 MCM 调试开关门控；
    ///   · 热路径（每天每工坊几次）—— 日志只在**真的补了件**时打，且不拼串。
    /// </summary>
    internal static class WorkshopModOutputPatch
    {
        private static bool _applied;

        /// <summary>目标：`WorkshopsCampaignBehavior.GetItemsToProduce(Production, Workshop, out int)`（private 实例）</summary>
        private static MethodInfo _targetGetItems;

        /// <summary>反射造件用的原生私有方法：`GetRandomItem(ItemCategory, Town)`（按类别加权随机 + 随机修饰符）</summary>
        private static MethodInfo _methodGetRandomItem;

        /// <summary>"我跑到了"的正面日志只在**第一次**补件时强制输出（之后走调试开关）—— 防刷屏但绝不静默。</summary>
        private static bool _firstReportDone;

        /// <summary>反射造件失败只打一次日志（防热路径刷屏）。</summary>
        private static bool _randomItemErrorLogged;

        /// <summary>挂载（幂等）。失败只留日志，绝不抛给调用方。</summary>
        public static void Apply(Harmony harmony)
        {
            if (_applied) return;
            if (harmony == null)
            {
                WorkshopModSubModule.LogInfo("[出口补件] Harmony 实例为空，跳过");
                return;
            }

            try
            {
                Type t = typeof(WorkshopsCampaignBehavior);
                Type self = typeof(WorkshopModOutputPatch);

                // ⚠️⚠️ 找方法必须给**精确签名**：`out int income` 在反射里是 `T&`
                //    ⇒ 漏了 `MakeByRefType()` 时 `AccessTools.Method` 返回 null
                //    ⇒ **补丁静默挂不上、日志一行都没有**（本项目吃过这条亏）。
                _targetGetItems = AccessTools.Method(t, "GetItemsToProduce", new Type[]
                {
                    typeof(WorkshopType.Production),
                    typeof(Workshop),
                    typeof(int).MakeByRefType()
                });

                if (_targetGetItems == null)
                {
                    // 兜底：按名字取（游戏版本变更时签名可能变），但**必须核对参数个数**再挂
                    MethodInfo byName = AccessTools.Method(t, "GetItemsToProduce");
                    if (byName != null && byName.GetParameters().Length == 3)
                    {
                        _targetGetItems = byName;
                        WorkshopModSubModule.LogInfo(
                            "[出口补件] 精确签名未命中，已按名字兜底找到 GetItemsToProduce（参数个数 3）—— 请核对游戏版本");
                    }
                }

                _methodGetRandomItem = AccessTools.Method(t, "GetRandomItem", new Type[]
                {
                    typeof(ItemCategory),
                    typeof(Town)
                });

                if (_targetGetItems == null)
                {
                    WorkshopModSubModule.LogInfo("[出口补件] 找不到 GetItemsToProduce（产量提升将不生效，其余功能正常）");
                    return;
                }
                if (_methodGetRandomItem == null)
                {
                    WorkshopModSubModule.LogInfo("[出口补件] 找不到 GetRandomItem（无法造件，产量提升将不生效）");
                    return;
                }

                MethodInfo postfix = AccessTools.Method(self, "GetItemsToProducePostfix");
                if (postfix == null)
                {
                    WorkshopModSubModule.LogInfo("[出口补件] 找不到补丁方法 GetItemsToProducePostfix");
                    return;
                }

                harmony.Patch(_targetGetItems, postfix: new HarmonyMethod(postfix));

                _applied = true;
                WorkshopModSubModule.LogInfo(string.Format(
                    "[出口补件] 已挂载 1/1 个补丁（{0}.GetItemsToProduce ← Postfix）",
                    t.Name));
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[出口补件] 挂载失败（产量提升将不生效）", ex);
            }
        }

        /// <summary>卸载（幂等；精确 Unpatch 自己挂的目标，不动别人）。</summary>
        public static void Remove(Harmony harmony)
        {
            if (!_applied) return;
            try
            {
                if (harmony != null && _targetGetItems != null)
                {
                    harmony.Unpatch(_targetGetItems, HarmonyPatchType.All, harmony.Id);
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[出口补件] 卸载失败", ex);
            }
            finally
            {
                _targetGetItems = null;
                _methodGetRandomItem = null;
                _applied = false;
            }
        }

        // ==================================================================
        //  补件本体
        // ==================================================================

        /// <summary>
        /// Postfix：给"这一周期要产的件"追加 `件数 × (A−1)` 的零头所兑现的额外件（A = 等级产量倍率）。
        ///
        /// ⚠️ 参数名必须与原生一致（Harmony 按名字匹配）：`production` / `workshop` / `income`。
        /// ⚠️ `income` 是原生的 `out` 参数 ⇒ 我们补了件就必须补上它的收入，
        ///    否则原生的亏损保护判据（`CanPlayerWorkshopProduceThisCycle:709`）会比事实保守。
        /// </summary>
        private static void GetItemsToProducePostfix(
            object __instance,
            WorkshopType.Production production,
            Workshop workshop,
            ref List<EquipmentElement> __result,
            ref int income)
        {
            try
            {
                if (!WorkshopModSettings.EnableFeaturesCached) return;      // 总开关关 ⇒ 完全原生
                if (workshop == null || __result == null) return;

                // ⚠️ 名人工坊那条路（`:759`）也调本方法 ⇒ 必须挡掉，绝不介入 AI 经济
                if (!WorkshopModLevelBehavior.IsPlayerWorkshop(workshop)) return;

                int level = WorkshopModLevelStore.GetLevel(workshop);
                if (level <= WorkshopModLevelTable.MinLevel) return;        // Lv.1 = 原生（一件不加）

                // 产量倍率（沿用等级表里那一列；它现在作用于"出口件数"，不再作用于转换速度）
                float multiplier = WorkshopModLevelTable.GetSpeedMultiplier(level);
                float extraPerUnit = multiplier - 1.0f;
                if (extraPerUnit <= 0f) return;

                Settlement settlement = workshop.Settlement;
                Town town = (settlement != null) ? settlement.Town : null;
                if (town == null) return;

                if (production.Outputs == null || production.Outputs.Count == 0) return;

                int nativeCount = __result.Count;
                int addedCount = 0;
                int firstCategoryCredits = 0;      // 仅日志用：把零头按"厘"记，便于阅读

                for (int i = 0; i < production.Outputs.Count; i++)
                {
                    ItemCategory category = production.Outputs[i].Item1;
                    int unitCount = production.Outputs[i].Item2;
                    if (category == null || unitCount <= 0) continue;

                    // 零头 = 上一周期剩下的 + 本周期应得的
                    float credit = WorkshopModOutputCreditStore.GetCredit(workshop, category)
                                   + unitCount * extraPerUnit;

                    int guard = 0;
                    while (credit >= 1.0f && guard < 64)
                    {
                        guard++;
                        EquipmentElement made = MakeItem(__instance, category, town);
                        if (made.IsEmpty)
                        {
                            // 造不出来（类别里没有可选物品）⇒ **丢弃这次补件机会**，绝不空转
                            credit = 0f;
                            break;
                        }

                        __result.Add(made);
                        income += town.GetItemPrice(made, null, isSelling: true);   // 与原生 `:833` 同一算法
                        credit -= 1.0f;
                        addedCount++;
                    }

                    WorkshopModOutputCreditStore.SetCredit(workshop, category, credit);
                    if (i == 0) firstCategoryCredits = (int)(credit * 100f);
                }

                if (addedCount > 0)
                {
                    Report(workshop, level, nativeCount, addedCount, firstCategoryCredits);
                }
            }
            catch (Exception ex)
            {
                // 失败绝不影响游戏：原生结果原样返回
                WorkshopModSubModule.LogError("[出口补件] 追加产出失败（本周期按原生产出处理）", ex);
            }
        }

        /// <summary>
        /// 正面日志：**首次永远输出**（自证"补件真的跑到了"），之后受 MCM 调试开关门控。
        /// 不给量具就分不清"没执行"与"执行了但没补上"—— 所以这一行不能省。
        /// </summary>
        private static void Report(Workshop workshop, int level, int nativeCount, int addedCount, int remainderPercent)
        {
            try
            {
                string name = (workshop.Settlement != null && workshop.Settlement.Name != null)
                    ? workshop.Settlement.Name.ToString() : "?";
                string msg = string.Format(
                    "[出口补件] {0}：Lv.{1} 本周期原生 {2} 件 → 补 {3} 件（零头 {4}%）",
                    name, level, nativeCount, addedCount, remainderPercent);

                if (!_firstReportDone)
                {
                    _firstReportDone = true;
                    WorkshopModSubModule.LogInfo(msg + "（首次生效，之后本行按调试开关输出）");
                    return;
                }

                if (WorkshopModDebug.MasterEnabled)
                {
                    WorkshopModDebug.Log("出口补件", msg);
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[出口补件] 记录日志失败", ex);
            }
        }

        /// <summary>
        /// 造一件原生风格的产出（照 `GetRandomItem(category, town)`：按类别加权随机 + 随机修饰符）。
        /// ⚠️ 反射失败**不抛**：返回空 `EquipmentElement` ⇒ 调用方丢弃这次补件机会。
        /// </summary>
        private static EquipmentElement MakeItem(object behaviorInstance, ItemCategory category, Town town)
        {
            try
            {
                if (_methodGetRandomItem == null || behaviorInstance == null) return default(EquipmentElement);

                object raw = _methodGetRandomItem.Invoke(behaviorInstance, new object[] { category, town });
                if (raw is EquipmentElement) return (EquipmentElement)raw;
                return default(EquipmentElement);
            }
            catch (Exception ex)
            {
                if (!_randomItemErrorLogged)
                {
                    _randomItemErrorLogged = true;
                    WorkshopModSubModule.LogError("[出口补件] 调用原生 GetRandomItem 失败（本次不补件；不再重复记录）", ex);
                }
                return default(EquipmentElement);
            }
        }
    }
}
