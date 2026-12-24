using System;
using System.Collections.Generic;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.CampaignBehaviors;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.Settlements.Workshops;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.Localization;
using WorkshopMod.Core;

namespace WorkshopMod
{
    /// <summary>
    /// 【杠杆 B】**结算金额倍率** —— Harmony 补丁挂在 `WorkshopsCampaignBehavior.ProduceAnOutputToTown`。
    ///
    /// 【原生在做什么】（反编译 `WorkshopsCampaignBehavior.cs:844-855`，v1.4）
    ///     int itemPrice = town.GetItemPrice(outputItem);        // ⚠️ 默认 isSelling=false = 买入价
    ///     town.Owner.ItemRoster.AddToCounts(outputItem, 1);     // 先算价，后入库
    ///     if (GameStarted &amp;&amp; effectCapital) {
    ///         int num = MathF.Min(1000, itemPrice);             // ⚠️ 单件硬顶 1000
    ///         workshop.ChangeGold(num);
    ///         town.ChangeGold(-num);
    ///     }
    ///
    /// 【我们怎么改】**不接管原生，只补差价**：
    ///   · Prefix：在"城镇 roster 还没加货"的同一时刻，用与原生**完全相同**的调用取一次价，
    ///     算出 `wanted = Min(1000, floor(原价 × B))`，把差额 `wanted - 原价` 存进 `__state`；
    ///   · Postfix：把差额补给工坊，**并从城镇扣掉**（钱从城镇出，不凭空造钱）。
    ///
    /// 【为什么不用"接管"（Prefix 里 return false + 自己写完）】
    ///   ① 要复制原生逻辑，原生一改我们就是错的；
    ///   ② 别的 mod 若也 patch 这个方法，接管会互相覆盖；补差则是叠加友好的。
    ///
    /// 【已知边界】
    ///   · ⚠️ **不突破 1000 硬顶**（维护者 2026-09-28 定）：两处都有 `Min(1000, ...)`；
    ///   · ⚠️ 城镇金币不够时少补 + 留一行日志（原生本身也有 `Town.Gold >= outputIncome` 判据，正常不会触发）；
    ///   · 只对**玩家拥有**的工坊生效（走 `WorkshopModLevelBehavior.IsPlayerWorkshop` 这个唯一判据出口）；
    ///   · Lv.1（未升级）时不介入 —— 补丁虽已挂上，但前缀直接 return，行为与原生逐字节一致。
    ///
    /// 【挂载纪律】铁律：**绝不在模块加载期 patch 引擎热方法**。本补丁在 `OnGameStart`（战役层）挂，
    ///   受「启用工坊扩展功能」总开关门控；手动 `Apply` + 单独 try/catch，**不进 `PatchAll`**。
    /// </summary>
    internal static class WorkshopModUpgradePatch
    {
        /// <summary>原方法单件结算硬顶（原生 `MathF.Min(1000, itemPrice)` 里的 1000）</summary>
        private const int NativePerItemCap = 1000;

        private static bool _applied;
        private static MethodInfo _target;
        private static MethodInfo _targetCost;        // 【量具】ConsumeInputFromTownMarket（原料成本）
        private static MethodInfo _targetSuspended;   // 【量具】CanPlayerWorkshopProduceThisCycle（停产次数）

