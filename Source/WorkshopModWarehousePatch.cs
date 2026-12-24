using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.CampaignBehaviors;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.Settlements.Workshops;
using TaleWorlds.Core;
using TaleWorlds.Library;

namespace WorkshopMod
{
    /// <summary>
    /// 【仓库 / 原料 相关的三个可选功能】—— 全部由 MCM 开关控制，**默认全关**（不改原版手感）。
    ///
    /// ==================== 为什么补这几个（调研见 `内部方案文档\原生工坊商队系统调研.md` §十六） ====================
    /// 原生 `WorkshopsCampaignBehavior` 的三处行为：
    ///   ① `TickOneProductionCycleForPlayerWorkshop:584-626` + `DetermineItemRosterHasSufficientInputs:884-909`
    ///      ⇒ 原料是「**仓库 / 市场二选一**，且必须**一个来源一次凑齐**」：
    ///         仓库够 ⇒ 全用仓库（成本 0）；仓库不够 ⇒ **整个**回落市场；市场也不够 ⇒ **直接停产**。
    ///      ⇒ 于是"仓库有一点、市场没有"时工坊**干耗着**（玩家反馈就是这个）。
    ///      ⇒ 功能【混合取料】：仓库优先、**不足的部分自动从市场买**。
    ///   ② ⚠️ 原生 bug：`ConsumeInputFromWarehouse:684-704` 里算出了 `num2 = min(需要, 该堆有)`，
    ///      实际却写 `AddToCounts(item, -inputCount)` ⇒ **每个匹配堆叠都整份扣** ⇒ 同类物品分多堆时**超扣**。
    ///      ⇒ 功能【修仓库超扣】。
    ///   ③ 仓库容量是**模型全局值**（`DefaultWorkshopModel.WarehouseCapacity = 6000`），与工坊等级无关。
    ///      ⇒ 功能【容量随等级】：有效容量 = 6000 × **该定居点里玩家工坊的最高等级**（Lv.5 ⇒ 30000）。
    ///
    /// ==================== ⚠️ 关键设计：混合取料为什么打在【市场】那条路上 ====================
    /// 原生流程（`:584-626`）：
    ///   ```csharp
    ///   bool flag2 = IsGettingInputsFromWarehouse;
    ///   if (flag2) {
    ///       flag = DetermineItemRosterHasSufficientInputs(production, 仓库, town, out cost);
    ///       if (flag) cost = 0;          // ⚠️ 仓库够 ⇒ 成本记 0；如果我们让"仓库那条路"返回 true，
    ///       else flag2 = false;          //    原生就会把成本清零 ⇒ 原生的亏损保护【失效】！
    ///   }
    ///   if (!flag) flag = DetermineItemRosterHasSufficientInputs(production, 市场, town, out cost);  // ← 我们打这里
    ///   if (flag) { 消耗：flag2 ? 仓库 : 市场; ...生产... }
    ///   ```
    /// ⇒ **不能**让"仓库检查"返回 true（成本会被清零 ⇒ 工坊可能在亏本时还一直买料生产，等于悄悄改经济）。
    /// ⇒ 正确做法：**让"仓库检查"照原样失败**（`flag2 = false` ⇒ 走市场那条路），
    ///   把介入点放在**市场检查**上：市场单独不够、但"仓库 + 市场"够 ⇒ 返回 true
    ///   并把 `inputMaterialCost` 设成**需要从市场买的那部分**（原生的资本 / 亏损保护照常生效 ✓）。
    ///   随后原生会走 `ConsumeInputFromTownMarket` ⇒ 我们在那里接手：**先从仓库取、不足再从市场买**。
    ///
    /// ==================== 安全性 ====================
    ///   · 仓库与"混合"相关的原生方法**只在玩家工坊那条路上被调用**（名人工坊走市场那条 ⇒ 我们按
    ///     `IsPlayerWorkshop` 再挡一次，绝不介入 NPC 工坊）；
    ///   · 开关**全关时所有 Prefix 都直接 `return true` 放行原生** ⇒ 行为与纯原版完全一致；
    ///   · 热路径（每天每工坊几次）**不拼串、不写日志**；混合取料是"本来会停产"的救场路径 ⇒ 留一行正面日志（可检索）；
    ///   · 挂载/卸载走本项目惯例：**手动 `Apply` + 单独 try/catch**，卸载精确 `Unpatch`（不进 `PatchAll`）。
    /// ⚠️ 反射缓存：`GetWarehouseRoster(Settlement)` 是 private ⇒ 静态构造一次缓存（项目规范）。
    /// </summary>
    public static class WorkshopModWarehousePatch
    {
        private static bool _applied;

