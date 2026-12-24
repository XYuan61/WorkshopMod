using System;
using System.Collections.Generic;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameComponents;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.Settlements.Workshops;

namespace WorkshopMod
{
    /// <summary>
    /// 【杠杆 A】**转换速度** —— 覆盖原生 `WorkshopModel.GetEffectiveConversionSpeedOfProduction`。
    ///
    /// 【为什么用 Model 而不是补丁】原生 `WorkshopModel` 本来就是**可替换组件**
    ///   （`DefaultWorkshopModel.cs:31-53` 里政策「债务豁免」/「国家垄断」、城镇建筑 `WorkshopProduction`、
    ///   交易 Perk「雇佣兵关系」、管理 Perk「血汗工厂」全在这一个方法里加因子）。
    ///   ⇒ 走 `AddModel` 注册自己的子类 = **零补丁、零 IL 改动**，比 Harmony 干净得多。
    ///
    /// 【生效位置】`WorkshopsCampaignBehavior.RunTownWorkshop`（`:1398`）：
    ///     `num += GetEffectiveConversionSpeedOfProduction(workshop, production.ConversionSpeed, false)`
    ///   然后 `while (num >= 1) { 生产一个周期; num -= 1 }` ⇒ 改这里 = 改**每天生产几个周期**。
    ///
    /// ⭐⭐ 【2026-10-07 维护者定：本方法**不再乘等级倍率** —— 产量提升搬去了出口】
    ///   原先这里对玩家工坊乘等级倍率（Lv.5 = ×1.75）。但这条链是**乘法**的：
    ///       等级 → 有效速度 ×1.75 → 周期数 ×1.75 → 同时得到 **{产量 ×1.75 且 原料消耗 ×1.75}**
    ///   玩家实测反馈「原料消耗非常快」正是这个副作用 —— 本方法在放大产出的**同时**放大了投入。
    ///   而收入 ∝ 产出^0.4（价格因子，见 `WorkshopModLevelTable` 类注释）、原料成本 ∝ 消耗^1.0
    ///   ⇒ 等级越高，成本涨得比收入快（还更容易撞上"市场没料"与"成本超收益"两条停产线）。
    ///   ⇒ 现在：**转换速度 = 原生** ⇒ 每天周期数 = 原生 ⇒ **原料消耗精确等于原生**；
    ///     产量改由**出口补件**补足（`WorkshopModOutputPatch`，挂 `GetItemsToProduce`）。
    ///   ⇒ 两个数字合起来的玩家可见效果：**产得更多（×A），料还是原来那么吃**（≈「耗料 −(1−1/A)」）。
    ///   ⚠️ **别把倍率加回这里** —— 加回来就等于消耗又变成 ×A。要调产量只能改出口那一处。
    ///
    /// 【本方法现在还留着干什么】两件事，都不改数值：
    ///   ① 【量具】`WorkshopModIncomeProbe.AddProductionLineTick()` —— `RunTownWorkshop` 对每条生产线每天调一次
    ///      ⇒ 这里记的是"生产线·日"数（日汇总要用）；
    ///   ② 保留「只服务玩家工坊」的判定口径（唯一出口 `IsPlayerWorkshop`），与产量 / 收益 / 仓库容量一致。
    /// </summary>
    public class WorkshopModWorkshopModel : DefaultWorkshopModel
    {
        private static readonly HashSet<string> _capacityDiagnosticLogged = new HashSet<string>();