        /// <summary>挂载（幂等）。失败只记日志，绝不影响游戏。</summary>
        public static void Apply(Harmony harmony)
        {
            if (_applied) return;
            if (harmony == null)
            {
                WorkshopModSubModule.LogInfo("[结算倍率] Apply 被跳过：Harmony 实例为空");
                return;
            }

            try
            {
                _target = AccessTools.Method(
                    typeof(WorkshopsCampaignBehavior), "ProduceAnOutputToTown",
                    new Type[] { typeof(EquipmentElement), typeof(Workshop), typeof(bool) });

                if (_target == null)
                {
                    WorkshopModSubModule.LogInfo("[结算倍率] 找不到原生方法 ProduceAnOutputToTown（补丁未挂，功能降级）");
                    return;
                }

                MethodInfo prefix = AccessTools.Method(typeof(WorkshopModUpgradePatch), "ProduceAnOutputToTownPrefix");
                MethodInfo postfix = AccessTools.Method(typeof(WorkshopModUpgradePatch), "ProduceAnOutputToTownPostfix");
                if (prefix == null || postfix == null)
                {
                    WorkshopModSubModule.LogInfo("[结算倍率] 找不到自己的 Prefix/Postfix（补丁未挂）");
                    return;
                }

                // ⚠️ 命名参数 prefix:/postfix: —— 位置参数写错会把 Postfix 挂成 Prefix（跨项目血泪铁律）
                harmony.Patch(_target,
                    prefix: new HarmonyMethod(prefix),
                    postfix: new HarmonyMethod(postfix));

                // 【量具】额外挂一个「原料成本」探针：从城镇市场买原料花掉多少钱。
                //   用「扣款前后 `Workshop.Capital` 的差值」记账 —— 差值法不复制原生取价逻辑，天然跟得上原生改动。
                _targetCost = AccessTools.Method(
                    typeof(WorkshopsCampaignBehavior), "ConsumeInputFromTownMarket",
                    new Type[] { typeof(ItemCategory), typeof(int), typeof(Town), typeof(Workshop), typeof(bool) });
                if (_targetCost != null)
                {
                    MethodInfo cp = AccessTools.Method(typeof(WorkshopModUpgradePatch), "ConsumeInputFromTownMarketPrefix");
                    MethodInfo cpost = AccessTools.Method(typeof(WorkshopModUpgradePatch), "ConsumeInputFromTownMarketPostfix");
                    if (cp != null)
                    {
                        harmony.Patch(_targetCost, prefix: new HarmonyMethod(cp));
                        if (cpost != null)
                        {
                            harmony.Patch(_targetCost, postfix: new HarmonyMethod(cpost));
                        }
                        WorkshopModSubModule.LogInfo("[量具] 原料成本 + 买料件数探针已挂载：ConsumeInputFromTownMarket");
                    }
                }
                else
                {
                    WorkshopModSubModule.LogInfo("[量具] 找不到 ConsumeInputFromTownMarket（原料成本将无法统计）");
                }

                // 【量具 · 2026-10-07】仓库取料**件数**探针。
                //   ⚠️ 为什么要补挂：`AddWarehouseInput` 此前**全项目没有任何调用点**
                //      ⇒ 汇总里那句"仓库取料 0 件"一直是**假数据**（不是"没取料"，是从没接线）。
                _targetWarehouse = AccessTools.Method(
                    typeof(WorkshopsCampaignBehavior), "ConsumeInputFromWarehouse",
                    new Type[] { typeof(ItemCategory), typeof(int), typeof(Workshop) });
                if (_targetWarehouse != null)
                {
                    MethodInfo wp = AccessTools.Method(typeof(WorkshopModUpgradePatch), "ConsumeInputFromWarehousePostfix");
                    if (wp != null)
                    {
                        harmony.Patch(_targetWarehouse, postfix: new HarmonyMethod(wp));
                        WorkshopModSubModule.LogInfo("[量具] 仓库取料件数探针已挂载：ConsumeInputFromWarehouse");
                    }
                }
                else
                {
                    WorkshopModSubModule.LogInfo("[量具] 找不到 ConsumeInputFromWarehouse（仓库取料件数将无法统计）");
                }

                // 【量具】再挂一个「停产次数」探针：原生门槛不满足时**静默 return false**，
                //   玩家只看到"工坊不动了" —— 这是回答"为什么产出这么少"的关键指标。
                _targetSuspended = AccessTools.Method(
                    typeof(WorkshopsCampaignBehavior), "CanPlayerWorkshopProduceThisCycle",
                    new Type[]
                    {
                        typeof(WorkshopType.Production), typeof(Workshop), typeof(int),
                        typeof(int), typeof(bool), typeof(bool)
                    });
                if (_targetSuspended != null)
                {
                    MethodInfo sp = AccessTools.Method(typeof(WorkshopModUpgradePatch), "CanProducePostfix");
                    MethodInfo cp = AccessTools.Method(typeof(WorkshopModUpgradePatch), "CanProducePrefix");
                    if (sp != null && cp != null)
                    {
                        harmony.Patch(_targetSuspended, prefix: new HarmonyMethod(cp), postfix: new HarmonyMethod(sp));
                        WorkshopModSubModule.LogInfo("[专业商队] 停产判据接管 + 停产探针已挂载：CanPlayerWorkshopProduceThisCycle");
                    }
                    else if (sp != null)
                    {
                        harmony.Patch(_targetSuspended, postfix: new HarmonyMethod(sp));
                        WorkshopModSubModule.LogInfo("[量具] 停产探针已挂载：CanPlayerWorkshopProduceThisCycle");
                    }
                }
                else
                {
                    WorkshopModSubModule.LogInfo("[量具] 找不到 CanPlayerWorkshopProduceThisCycle（停产次数将无法统计）");
                }

                _applied = true;
                WorkshopModSubModule.LogInfo("[结算倍率] 补丁已挂载：WorkshopsCampaignBehavior.ProduceAnOutputToTown");
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[结算倍率] 挂载补丁失败", ex);
            }
        }