        private static MethodInfo _targetSufficient;
        private static MethodInfo _targetConsumeWarehouse;
        private static MethodInfo _targetConsumeMarket;
        private static MethodInfo _targetAtLimit;
        private static MethodInfo _targetCanFit;

        /// <summary>private `GetWarehouseRoster(Settlement)` 的缓存（拿不到就整条功能降级）。</summary>
        private static MethodInfo _getWarehouseRoster;

        /// <summary>`TickOneProductionCycleForPlayerWorkshop`（记"本周期上下文"用）。</summary>
        private static MethodInfo _targetTickPlayerWorkshop;

        // ==================================================================
        //  【兼容原生开关】当前生产周期的上下文
        //  ⚠️ 原生 `TickOneProductionCycleForPlayerWorkshop` 内部调用
        //     `DetermineItemRosterHasSufficientInputs(production, roster, town)` 时**不带 workshop**，
        //     我们无从知道"这个工坊有没有开【从仓库获取原材料】" ⇒ 只能在周期开始记下来、结束时清掉。
        //     （Campaign 结算是主线程单线程执行 ⇒ 静态字段安全；不混合逻辑本身也不跨帧。）
        // ==================================================================
        private static Workshop _tickWorkshop;
        private static bool _tickWarehouseAsInput;

        /// <summary>挂载补丁（幂等；失败只留日志，绝不抛给调用方）。</summary>
        public static void Apply(Harmony harmony)
        {
            if (_applied) return;
            if (harmony == null)
            {
                WorkshopModSubModule.LogInfo("[仓库补丁] Harmony 实例为空，跳过");
                return;
            }

            try
            {
                Type t = typeof(WorkshopsCampaignBehavior);
                Type self = typeof(WorkshopModWarehousePatch);

                _getWarehouseRoster = AccessTools.Method(t, "GetWarehouseRoster", new Type[] { typeof(Settlement) });
                if (_getWarehouseRoster == null)
                {
                    WorkshopModSubModule.LogInfo("[仓库补丁] 找不到 GetWarehouseRoster（混合取料将降级）");
                }

                _targetSufficient = AccessTools.Method(t, "DetermineItemRosterHasSufficientInputs");
                _targetConsumeWarehouse = AccessTools.Method(t, "ConsumeInputFromWarehouse");
                _targetConsumeMarket = AccessTools.Method(t, "ConsumeInputFromTownMarket");
                _targetAtLimit = AccessTools.Method(t, "IsWarehouseAtLimit");
                _targetCanFit = AccessTools.Method(t, "CanItemFitInWarehouse");
                _targetTickPlayerWorkshop = AccessTools.Method(t, "TickOneProductionCycleForPlayerWorkshop");

                int ok = 0;
                ok += PatchOne(harmony, self, _targetSufficient, "DetermineSufficientPrefix", "DetermineItemRosterHasSufficientInputs（混合取料·决策）");
                ok += PatchOne(harmony, self, _targetConsumeMarket, "ConsumeFromTownMarketPrefix", "ConsumeInputFromTownMarket（混合取料·消费）");
                ok += PatchOne(harmony, self, _targetConsumeWarehouse, "ConsumeFromWarehousePrefix", "ConsumeInputFromWarehouse（修超扣）");
                ok += PatchOne(harmony, self, _targetAtLimit, "IsWarehouseAtLimitPrefix", "IsWarehouseAtLimit（容量随等级）");
                ok += PatchOne(harmony, self, _targetCanFit, "CanItemFitInWarehousePrefix", "CanItemFitInWarehouse（容量随等级）");
                // 【兼容原生开关】只记上下文、绝不拦原生（见两个 _tick* 字段的注释）
                ok += PatchWithPostfix(harmony, self, _targetTickPlayerWorkshop,
                    "TickPlayerWorkshopPrefix", "TickPlayerWorkshopPostfix",
                    "TickOneProductionCycleForPlayerWorkshop（记原生开关上下文）");

                _applied = true;
                WorkshopModSubModule.LogInfo(string.Format(
                    "[仓库补丁] 已挂载 {0}/6 个补丁（混合取料 / 修超扣 / 容量随等级，均受 MCM 开关控制、默认全开）", ok));
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[仓库补丁] 挂载失败（相关功能降级）", ex);
            }
        }