        public override ExplainedNumber GetEffectiveConversionSpeedOfProduction(
            Workshop workshop, float speed, bool includeDescription)
        {
            // 先让原生把政策 / 建筑 / Perk 全算完（这里返回的就是"原生有效速度"）
            ExplainedNumber result = base.GetEffectiveConversionSpeedOfProduction(workshop, speed, includeDescription);

            try
            {
                if (!WorkshopModSettings.EnableFeaturesCached) return result;   // 总开关关闭 = 完全不动
                if (workshop == null) return result;

                // ⚠️⚠️ **只对【玩家拥有的】工坊生效**（2026-09-28 第十一轮，维护者指示"方向 1"统一口径）
                //   原本这里**没有维护者门槛**，而杠杆 B（收益倍率）是有的 ⇒ 卖掉 Lv.5 工坊后
                //   **买下它的名人工坊会照吃 ×1.75 产量**（真实多赚钱），等于**悄悄改了 AI 经济**。
                //   判据唯一出口 = `IsPlayerWorkshop` ⇒ **绝不在第二处自己判 `Owner == Hero.MainHero`**。
                if (!WorkshopModLevelBehavior.IsPlayerWorkshop(workshop))
                {
                    return result;
                }

                // 【量具】每条生产线每天走一次这里（能走到这里 ⇒ 一定是玩家的工坊）
                //   （`RunTownWorkshop` 对每条 production 各调一次本方法 ⇒ 这里记的是"生产线·日"数）
                WorkshopModIncomeProbe.AddProductionLineTick();

                // ⚠️⚠️ 2026-10-07：**这里不再乘等级倍率**（见类注释）。
                //    ⇒ 转换速度 = 原生 ⇒ 每天周期数 = 原生 ⇒ **原料消耗精确等于原生**。
                //    ⇒ 产量提升改在出口：`WorkshopModOutputPatch`（挂 `GetItemsToProduce`）。
            }
            catch (Exception ex)
            {
                // 失败不影响游戏：返回原生结果
                WorkshopModSubModule.LogError("工坊等级速度倍率失败（按原生值返回）", ex);
            }

            return result;
        }

        /// <summary>
        /// 【杠杆 H】**覆盖工坊每日开支**（原生 `WorkshopModel.DailyExpense` = 100）。
        ///
        /// 【为什么做这个（2026-09-28 维护者反馈"利润不太够"后定位）】
        ///   日开支是**固定硬成本**：原生 100/天 = 一年 36,500；
        ///   而低端产业（陶器店：每天 2 个周期、产出 4 件）毛利本就薄
        ///   ⇒ **开支几乎吃掉全部利润**。降它是"改动最小、效果最确定、风险最低"的杠杆
        ///   （一个数字、零补丁 —— `DailyExpense` 本来就是 `WorkshopModel` 的抽象属性）。
        ///
        /// 【原生调用点】`WorkshopsCampaignBehavior.HandleDailyExpense`（`:1101+`）按 `shop.Expense`（= 本属性）扣钱：
        ///   玩家工坊先扣工坊资金 → 不够扣玩家金币 → 都不够就**破产**（工坊被名人拿走）。
        ///
        /// ⚠️ **全局影响**：`HandleDailyExpense` 对玩家与名人工坊用同一个 `shop.Expense`
        ///   ⇒ 名人工坊的日开支也会一起免掉（数值影响很小）。
        ///   若要只免玩家自己的，需要补丁 `HandlePlayerWorkshopExpense`（private）—— 维护者若要我再加。
        /// </summary>
        public override int DailyExpense
        {
            get
            {
                try
                {
                    if (!WorkshopModSettings.EnableFeaturesCached) return base.DailyExpense;
                    return WorkshopModLevelTable.DailyExpenseOverride;
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("覆盖工坊日开支失败（按原生值）", ex);
                    return base.DailyExpense;
                }
            }
        }

        /// <summary>
        /// 【仓库容量随工坊等级 · 第 2 条路】覆盖 `WorkshopModel.WarehouseCapacity`（原生 = 6000）。
        ///
        /// 【为什么非覆盖不可（2026-09-29 维护者实测"城镇仓库界面里容量还是 6000"）】
        ///   城镇里打开仓库走的是：`WorkshopsCampaignBehavior.warehouse_manage_on_consequence`
        ///   → `new InventoryLogic.CapacityData(CapacityDelegate, …)`，而那个委托是
        ///   ```csharp
        ///   static int CapacityDelegate() => Campaign.Current.Models.WorkshopModel.WarehouseCapacity;
        ///   ```
        ///   ⇒ 起效的**只有这个模型属性**；我们原先那两个补丁（`IsWarehouseAtLimit` / `CanItemFitInWarehouse`）
        ///     只管**工坊生产流程**，管不到城镇仓库界面。
        ///
        /// ⚠️ 本属性**没有 settlement 参数** ⇒ 只能按"玩家此刻所在的定居点"`Settlement.CurrentSettlement` 判断；
        ///   **拿不到就一律返回原生值** —— 绝不猜、绝不悄悄改 AI（AI 结算时通常没有 CurrentSettlement）。
        /// ⚠️ 别处若要"原生基准容量"，必须走 `GetVanillaCapacity()`；直接读本属性会把放大值再乘一遍（双重放大）。
        /// </summary>
        public override int WarehouseCapacity
        {
            get
            {
                int vanilla = base.WarehouseCapacity;
                try
                {
                    if (!WorkshopModSettings.EnableFeaturesCached) return vanilla;              // 总开关
                    if (!WorkshopModSettings.WarehouseCapacityByLevelCached) return vanilla;    // 本功能开关

                    Settlement settlement = Settlement.CurrentSettlement;
                    if (settlement == null) return vanilla;                                     // 拿不到 ⇒ 原生

                    // 【2026-09-29 第三十二轮口径】该城镇**每间工坊各算一份**（基准容量 × 该工坊等级），全部相加
                    int counted;
                    int scaled = WorkshopModWarehousePatch.GetScaledCapacity(null, settlement, out counted);
                    if (scaled <= 0) return vanilla;                                            // 不接管 ⇒ 原生

                    try
                    {
                        if (_capacityDiagnosticLogged.Add(settlement.StringId + ":" + scaled + ":" + counted))
                        {
                            WorkshopModSubModule.LogInfo(string.Format(
                                "[仓库容量] 容量查询：{0} → {1}（参与 {2} 间玩家工坊；WarehouseCapacity 被仓库界面调用）",
                                settlement.Name, scaled, counted));
                        }
                    }
                    catch { }
                    return scaled;
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("覆盖仓库容量失败（按原生值）", ex);
                    return vanilla;
                }
            }
        }