        /// <summary>卸载（幂等）。同时把 `_applied` 复位，否则"卸载后再加载"会被幂等守卫跳过。</summary>
        public static void Remove(Harmony harmony)
        {
            try
            {
                if (!_applied || harmony == null || _target == null)
                {
                    _applied = false;
                    return;
                }
                harmony.Unpatch(_target, HarmonyPatchType.All, harmony.Id);
                if (_targetCost != null)
                {
                    harmony.Unpatch(_targetCost, HarmonyPatchType.All, harmony.Id);
                    _targetCost = null;
                }
                if (_targetSuspended != null)
                {
                    harmony.Unpatch(_targetSuspended, HarmonyPatchType.All, harmony.Id);
                    _targetSuspended = null;
                }
                if (_targetWarehouse != null)
                {
                    harmony.Unpatch(_targetWarehouse, HarmonyPatchType.All, harmony.Id);
                    _targetWarehouse = null;
                }
                WorkshopModSubModule.LogInfo("[结算倍率] 补丁已卸载");
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[结算倍率] 卸载补丁失败", ex);
            }
            finally
            {
                _applied = false;
                _target = null;
                // 同文件挂载的额外补丁标志一并复位（卸载后同进程再加载可重新挂）
                _partySizePatchApplied = false;
                _clanPartiesHideApplied = false;
                _speedPatchApplied = false;
                _travelGuardApplied = false;
                _caravanNoWageApplied = false;
            }
        }

        /// <summary>
        /// Prefix：**只读**计算差额（不改任何游戏状态，异常一律放行原生）。
        /// 参数名必须与原生参数名一致（Harmony 按名字匹配）。
        /// </summary>
        private static bool _partySizePatchApplied;

        /// <summary>
        /// 【工坊商队 · 规模上限】挂 `PartyBase.get_PartySizeLimit` Postfix：
        /// 工坊商队的规模上限 = 当前编制（Lv.1=50 / Lv.2=75 / Lv.3=100），不再被原生/其它模型算出的上限（实测 83）裁掉。
        /// 只作用于我们的工坊商队，其它部队原样返回。
        /// </summary>
        public static void ApplyPartySizeLimit(Harmony harmony)
        {
            if (_partySizePatchApplied || harmony == null) return;
            try
            {
                MethodInfo getter = AccessTools.PropertyGetter(typeof(PartyBase), "PartySizeLimit");
                MethodInfo postfix = AccessTools.Method(typeof(WorkshopModUpgradePatch), "CaravanPartySizePostfix");
                if (getter == null || postfix == null)
                {
                    WorkshopModSubModule.LogInfo("[工坊商队] 找不到 PartyBase.PartySizeLimit getter（规模上限补丁未挂）");
                    return;
                }
                harmony.Patch(getter, postfix: new HarmonyMethod(postfix));
                _partySizePatchApplied = true;
                WorkshopModSubModule.LogInfo("[工坊商队] 规模上限补丁已挂：PartyBase.get_PartySizeLimit（工坊商队 = 50/75/100）");
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 规模上限补丁挂载失败", ex);
            }
        }

        private static void CaravanPartySizePostfix(PartyBase __instance, ref int __result)
        {
            try
            {
                if (__instance == null || !__instance.IsMobile) return;
                MobileParty mp = __instance.MobileParty;
                if (mp == null) return;
                int limit;
                if (!WorkshopModCaravanBehavior.TryGetCaravanSizeLimit(mp, out limit)) return;
                if (limit > 0 && __result != limit) __result = limit;
            }
            catch { }
        }

        // ================= 工坊商队：家族部队界面隐藏 + 移速补正 =================
        private static bool _clanPartiesHideApplied;
        private static bool _speedPatchApplied;