        private static int PatchOne(Harmony harmony, Type self, MethodInfo target, string prefixName, string desc)
        {
            try
            {
                if (target == null)
                {
                    WorkshopModSubModule.LogInfo("[仓库补丁] 找不到 " + desc + "（该功能降级）");
                    return 0;
                }
                MethodInfo prefix = AccessTools.Method(self, prefixName);
                if (prefix == null)
                {
                    WorkshopModSubModule.LogInfo("[仓库补丁] 找不到补丁方法 " + prefixName);
                    return 0;
                }
                harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                return 1;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[仓库补丁] 挂载 " + desc + " 失败", ex);
                return 0;
            }
        }

        /// <summary>同时挂 Prefix + Postfix（用于"只记上下文、绝不拦原生"的那种补丁）。</summary>
        private static int PatchWithPostfix(Harmony harmony, Type self, MethodInfo target,
            string prefixName, string postfixName, string desc)
        {
            try
            {
                if (target == null)
                {
                    WorkshopModSubModule.LogInfo("[仓库补丁] 找不到 " + desc + "（该功能降级）");
                    return 0;
                }
                MethodInfo prefix = AccessTools.Method(self, prefixName);
                MethodInfo postfix = AccessTools.Method(self, postfixName);
                if (prefix == null || postfix == null)
                {
                    WorkshopModSubModule.LogInfo("[仓库补丁] 找不到补丁方法 " + prefixName + " / " + postfixName);
                    return 0;
                }
                harmony.Patch(target, prefix: new HarmonyMethod(prefix), postfix: new HarmonyMethod(postfix));
                return 1;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[仓库补丁] 挂载 " + desc + " 失败", ex);
                return 0;
            }
        }