        /// <summary>**原生基准容量**（`DefaultWorkshopModel.WarehouseCapacity`，当前 = 6000）。
        /// ⚠️ 专门用来绕开本类已覆盖的 `WarehouseCapacity`（避免双重放大），别处取基准值请用这个。</summary>
        internal int GetVanillaCapacity()
        {
            return base.WarehouseCapacity;
        }

        // ==================================================================
        //  【工坊数量上限 999】（2026-09-29 第三十三轮 · 维护者指示）
        // ==================================================================

        /// <summary>开启时使用的固定上限。</summary>
        private const int WorkshopLimitWhenOn = 999;

        /// <summary>
        /// 玩家**能持有的工坊数量上限**（原生 = 按氏族阶级算）。
        ///
        /// 【谁在用它】`WorkshopsCampaignBehavior:153/157` 拿它给内部数组定尺寸（`_workshopData` /
        ///   `_warehouseRosterPerSettlement`），读档时 `:213-234` 还有"数组太小就自动扩容"的保护
        ///   ⇒ 即便注册时序不齐也不会出问题。
        ///
        /// ⚠️ 只服务玩家：买工坊的判据是 `WorkshopsCharactersCampaignBehavior:174`
        ///   （`GetMaxWorkshopCountForClanTier(Clan.PlayerClan.Tier) <= Hero.MainHero.OwnedWorkshops.Count`）✓
        ///   —— AI 名人工坊的买卖不走这两个成员，所以不会改 AI 经济。
        /// </summary>
        public override int MaximumWorkshopsPlayerCanHave
        {
            get
            {
                try
                {
                    if (!WorkshopModSettings.EnableFeaturesCached) return base.MaximumWorkshopsPlayerCanHave;
                    return WorkshopModSettings.WorkshopLimit999Cached
                        ? WorkshopLimitWhenOn
                        : base.MaximumWorkshopsPlayerCanHave;
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("覆盖工坊数量上限失败（按原生值）", ex);
                    return base.MaximumWorkshopsPlayerCanHave;
                }
            }
        }

        /// <summary>
        /// 【工坊数量上限 999】按氏族阶级算的那个上限 —— **买工坊时的真正判据**
        /// （`WorkshopsCharactersCampaignBehavior:174`），同时也是家族面板顶部「工坊 (x / N)」那行的数据源
        /// （`ClanIncomeVM:421-424`）⇒ 改成 999 后界面**自动**跟着变，不需要另加 UI。
        /// ⚠️ 已知无伤副作用：`DefaultClanTierModel:91` 拿相邻两级上限相减算"每级 +N 间工坊"的说明 ⇒ 会变成 +0。
        /// </summary>
        public override int GetMaxWorkshopCountForClanTier(int tier)
        {
            try
            {
                if (!WorkshopModSettings.EnableFeaturesCached) return base.GetMaxWorkshopCountForClanTier(tier);
                return WorkshopModSettings.WorkshopLimit999Cached
                    ? WorkshopLimitWhenOn
                    : base.GetMaxWorkshopCountForClanTier(tier);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("覆盖工坊数量上限失败（按原生值）", ex);
                return base.GetMaxWorkshopCountForClanTier(tier);
            }
        }
    }
}