        /// <summary>家族→部队界面隐藏工坊商队（商队本来不该出现在家族部队列表里，且那里有「更换指挥官」按钮）。</summary>
        public static void ApplyHideInClanParties(Harmony harmony)
        {
            if (_clanPartiesHideApplied || harmony == null) return;
            try
            {
                Type t = AccessTools.TypeByName("TaleWorlds.CampaignSystem.ViewModelCollection.ClanManagement.Categories.ClanPartiesVM");
                if (t == null) { WorkshopModSubModule.LogInfo("[工坊商队] 找不到 ClanPartiesVM（家族界面隐藏未挂）"); return; }
                MethodInfo m = AccessTools.Method(t, "RefreshPartiesList", Type.EmptyTypes);
                MethodInfo postfix = AccessTools.Method(typeof(WorkshopModUpgradePatch), "ClanPartiesRefreshPostfix");
                if (m == null || postfix == null) { WorkshopModSubModule.LogInfo("[工坊商队] 找不到 ClanPartiesVM.RefreshPartiesList（隐藏未挂）"); return; }
                harmony.Patch(m, postfix: new HarmonyMethod(postfix));
                _clanPartiesHideApplied = true;
                WorkshopModSubModule.LogInfo("[工坊商队] 家族部队界面隐藏补丁已挂：ClanPartiesVM.RefreshPartiesList");
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 家族部队隐藏补丁挂载失败", ex);
            }
        }