        /// <summary>卸载补丁（精确 Unpatch 这些目标，不动别人）。</summary>
        public static void Remove(Harmony harmony)
        {
            if (!_applied) return;
            try
            {
                if (harmony != null)
                {
                    UnpatchOne(harmony, _targetSufficient);
                    UnpatchOne(harmony, _targetConsumeMarket);
                    UnpatchOne(harmony, _targetConsumeWarehouse);
                    UnpatchOne(harmony, _targetAtLimit);
                    UnpatchOne(harmony, _targetCanFit);
                    UnpatchOne(harmony, _targetTickPlayerWorkshop);
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[仓库补丁] 卸载失败", ex);
            }
            finally
            {
                _targetSufficient = null;
                _targetConsumeMarket = null;
                _targetConsumeWarehouse = null;
                _targetAtLimit = null;
                _targetCanFit = null;
                _targetTickPlayerWorkshop = null;
                _tickWorkshop = null;
                _tickWarehouseAsInput = false;
                _applied = false;
            }
        }

        private static void UnpatchOne(Harmony harmony, MethodInfo target)
        {
            if (target != null)
            {
                harmony.Unpatch(target, HarmonyPatchType.All, harmony.Id);
            }
        }

        // ==================================================================
        //  ② 容量随等级：IsWarehouseAtLimit / CanItemFitInWarehouse
        // ==================================================================

        /// <summary>仓库是否已满（原生只比 `WarehouseCapacity`；开启功能后按"各工坊容量相加"算）。</summary>
        private static bool IsWarehouseAtLimitPrefix(object __instance, Settlement settlement, ref bool __result)
        {
            try
            {
                if (!WorkshopModSettings.WarehouseCapacityByLevelCached) return true;   // 关 ⇒ 放行原生
                if (settlement == null) return true;

                int counted;
                int capacity = GetScaledCapacity(__instance, settlement, out counted);
                if (capacity <= 0) return true;                                        // 没接管 ⇒ 交给原生

                __result = GetWarehouseWeight(__instance, settlement) >= (float)capacity;
                return false;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[仓库容量] IsWarehouseAtLimit 补丁失败（按原生处理）", ex);
                return true;
            }
        }

        /// <summary>这一件能不能塞进仓库（原生只比 `WarehouseCapacity`；开启功能后按"各工坊容量相加"算）。</summary>
        private static bool CanItemFitInWarehousePrefix(object __instance, Settlement settlement, EquipmentElement equipmentElement, ref bool __result)
        {
            try
            {
                if (!WorkshopModSettings.WarehouseCapacityByLevelCached) return true;
                if (settlement == null) return true;

                int counted;
                int capacity = GetScaledCapacity(__instance, settlement, out counted);
                if (capacity <= 0) return true;

                float weight = GetWarehouseWeight(__instance, settlement) + equipmentElement.Weight;
                __result = weight <= (float)capacity;
                return false;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[仓库容量] CanItemFitInWarehouse 补丁失败（按原生处理）", ex);
                return true;
            }
        }

        /// <summary>
        /// 【2026-09-29 第三十二轮 · 维护者口径调整】该城镇的**有效仓库容量** =
        ///   **Σ（该城镇里【玩家自己的】每间工坊各自的容量）**，每间 = 原生基准容量 × 该工坊的等级。
        ///
        /// ⚠️ 两个口径要点（都是维护者 2026-09-29 明确指示）：
        ///   ① **各算各的、再相加**（旧口径是"取玩家工坊的最高等级"，多间会被合并掉）；
        ///   ② **只算玩家自己的工坊** —— 名人工坊不参与（既符合"升级只服务玩家"的既有口径，
        ///      也保证不会因为城镇里有多少间普通工坊而白送容量）。
        ///   例：玩家在城里有两间工坊，Lv.5 + Lv.2 ⇒ 30000 + 12000 = **42000**。
        ///
        /// 返回 &lt;= 0 表示"不用接管"（开关关 / 拿不到城镇 / 该城镇没有玩家的工坊）。
        /// `countedWorkshops` 输出参与计算的**玩家工坊间数**（界面显示用）。
        /// </summary>
        internal static int GetScaledCapacity(object behaviorInstance, Settlement settlement, out int countedWorkshops)
        {
            countedWorkshops = 0;
            try
            {
                if (settlement == null) return 0;
                if (!WorkshopModSettings.WarehouseCapacityByLevelCached) return 0;
                if (settlement.Town == null || settlement.Town.Workshops == null) return 0;

                // ⚠️ 用"原生基准容量"，**不要**读模型属性（模型从第三十轮起会按当前定居点放大 ⇒ 会双重放大）
                int baseCapacity = GetVanillaCapacitySafe();
                if (baseCapacity <= 0) return 0;

                int total = 0;
                int count = 0;
                foreach (Workshop w in settlement.Town.Workshops)
                {
                    if (!WorkshopModLevelBehavior.IsPlayerWorkshop(w)) continue;   // ⚠️ 只算玩家自己的工坊

                    int lv = WorkshopModLevelStore.GetLevel(w);
                    if (lv < WorkshopModLevelTable.MinLevel) lv = WorkshopModLevelTable.MinLevel;

                    total += baseCapacity * lv;
                    count++;
                }

                if (count == 0) return 0;
                countedWorkshops = count;
                return total;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[仓库容量] 计算仓库容量失败（按原生处理）", ex);
                return 0;
            }
        }

        /// <summary>**原生基准容量**（当前 = `DefaultWorkshopModel` 的 6000）。
        /// ⚠️⚠️ **绝不要改成读 `Campaign.Current.Models.WorkshopModel.WarehouseCapacity`** ——
        ///   从第二十九轮起，本 mod 的模型已经让那个属性**按"玩家当前所在定居点"放大**，
        ///   再读它就会**双重放大**（×等级 再 ×等级）。这里走模型的 `GetVanillaCapacity()`，直接拿 base 实现的值。
        /// </summary>
        internal static int GetVanillaCapacitySafe()
        {
            try
            {
                if (Campaign.Current == null) return 0;
                WorkshopModWorkshopModel ours = Campaign.Current.Models.WorkshopModel as WorkshopModWorkshopModel;
                if (ours != null) return ours.GetVanillaCapacity();
                // 本 mod 的模型没注册成功时（理论上不会）：退回读模型属性（此时它还没被放大）
                return Campaign.Current.Models.WorkshopModel.WarehouseCapacity;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[仓库容量] 读取原生基准容量失败", ex);
                return 0;
            }
        }

        /// <summary>仓库当前重量（走公开接口 `IWorkshopWarehouseCampaignBehavior`）。</summary>
        private static float GetWarehouseWeight(object behaviorInstance, Settlement settlement)
        {
            IWorkshopWarehouseCampaignBehavior b = behaviorInstance as IWorkshopWarehouseCampaignBehavior;
            if (b == null) return 0f;
            return b.GetWarehouseItemRosterWeight(settlement);
        }

        // ==================================================================
        //  ① 混合取料：决策（打在市场那条路上）
        // ==================================================================

        // ==================================================================
        //  【兼容原生开关】上下文记录（Prefix + Postfix，只记不拦）
        // ==================================================================

        /// <summary>
        /// 记录"本生产周期"的工坊 + 原生「从仓库获取原材料」开关状态。
        /// ⚠️ 只记上下文，**永远 `return true`**（绝不影响原生流程）。
        /// </summary>
        private static bool TickPlayerWorkshopPrefix(object __instance, Workshop workshop)
        {
            try
            {
                _tickWorkshop = workshop;
                _tickWarehouseAsInput = IsNativeWarehouseInputOn(__instance, workshop);
            }
            catch (Exception ex)
            {
                _tickWorkshop = null;
                _tickWarehouseAsInput = false;      // 拿不准 ⇒ 本周期不混合，退回原生
                WorkshopModSubModule.LogError("[混合取料] 记录原生开关状态失败（本周期不混合）", ex);
            }
            return true;
        }

        /// <summary>周期结束清上下文（避免过期状态被下一个调用者读到）。</summary>
        private static void TickPlayerWorkshopPostfix()
        {
            _tickWorkshop = null;
            _tickWarehouseAsInput = false;
        }

        /// <summary>
        /// 读原生【从仓库获取原材料】开关（走公开接口，不用反射 private）。
        /// 原生在 `TickOneProductionCycleForPlayerWorkshop:589` 读的就是它：
        /// 开 ⇒ 先看仓库、仓库能一次凑齐就全从仓库拿（成本 0）；关 ⇒ 只走市场。
        /// </summary>
        private static bool IsNativeWarehouseInputOn(object behaviorInstance, Workshop workshop)
        {
            try
            {
                IWorkshopWarehouseCampaignBehavior behavior = behaviorInstance as IWorkshopWarehouseCampaignBehavior;
                if (behavior == null || workshop == null) return false;
                return behavior.IsGettingInputsFromWarehouse(workshop);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[混合取料] 读取原生开关失败（按关闭处理）", ex);
                return false;
            }
        }

        /// <summary>
        /// 决策补丁：**只在"市场那条路"上介入**（见类注释里的流程说明）。
        /// 原生：市场单独不够 ⇒ 这一轮直接停产。
        /// 本补丁：市场不够但「仓库 + 市场」够 ⇒ 让这一轮照常生产，
        ///   并把 `inputMaterialCost` 设成**要从市场买的那部分**（原生的资本 / 亏损保护照常生效 ✓）。
        /// </summary>
        private static bool DetermineSufficientPrefix(
            object __instance, WorkshopType.Production production, ItemRoster itemRoster, Town town,
            out int inputMaterialCost, ref bool __result)
        {
            inputMaterialCost = 0;
            try
            {
                if (!WorkshopModSettings.MixedInputSourcingCached) return true;        // 关 ⇒ 放行原生
                if (itemRoster == null || town == null || town.Owner == null) return true;

                // ⚠️ 只接管【市场】那条路：roster 必须是 town.Owner.ItemRoster。
                //    仓库那条路必须原样失败（否则原生会把原料成本清零 ⇒ 亏损保护失效，见类注释）。
                if (!ReferenceEquals(itemRoster, town.Owner.ItemRoster)) return true;

                // ⚠️⚠️【兼容原生「从仓库获取原材料」开关（2026-09-29 第三十一轮）】
                //   玩家把这个开关**关掉** = "原料只用市场买" ⇒ 我们必须原样放行原生（只用市场、不混合），
                //   否则会偷偷掏仓库（还免费）⇒ 既无视玩家意图，又会让"市场其实不够"的那一轮照常生产。
                //   上下文由 `TickOneProductionCycleForPlayerWorkshop` 的 Prefix 记录（那方法里有 workshop，这里没有）。
                if (!_tickWarehouseAsInput) return true;

                // 市场单独够 ⇒ 原生就会返回 true，不用我们管
                int marketCost;
                if (DetermineSufficient(itemRoster, production, town, out marketCost)) return true;

                ItemRoster warehouse = GetWarehouseRoster(__instance, town.Settlement);
                if (warehouse == null) return true;

                // 仓库 + 市场 合起来够 ⇒ 接管：成本 = 要从市场买的那部分
                List<ItemRoster> two = new List<ItemRoster>(2);
                two.Add(warehouse);    // 先吃仓库（免费）
                two.Add(itemRoster);   // 不足的市场补（要花钱）

                int cost;
                if (!DetermineSufficientAcross(two, production, town, out cost)) return true;   // 合起来也不够 ⇒ 交原生（会停产）

                inputMaterialCost = cost;
                __result = true;
                return false;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[混合取料] 决策补丁失败（按原生处理）", ex);
                return true;
            }
        }

        // ==================================================================
        //  ① 混合取料：消费（整段接手 `ConsumeInputFromTownMarket`）
        // ==================================================================

        /// <summary>
        /// 消费补丁：玩家工坊走市场那条路时，**先从仓库取（免费）、不足再从市场买**。
        /// ⚠️ 只处理**玩家自己的工坊**（名人工坊原样走原生，绝不介入 AI 经济）。
        /// </summary>
        private static bool ConsumeFromTownMarketPrefix(
            object __instance, ItemCategory productionInput, int productionInputCount, Town town, Workshop workshop, bool effectCapital)
        {
            try
            {
                if (!WorkshopModSettings.MixedInputSourcingCached) return true;               // 关 ⇒ 放行原生
                if (workshop == null || town == null || productionInputCount <= 0) return true;
                if (!WorkshopModLevelBehavior.IsPlayerWorkshop(workshop)) return true;        // ⚠️ 绝不介入 NPC 工坊

                // ⚠️【兼容原生「从仓库获取原材料」开关】开关关掉 ⇒ 放行原生（只用市场买，绝不掏仓库）。
                //   （这里能拿到确切的 workshop，所以直接再向 behavior 问一次，避免上下文过期。）
                if (!_tickWarehouseAsInput || !IsNativeWarehouseInputOn(__instance, workshop)) return true;

                ItemRoster warehouse = GetWarehouseRoster(__instance, town.Settlement);

                int remaining = productionInputCount;
                int fromWarehouse = 0;

                // ① 先吃仓库（免费）
                if (warehouse != null)
                {
                    fromWarehouse = TakeFromWarehouse(warehouse, productionInput, remaining, workshop.Settlement);
                    remaining -= fromWarehouse;
                }

                // ② 不足的部分再从市场买
                int fromMarket = 0;
                if (remaining > 0)
                {
                    fromMarket = BuyFromTownMarket(town, productionInput, remaining, workshop, effectCapital);
                }

                // ⭐ 正面日志：这是"本来会停产"的救场路径，必须留痕（可检索）
                if (fromWarehouse > 0 || fromMarket > 0)
                {
                    WorkshopModSubModule.LogInfo(string.Format(
                        "[混合取料] {0}：从仓库取 {1} 件、从市场买 {2} 件（共需 {3}）",
                        workshop.Settlement != null && workshop.Settlement.Name != null
                            ? workshop.Settlement.Name.ToString() : "?",
                        fromWarehouse, fromMarket, productionInputCount));
                }

                // 【量具 · 2026-10-07】记件数 —— 本路径**整段接管**了原生扣料（原生方法体不执行）
                //   ⇒ 由我们记；量具 Postfix 那边用 `__runOriginal == false` 跳过，两边不会双计。
                WorkshopModIncomeProbe.AddMarketInput(fromMarket);
                WorkshopModIncomeProbe.AddWarehouseInput(fromWarehouse);

                return false;   // 已整段处理，不再走原生
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[混合取料] 消费补丁失败（转由原生处理）", ex);
                return true;
            }
        }

        // ==================================================================
        //  ③ 修原生超扣：整段接手 `ConsumeInputFromWarehouse`（不含混合逻辑）
        // ==================================================================

        /// <summary>
        /// 原生 bug：算出了 `num2 = min(需要, 该堆有)`，实扣却写 `-inputCount`，且每个匹配堆各扣一次。
        /// 本补丁按"每堆实际能取多少"扣，并如实派发 `OnItemConsumed`。
        /// </summary>
        private static bool ConsumeFromWarehousePrefix(object __instance, ItemCategory productionInput, int inputCount, Workshop workshop)
        {
            try
            {
                if (!WorkshopModSettings.FixWarehouseOverConsumptionCached) return true;   // 关 ⇒ 放行原生（保留原版行为）
                if (workshop == null || workshop.Settlement == null || inputCount <= 0) return true;

                ItemRoster warehouse = GetWarehouseRoster(__instance, workshop.Settlement);
                if (warehouse == null) return true;                                        // 取不到 ⇒ 交原生处理

                int taken = TakeFromWarehouse(warehouse, productionInput, inputCount, workshop.Settlement);
                if (taken < inputCount)
                {
                    WorkshopModSubModule.LogInfo(string.Format(
                        "[修超扣] 仓库实际只有 {0} 件（需要 {1}）—— 按实际数量扣除，不再整份多扣",
                        taken, inputCount));
                }

                // 【量具 · 2026-10-07】记仓库取料件数 —— 本路径**整段接管**了原生扣料（原生方法体不执行）
                //   ⇒ 由我们记；量具 Postfix 用 `__runOriginal == false` 跳过，两边不会双计。
                WorkshopModIncomeProbe.AddWarehouseInput(taken);

                return false;   // 已整段处理
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[修超扣] 补丁失败（转由原生处理）", ex);
                return true;
            }
        }

        // ==================================================================
        //  工具：取料 / 买东西 / 判定够不够
        // ==================================================================

        /// <summary>
        /// 从仓库按堆取 `need` 件 `category`（**每堆取 min(需要, 该堆有)** ⇒ 修掉原生超扣），
        /// 返回实际取到的件数。
        /// </summary>
        private static int TakeFromWarehouse(ItemRoster warehouse, ItemCategory category, int need, Settlement settlement)
        {
            int taken = 0;
            for (int i = 0; i < warehouse.Count && need > 0; i++)
            {
                ItemObject item = warehouse.GetItemAtIndex(i);
                if (item == null || item.ItemCategory != category) continue;

                int have = warehouse.GetElementNumber(i);
                if (have <= 0) continue;

                int take = MathF.Min(need, have);
                warehouse.AddToCounts(item, -take);
                need -= take;
                taken += take;
                CampaignEventDispatcher.Instance.OnItemConsumed(item, settlement, take);
            }
            return taken;
        }

        /// <summary>
        /// 从城镇市场买 `need` 件 `category`，返回实际买到几件。
        /// 取价与扣款【复刻原生 `ConsumeInputFromTownMarket`】——原生对一次采购只扣**单件价**
        /// （`workshop.ChangeGold(-itemPrice)`），这里保持同一口径，避免"混合取料比纯市场更贵"的怪事。
        /// </summary>
        private static int BuyFromTownMarket(Town town, ItemCategory category, int need, Workshop workshop, bool effectCapital)
        {
            if (town.Owner == null) return 0;
            ItemRoster market = town.Owner.ItemRoster;
            if (market == null) return 0;

            int idx = market.FindIndex(delegate (ItemObject x) { return x != null && x.ItemCategory == category; });
            if (idx < 0) return 0;

            ItemObject item = market.GetItemAtIndex(idx);
            if (item == null) return 0;

            int have = market.GetElementNumber(idx);
            int take = MathF.Min(need, have);
            if (take <= 0) return 0;

            if (Campaign.Current.GameStarted && effectCapital)
            {
                int price = town.GetItemPrice(item);
                workshop.ChangeGold(-price);
                town.ChangeGold(price);
            }

            market.AddToCounts(item, -take);
            CampaignEventDispatcher.Instance.OnItemConsumed(item, town.Owner.Settlement, take);
            return take;
        }

        /// <summary>复刻原生 `DetermineItemRosterHasSufficientInputs`（单个 roster）；`cost` 按该 roster 计价。</summary>
        private static bool DetermineSufficient(ItemRoster roster, WorkshopType.Production production, Town town, out int cost)
        {
            cost = 0;
            if (roster == null) return false;
            foreach (ValueTuple<ItemCategory, int> input in production.Inputs)
            {
                ItemCategory category = input.Item1;
                int need = input.Item2;
                for (int i = 0; i < roster.Count && need > 0; i++)
                {
                    ItemObject item = roster.GetItemAtIndex(i);
                    if (item == null || item.ItemCategory != category) continue;
                    int take = MathF.Min(need, roster.GetElementNumber(i));
                    need -= take;
                    cost += town.GetItemPrice(item) * take;
                }
                if (need > 0) return false;
            }
            return true;
        }

        /// <summary>
        /// 多个 roster **按顺序**凑（第 0 个免费 = 仓库，其后的要花钱）；
        /// `cost` 只累计**第 1 个及之后**的部分（= 需要从市场买的钱）。
        /// </summary>
        private static bool DetermineSufficientAcross(List<ItemRoster> rosters, WorkshopType.Production production, Town town, out int cost)
        {
            cost = 0;
            foreach (ValueTuple<ItemCategory, int> input in production.Inputs)
            {
                ItemCategory category = input.Item1;
                int need = input.Item2;

                for (int r = 0; r < rosters.Count && need > 0; r++)
                {
                    ItemRoster roster = rosters[r];
                    if (roster == null) continue;
                    for (int i = 0; i < roster.Count && need > 0; i++)
                    {
                        ItemObject item = roster.GetItemAtIndex(i);
                        if (item == null || item.ItemCategory != category) continue;
                        int take = MathF.Min(need, roster.GetElementNumber(i));
                        need -= take;
                        if (r > 0) cost += town.GetItemPrice(item) * take;   // r>0 = 要花钱的那部分
                    }
                }

                if (need > 0) return false;
            }
            return true;
        }

        /// <summary>反射取仓库 roster（静态缓存；取不到返回 null）。</summary>
        private static ItemRoster GetWarehouseRoster(object behaviorInstance, Settlement settlement)
        {
            try
            {
                if (_getWarehouseRoster == null || behaviorInstance == null || settlement == null) return null;
                return _getWarehouseRoster.Invoke(behaviorInstance, new object[] { settlement }) as ItemRoster;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[仓库] 反射取仓库 roster 失败", ex);
                return null;
            }
        }
    }
}