        private static void ClanPartiesRefreshPostfix(object __instance)
        {
            try
            {
                if (__instance == null) return;
                Type t = __instance.GetType();
                PropertyInfo caravansProp = t.GetProperty("Caravans", BindingFlags.Public | BindingFlags.Instance);
                object caravans = caravansProp != null ? caravansProp.GetValue(__instance, null) : null;
                if (caravans == null) return;
                IEnumerable en = caravans as IEnumerable;
                if (en == null) return;
                List<object> toRemove = new List<object>();
                foreach (object item in en)
                {
                    if (item == null) continue;
                    try
                    {
                        PropertyInfo partyProp = item.GetType().GetProperty("Party", BindingFlags.Public | BindingFlags.Instance);
                        object partyObj = partyProp != null ? partyProp.GetValue(item, null) : null;
                        MobileParty mp = null;
                        PartyBase pb = partyObj as PartyBase;
                        if (pb != null) mp = pb.MobileParty;
                        if (mp == null && partyObj != null)
                        {
                            PropertyInfo mpProp = partyObj.GetType().GetProperty("MobileParty", BindingFlags.Public | BindingFlags.Instance);
                            if (mpProp != null) mp = mpProp.GetValue(partyObj, null) as MobileParty;
                        }
                        if (mp != null && WorkshopModCaravanBehavior.IsWorkshopCaravan(mp)) toRemove.Add(item);
                    }
                    catch { }
                }
                if (toRemove.Count == 0) return;
                MethodInfo removeMethod = null;
                foreach (MethodInfo mi in caravans.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (mi.Name == "Remove" && mi.GetParameters().Length == 1) { removeMethod = mi; break; }
                }
                if (removeMethod == null) return;
                for (int i = 0; i < toRemove.Count; i++)
                {
                    try { removeMethod.Invoke(caravans, new object[] { toRemove[i] }); } catch { }
                }
                try
                {
                    PropertyInfo textProp = t.GetProperty("CaravansText", BindingFlags.Public | BindingFlags.Instance);
                    if (textProp != null && textProp.CanWrite)
                    {
                        int count = 0;
                        foreach (object _ in (IEnumerable)caravans) count++;
                        GameTexts.SetVariable("CURRENT", count);
                        string newText = GameTexts.FindText("str_clan_caravans").ToString();
                        textProp.SetValue(__instance, newText, null);
                    }
                }
                catch { }
                try { t.GetMethod("RefreshTotalExpense", BindingFlags.Public | BindingFlags.Instance)?.Invoke(__instance, null); } catch { }
                if (WorkshopModDebug.MasterEnabled)
                {
                    WorkshopModDebug.Log("工坊商队", string.Format("家族部队界面已隐藏 {0} 支工坊商队", toRemove.Count));
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 家族部队界面隐藏处理失败", ex);
            }
        }

        /// <summary>工坊商队专属移速补正：+3.0（加在最终 Speed 上，地形/昼夜等修正不影响这 3 点）。</summary>
        public static void ApplyCaravanSpeedBonus(Harmony harmony)
        {
            if (_speedPatchApplied || harmony == null) return;
            try
            {
                MethodInfo getter = AccessTools.PropertyGetter(typeof(MobileParty), "Speed");
                MethodInfo postfix = AccessTools.Method(typeof(WorkshopModUpgradePatch), "CaravanSpeedPostfix");
                if (getter == null || postfix == null) { WorkshopModSubModule.LogInfo("[工坊商队] 找不到 MobileParty.Speed getter（移速补正未挂）"); return; }
                harmony.Patch(getter, postfix: new HarmonyMethod(postfix));
                _speedPatchApplied = true;
                WorkshopModSubModule.LogInfo("[工坊商队] 移速补正补丁已挂：MobileParty.Speed +3.0（仅工坊商队）");
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 移速补正补丁挂载失败", ex);
            }
        }

        private static void CaravanSpeedPostfix(MobileParty __instance, ref float __result)
        {
            try
            {
                if (__instance == null) return;
                if (WorkshopModCaravanBehavior.IsWorkshopCaravan(__instance)) __result += 3.0f;
            }
            catch { }
        }

        // ================= 工坊商队：军费归零（维护者定）=================
        private static bool _caravanNoWageApplied;

        /// <summary>
        /// 工坊商队军队维持费 = 0（维护者定）：
        ///   ① 挂 DefaultClanFinanceModel.CalculatePartyWage Prefix，仅工坊商队返回 0；
        ///   ② 挂 DefaultClanFinanceModel / NavalDLCClanFinanceModel 的 AddPartyExpense Prefix，工坊商队整项跳过
        ///      （否则贸易金低于 PartyGoldLowerThreshold=5000 时，原生仍会从家族金补足，见该方法的兜底分支）。
        /// 普通玩家商队 / 其它部队原样走原生；用反射定位，版本里找不到就日志降级、不崩。
        /// </summary>
        public static void ApplyCaravanNoWage(Harmony harmony)
        {
            if (_caravanNoWageApplied || harmony == null) return;
            try
            {
                MethodInfo wagePrefix = AccessTools.Method(typeof(WorkshopModUpgradePatch), "CaravanNoWagePrefix");
                MethodInfo expPrefix = AccessTools.Method(typeof(WorkshopModUpgradePatch), "CaravanNoExpensePrefix");
                if (wagePrefix == null || expPrefix == null)
                {
                    WorkshopModSubModule.LogInfo("[工坊商队] 找不到军费归零 Prefix（未挂）");
                    return;
                }
                int patched = 0;
                Type t = AccessTools.TypeByName("TaleWorlds.CampaignSystem.GameComponents.DefaultClanFinanceModel");
                if (t != null)
                {
                    MethodInfo m = AccessTools.Method(t, "CalculatePartyWage", new Type[] { typeof(MobileParty), typeof(int), typeof(bool) });
                    if (m == null)
                    {
                        MethodInfo byName = AccessTools.Method(t, "CalculatePartyWage");
                        if (byName != null && byName.GetParameters().Length == 3) m = byName;
                    }
                    if (m != null)
                    {
                        harmony.Patch(m, prefix: new HarmonyMethod(wagePrefix));
                        patched++;
                    }
                    else
                    {
                        WorkshopModSubModule.LogInfo("[工坊商队] 找不到 DefaultClanFinanceModel.CalculatePartyWage（工资部分未挂）");
                    }
                }
                else
                {
                    WorkshopModSubModule.LogInfo("[工坊商队] 找不到 DefaultClanFinanceModel（工资部分未挂）");
                }
                string[] financeTypes = new string[]
                {
                    "TaleWorlds.CampaignSystem.GameComponents.DefaultClanFinanceModel",
                    "NavalDLC.GameComponents.NavalDLCClanFinanceModel"
                };
                for (int i = 0; i < financeTypes.Length; i++)
                {
                    Type ft = AccessTools.TypeByName(financeTypes[i]);
                    if (ft == null) continue;
                    MethodInfo em = AccessTools.Method(ft, "AddPartyExpense", new Type[] { typeof(MobileParty), typeof(Clan), typeof(ExplainedNumber), typeof(bool) });
                    if (em == null) continue;
                    harmony.Patch(em, prefix: new HarmonyMethod(expPrefix));
                    patched++;
                    WorkshopModSubModule.LogInfo("[工坊商队] 军费归零：已挂 " + financeTypes[i] + ".AddPartyExpense Prefix");
                }
                _caravanNoWageApplied = true;
                if (patched == 0) WorkshopModSubModule.LogInfo("[工坊商队] 军费归零补丁一条都没挂上（版本签名可能变化）");
                else WorkshopModSubModule.LogInfo("[工坊商队] 军费归零补丁已挂（" + patched + " 处）：工资=0 + 部队开支跳过（含家族金补足），仅工坊商队");
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 军费归零补丁挂载失败", ex);
            }
        }

        /// <summary>工坊商队工资直接返回 0（__args[0] = MobileParty）；普通部队交给原生。</summary>
        private static bool CaravanNoWagePrefix(object[] __args, ref int __result)
        {
            try
            {
                MobileParty party = (__args != null && __args.Length > 0) ? __args[0] as MobileParty : null;
                if (party != null && WorkshopModCaravanBehavior.IsWorkshopCaravan(party))
                {
                    __result = 0;
                    return false;
                }
            }
            catch { }
            return true;
        }

        /// <summary>工坊商队跳过整项 AddPartyExpense（避免贸易金低于 5000 时从家族金补足）；返回 0。</summary>
        private static bool CaravanNoExpensePrefix(object[] __args, ref int __result)
        {
            try
            {
                MobileParty party = (__args != null && __args.Length > 0) ? __args[0] as MobileParty : null;
                if (party != null && WorkshopModCaravanBehavior.IsWorkshopCaravan(party))
                {
                    __result = 0;
                    return false;
                }
            }
            catch { }
            return true;
        }

        // ================= 通用稳定性：旅行技能空引用防护（游戏崩溃）=================
        private static bool _travelGuardApplied;

        /// <summary>
        /// 崩溃：某英雄部队被销毁时 Hero.PartyBelongedTo 先变空，但 HourlyTickParty 仍走到
        /// MobilePartyTrainingBehavior.CheckMovementSkills → DefaultSkillLevelManager.OnTravelOnFoot(hero)，
        /// 里面访问 hero.PartyBelongedTo.Speed 抛 NullReference（原生 0xC0000005）。这里只在 hero.PartyBelongedTo 为空时跳过，
        /// 正常路径原样放行。
        /// </summary>
        public static void ApplyTravelOnFootGuard(Harmony harmony)
        {
            if (_travelGuardApplied || harmony == null) return;
            try
            {
                Type t = AccessTools.TypeByName("TaleWorlds.CampaignSystem.CharacterDevelopment.DefaultSkillLevelingManager");
                MethodInfo m = t != null ? AccessTools.Method(t, "OnTravelOnFoot", new Type[] { typeof(Hero) }) : null;
                MethodInfo prefix = AccessTools.Method(typeof(WorkshopModUpgradePatch), "TravelOnFootSafePrefix");
                if (m == null || prefix == null)
                {
                    WorkshopModSubModule.LogInfo("[稳定性] 找不到 DefaultSkillLevelingManager.OnTravelOnFoot（空引用防护未挂）");
                    return;
                }
                harmony.Patch(m, prefix: new HarmonyMethod(prefix));
                _travelGuardApplied = true;
                WorkshopModSubModule.LogInfo("[稳定性] 旅行技能空引用防护已挂：DefaultSkillLevelingManager.OnTravelOnFoot");
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[稳定性] 旅行技能空引用防护挂载失败", ex);
            }
        }

        private static bool TravelOnFootSafePrefix(Hero hero)
        {
            try { return hero != null && hero.PartyBelongedTo != null; }
            catch { return false; }
        }

        private static bool ProduceAnOutputToTownPrefix(
            EquipmentElement outputItem, Workshop workshop, bool effectCapital, out int[] __state)
        {
            __state = null;
            try
            {
                if (workshop == null || outputItem.IsEmpty) return true;
                if (!WorkshopModSettings.EnableFeaturesCached) return true;
                if (!WorkshopModLevelBehavior.IsPlayerWorkshop(workshop)) return true;

                // 【专业商队】有商队时：原「卖本地城镇」的成品改道进仓库，商队贸易金按价垫付给工坊；跳过原生
                if (WorkshopModCaravanBehavior.TryRedirectOutputToWarehouse(outputItem, workshop, effectCapital))
                {
                    return false;   // 跳过原生；Postfix 因 __state=null 直接返回
                }

                if (!effectCapital) return true;

                Town town = workshop.Settlement != null ? workshop.Settlement.Town : null;
                if (town == null) return true;

                // 与原生同一时刻、同一算法取价（此刻城镇库存还没加这件货）
                int native = MathF.Min(NativePerItemCap, town.GetItemPrice(outputItem));

                // 【等级加成】先乘后夹：`Min(1000, floor(原价 × B))` —— 严格不突破硬顶
                int extra = 0;
                int level = WorkshopModLevelStore.GetLevel(workshop);
                if (level > WorkshopModLevelTable.MinLevel)
                {
                    float bonus = WorkshopModLevelTable.GetIncomeMultiplier(level);
                    if (bonus > 1.0f)
                    {
                        int wanted = MathF.Min(NativePerItemCap, (int)MathF.Floor(native * bonus));
                        extra = wanted - native;
                        if (extra < 0) extra = 0;
                    }
                }

                // `__state[0]` = 原生结算额（【量具】用），`__state[1]` = 要补的差额
                __state = new int[2];
                __state[0] = native;
                __state[1] = extra;
                return true;
            }
            catch (Exception ex)
            {
                // Prefix 里出错必须放行原生（`__state = null` ⇒ Postfix 直接跳过 = 完全不介入）
                __state = null;
                WorkshopModSubModule.LogError("[结算倍率] Prefix 计算失败（本件按原生结算）", ex);
                return true;
            }
        }

        /// <summary>
        /// Postfix：把差额补上（**并从城镇扣，不凭空造钱**），同时把这一件记进【量具】。
        /// </summary>
        private static void ProduceAnOutputToTownPostfix(Workshop workshop, bool effectCapital, int[] __state)
        {
            try
            {
                if (__state == null || __state.Length < 2) return;   // Prefix 判定不介入 / 出错
                if (!effectCapital || workshop == null) return;

                int native = __state[0];
                int extra = __state[1];
                int payable = 0;

                if (extra > 0)
                {
                    Town town = workshop.Settlement != null ? workshop.Settlement.Town : null;
                    if (town != null)
                    {
                        // 城镇付得出才补，绝不凭空造钱
                        payable = MathF.Min(extra, MathF.Max(0, town.Gold));
                        if (payable > 0)
                        {
                            workshop.ChangeGold(payable);
                            town.ChangeGold(-payable);
                            if (WorkshopModDebug.MasterEnabled)
                            {
                                WorkshopModDebug.Log("结算倍率", string.Format(
                                    "等级加成已发放：+{0}（城镇支付 {1}）", payable, payable));
                            }
                        }
                        else
                        {
                            WorkshopModSubModule.LogInfo(string.Format(
                                "[结算倍率] 城镇资金不足，本件等级加成未发放（应补 {0}，城镇余 {1}）", extra, town.Gold));
                        }
                    }
                }

                // 【量具】这一件的原生收入 + 实际发出去的等级加成（**一次性计入**，不重复计件数）
                WorkshopModIncomeProbe.AddOutput(native, payable);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[结算倍率] Postfix 补差失败（本件只拿到原生金额）", ex);
            }
        }

        /// <summary>
        /// 【量具】Prefix：按**原生同一算法**记一笔原料采购成本（**只统计玩家自己的工坊**）。
        ///
        /// ⚠️ 第一版用的是「扣款前后 `Workshop.Capital` 的差值」，实测**失真**：
        ///   收入侧有 `IsPlayerWorkshop` 限定、成本侧漏了 ⇒ 把 NPC 工坊的采购也算了进来，
        ///   日志出现「原料成本 18831 / 收入 803」这种明显不合理的数字。
        ///   ⇒ 现在：① 同样只统计玩家工坊；② 直接复刻原生取价（找该类别**第一个**物品、按买入价计一笔）。
        ///   （原生 `ConsumeInputFromTownMarket` 就是 `workshop.ChangeGold(-itemPrice)` —— **只扣 1 件的价**、不管 `inputCount`。）
        /// </summary>
        /// <summary>
        /// 【专业商队】停产判据接管 Prefix：
        ///   当玩家工坊有专业商队时，产出改道进仓库/商队垫付，不再依赖「本地市场价 / 城镇金币」两条线；
        ///   只保留本金线（workshop.Capital >= inputMaterialCost）由原生表现（不满足时放行原生判 false）。
        /// </summary>
        private static bool CanProducePrefix(Workshop workshop, int inputMaterialCost, ref bool __result)
        {
            try
            {
                if (workshop == null) return true;
                if (!WorkshopModSettings.EnableFeaturesCached) return true;
                if (!WorkshopModLevelBehavior.IsPlayerWorkshop(workshop)) return true;
                if (WorkshopModCaravanBehavior.GetCaravanParty(workshop) == null) return true;
                if (!WorkshopModCaravanBehavior.HasWarehouseRoom(workshop)) return true;   // 仓库满 ⇒ 放行原生判据
                if (workshop.Capital < inputMaterialCost) return true;   // 本金不足 ⇒ 让原生判 false
                __result = true;
                return false;   // 跳过原生利润线/城镇金币线检查
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[专业商队] 停产判据 Prefix 失败（放行原生）", ex);
                return true;
            }
        }

        private static void ConsumeInputFromTownMarketPrefix(
            ItemCategory productionInput, Town town, Workshop workshop, bool effectCapital)
        {
            try
            {
                if (!effectCapital || workshop == null || town == null) return;
                if (!WorkshopModSettings.EnableFeaturesCached) return;
                if (!WorkshopModLevelBehavior.IsPlayerWorkshop(workshop)) return;

                TaleWorlds.CampaignSystem.Roster.ItemRoster roster =
                    town.Owner != null ? town.Owner.ItemRoster : null;
                if (roster == null) return;

                int idx = roster.FindIndex(delegate (ItemObject x)
                {
                    return x != null && x.ItemCategory == productionInput;
                });
                if (idx < 0) return;

                ItemObject item = roster.GetItemAtIndex(idx);
                if (item == null) return;

                WorkshopModIncomeProbe.AddInputCost(town.GetItemPrice(item));
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[量具] 原料成本前缀失败", ex);
            }
        }

        /// <summary>
        /// 【量具】Postfix：数一数「被原生门槛挡掉、**静默停产**」的次数。
        /// 原生 `CanPlayerWorkshopProduceThisCycle` 返回 false 时不生产、也不打任何日志
        /// ⇒ 玩家只看到"工坊不动了"。这个计数直接回答"为什么产出这么少/利润到顶了"。
        /// </summary>
        private static void CanProducePostfix(bool __result, Workshop workshop)
        {
            try
            {
                if (__result) return;                                              // 能生产，不算停产
                if (!WorkshopModLevelBehavior.IsPlayerWorkshop(workshop)) return;   // 只统计玩家的工坊
                WorkshopModIncomeProbe.AddSuspended();
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[量具] 停产探针失败", ex);
            }
        }

        // ==================================================================
        //  【量具 · 2026-10-07】原料**件数**（买料 / 仓库取料）
        //  维护者原话："补个买料，看看情况"（要能对账：满级工坊一天到底吃掉几件）
        // ==================================================================

        /// <summary>
        /// `ConsumeInputFromWarehouse` 的补丁目标（【修超扣】会整段接管它 ⇒ 那种情况下由那边记件数）。
        /// ⚠️ 字段声明放在这里（而不是上面的字段区）只是为了让"本组改动"集中一处、便于接手者一眼看全。
        /// </summary>
        private static MethodInfo _targetWarehouse;

        /// <summary>
        /// 【量具】Postfix：记「从城镇市场买走的原料件数」。
        ///
        /// ⚠️ **必须用 `__runOriginal` 去重**：混合取料开启时 `WorkshopModWarehousePatch.ConsumeFromTownMarketPrefix`
        ///   会返回 false **整段接管** ⇒ 原生方法体不执行；但按 Harmony 语义 **Postfix 仍会执行**
        ///   ⇒ 不加这个判断，同一笔采购会被记**两遍**（补丁路径一次、这里再一次）。
        ///   判据：`__runOriginal == false` = 原生没跑 = 已被接管 ⇒ 由补丁自己记，这里跳过。
        /// </summary>
        private static void ConsumeInputFromTownMarketPostfix(
            bool __runOriginal, int productionInputCount, Workshop workshop)
        {
            try
            {
                if (!__runOriginal) return;                                         // 被混合取料接管 ⇒ 那边记
                if (!WorkshopModSettings.EnableFeaturesCached) return;
                if (!WorkshopModLevelBehavior.IsPlayerWorkshop(workshop)) return;    // 只统计玩家工坊
                WorkshopModIncomeProbe.AddMarketInput(productionInputCount);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[量具] 买料件数探针失败", ex);
            }
        }

        /// <summary>
        /// 【量具】Postfix：记「从仓库取走的原料件数」。同样用 `__runOriginal` 去重
        /// （`WorkshopModWarehousePatch.ConsumeFromWarehousePrefix` 会整段接管）。
        ///
        /// ⚠️ 这里记的是**标称件数** `inputCount`（原生打算扣这么多）；原生在"同类物品分成多堆"时会**超扣**，
        ///   那种情况由【修超扣】接管并记**实际扣掉的件数**（更准）。
        /// </summary>
        private static void ConsumeInputFromWarehousePostfix(
            bool __runOriginal, int inputCount, Workshop workshop)
        {
            try
            {
                if (!__runOriginal) return;                                         // 被【修超扣】接管 ⇒ 那边记
                if (!WorkshopModSettings.EnableFeaturesCached) return;
                if (!WorkshopModLevelBehavior.IsPlayerWorkshop(workshop)) return;
                WorkshopModIncomeProbe.AddWarehouseInput(inputCount);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[量具] 仓库取料件数探针失败", ex);
            }
        }
    }
}
