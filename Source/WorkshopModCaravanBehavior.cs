using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.CampaignBehaviors;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Party.PartyComponents;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.Settlements.Workshops;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.Localization;
using WorkshopMod.Core;

namespace WorkshopMod
{
    /// <summary>
    /// 【工坊商队（1.1.1 设计落地）】每间玩家工坊最多 1 支，与工坊 1:1 绑定。
    ///
    /// 定位：
    ///   · 无玩家英雄队长、AI 控制（原生 CaravanPartyComponent 外壳，IsPartyTradeActive=false）；
    ///   · 商队兵员 = 自定义「工坊护卫」兵种 + 原版雇佣兵兵种（玩家在「雇佣兵」配置面板里选类型与占比）；
    ///   · 等级 Lv.1/2/3 = 50/75/100 人；升级花玩家第纳尔（15000 / 40000）；
    ///   · 虚空补员：每日日结按目标构成逐类补齐（直接 AddToCounts，不读村池、不调 MeritDataManager.AddTroops、
    ///     不建档、不登记；Merit 的 IsPlayerClanLedParty 已排除 IsCaravan）；
    ///   · 工坊失去（卖掉/城镇易手/工坊不存在）：清除商队 + 映射 + 局内播报；
    ///   · 商队被摧毁：自动保留配置，次日日结在工坊城免费重建（同等级/同兵种占比，贸易金恢复初始 15000）；
    ///   · 交易：仓库装货 + 异地逐件卖货 + 直接改 roster/金币（不调原生买卖 Action）；产出改道进仓库后不再每日收购市场商品（不调市场收购）。
    ///   · 改道只收贸易品（Item.IsTradeGood）：非贸易品（羊毛纺织工坊的 garment 衣物、武器防具等）走原生卖本地城镇，不入仓库（仓库界面非贸易品没有转移按钮）。
    ///   · 军费：工坊商队部队维持费 = 0（维护者定）；补员本身免费。
    ///   · 原料补给（1.1.1）：比例 > 0 且原生「从仓库获取原材料」开启时，跑商去有本工坊原料的城镇买回、入库；
    ///     目标重量 = 单间工坊仓库份额（6000 × 工坊等级）× 比例；多间工坊共用同一仓库，不隔开（只按数字限制）。
    ///
    /// 存档：一个键 Dictionary&lt;string,string&gt;（工坊键 → "partyId|level|weights"）；
    ///   weights = "troopId:weight,troopId:weight"；老档只有 partyId 时按 Lv.1/默认权重读取。
    /// </summary>
    public class WorkshopModCaravanBehavior : CampaignBehaviorBase
    {
        // ================= 数值 =================
        public const int CaravanFormingCost = 15000;
        public const int InitialTradeGold = 15000;
        public const int MaxLevel = 3;
        public const int Level2UpgradeCost = 15000;
        public const int Level3UpgradeCost = 40000;
        private const int NativeWarehouseBaseCapacity = 6000;
        private const float LoadFraction = 0.9f;
        private const int PerItemPriceCap = 1000;
        /// <summary>【1.1.1 原料补给】每间工坊的原料储备比例默认值（0.25 = 25%；0 = 关闭）。</summary>
        public const float DefaultMaterialRatio = 0.25f;
        /// <summary>【1.1.1 原料补给】原料储备比例上限（0.5 = 50%；20:44 维护者定：最高半仓原料）。</summary>
        public const float MaxMaterialRatio = 0.5f;
        private const float MaterialRatioStep = 0.05f;
        public const string MaterialRatioSaveKey = "WorkshopMod_CaravanMaterialRatios";

        public const string SaveDataKey = "WorkshopMod_WorkshopCaravans";

        public sealed class CaravanState
        {
            public string PartyId = "";
            public int Level = 1;
            public string Weights = "";
        }

        public sealed class ConfigRowData
        {
            public string TroopId;
            public string Name;
            public int Tier;
            public bool Unlocked;
            public int Weight;
            public int Count;
            public bool IsCustomGuard;
        }

        private static Dictionary<string, CaravanState> _records = new Dictionary<string, CaravanState>();
        private static Dictionary<string, float> _materialRatios = new Dictionary<string, float>(StringComparer.Ordinal);
        private static Campaign _boundCampaign;

        public static int GetTargetCount(int level)
        {
            if (level <= 1) return 50;
            if (level == 2) return 75;
            return 100;
        }

        public static int GetUpgradeCost(int currentLevel)
        {
            if (currentLevel == 1) return Level2UpgradeCost;
            if (currentLevel == 2) return Level3UpgradeCost;
            return 0;
        }

        // ================= 存档层 =================
        private static bool EnsureCampaignBound(bool clearIfChanged = true)
        {
            try
            {
                Campaign current = Campaign.Current;
                if (current == null) return false;
                if (ReferenceEquals(current, _boundCampaign)) return false;
                _boundCampaign = current;
                if (clearIfChanged)
                {
                    _records = new Dictionary<string, CaravanState>();
                    _materialRatios = new Dictionary<string, float>(StringComparer.Ordinal);
                    WorkshopModSubModule.LogInfo("[工坊商队] 检测到战役对象更换，已清空商队映射缓存");
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 绑定战役失败", ex);
                return false;
            }
        }

        private static Dictionary<string, string> SnapshotEncoded()
        {
            Dictionary<string, string> snap = new Dictionary<string, string>();
            try
            {
                EnsureCampaignBound();
                foreach (KeyValuePair<string, CaravanState> kv in _records)
                {
                    CaravanState s = kv.Value;
                    if (s == null) continue;
                    snap[kv.Key] = (s.PartyId ?? "") + "|" + s.Level + "|" + (s.Weights ?? "");
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 导出存档快照失败", ex);
            }
            return snap;
        }

        private static void RestoreEncoded(Dictionary<string, string> data)
        {
            try
            {
                if (data == null) return;
                int ok = 0;
                foreach (KeyValuePair<string, string> kv in data)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    string val = kv.Value ?? "";
                    string[] parts = val.Split('|');
                    CaravanState s = new CaravanState();
                    s.PartyId = parts.Length > 0 ? parts[0] : "";
                    int lv = 1;
                    if (parts.Length > 1) int.TryParse(parts[1], out lv);
                    if (lv < 1) lv = 1;
                    if (lv > MaxLevel) lv = MaxLevel;
                    s.Level = lv;
                    s.Weights = parts.Length > 2 ? parts[2] : "";
                    _records[kv.Key] = s;
                    ok++;
                }
                WorkshopModSubModule.LogInfo(string.Format("[工坊商队] 读档还原完成：{0} 条工坊商队记录", ok));
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 还原存档映射失败", ex);
            }
            finally
            {
                EnsureCampaignBound(false);
            }
        }

        private static Dictionary<string, string> SnapshotMaterialRatios()
        {
            Dictionary<string, string> snap = new Dictionary<string, string>();
            try
            {
                EnsureCampaignBound();
                foreach (KeyValuePair<string, float> kv in _materialRatios)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    snap[kv.Key] = kv.Value.ToString("0.####", CultureInfo.InvariantCulture);
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 导出原料比例快照失败", ex);
            }
            return snap;
        }

        private static void RestoreMaterialRatios(Dictionary<string, string> data)
        {
            try
            {
                if (data == null) return;
                int ok = 0;
                foreach (KeyValuePair<string, string> kv in data)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    float ratio;
                    if (!float.TryParse(kv.Value ?? "", NumberStyles.Float, CultureInfo.InvariantCulture, out ratio)) continue;
                    if (ratio < 0f) ratio = 0f;
                    if (ratio > MaxMaterialRatio) ratio = MaxMaterialRatio;
                    _materialRatios[kv.Key] = ratio;
                    ok++;
                }
                WorkshopModSubModule.LogInfo(string.Format("[工坊商队] 读档还原原料储备比例 {0} 条", ok));
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 还原原料储备比例失败", ex);
            }
        }

        public override void SyncData(IDataStore dataStore)
        {
            try
            {
                if (dataStore.IsSaving)
                {
                    Dictionary<string, string> snap = SnapshotEncoded();
                    dataStore.SyncData(SaveDataKey, ref snap);
                    Dictionary<string, string> ratios = SnapshotMaterialRatios();
                    dataStore.SyncData(MaterialRatioSaveKey, ref ratios);
                    WorkshopModSubModule.LogInfo(string.Format("[工坊商队] 存档写入 {0} 条记录 / {1} 条原料比例", snap != null ? snap.Count : 0, ratios != null ? ratios.Count : 0));
                    return;
                }
                if (dataStore.IsLoading)
                {
                    _records = new Dictionary<string, CaravanState>();
                    _materialRatios = new Dictionary<string, float>(StringComparer.Ordinal);
                    Dictionary<string, string> loaded = new Dictionary<string, string>();
                    bool has = false;
                    try { has = dataStore.SyncData(SaveDataKey, ref loaded); }
                    catch (Exception exInner)
                    {
                        WorkshopModSubModule.LogError("[工坊商队] 读取存档键失败（按无商队继续）", exInner);
                        return;
                    }
                    if (has && loaded != null && loaded.Count > 0) RestoreEncoded(loaded);
                    else WorkshopModSubModule.LogInfo("[工坊商队] 本存档没有工坊商队数据（老档/新档）");
                    Dictionary<string, string> loadedRatios = new Dictionary<string, string>();
                    bool hasRatios = false;
                    try { hasRatios = dataStore.SyncData(MaterialRatioSaveKey, ref loadedRatios); }
                    catch (Exception exRatio) { WorkshopModSubModule.LogError("[工坊商队] 读取原料比例存档失败（按默认 25% 继续）", exRatio); }
                    if (hasRatios && loadedRatios != null && loadedRatios.Count > 0) RestoreMaterialRatios(loadedRatios);
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 存档同步失败", ex);
            }
        }

        // ================= 事件 =================
        public override void RegisterEvents()
        {
            CampaignEvents.OnGameLoadedEvent.AddNonSerializedListener(this, OnGameLoaded);
            CampaignEvents.DailyTickEvent.AddNonSerializedListener(this, OnDailyTick);
            CampaignEvents.HourlyTickPartyEvent.AddNonSerializedListener(this, OnHourlyTickParty);
            CampaignEvents.SettlementEntered.AddNonSerializedListener(this, OnSettlementEntered);
            CampaignEvents.MobilePartyDestroyed.AddNonSerializedListener(this, OnMobilePartyDestroyed);
            CampaignEvents.WorkshopOwnerChangedEvent.AddNonSerializedListener(this, OnWorkshopOwnerChanged);
        }

        private void OnGameLoaded(CampaignGameStarter starter)
        {
            try
            {
                EnsureCampaignBound(false);
                PruneAndCleanup();
                RefreshCaravanNames();
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 读档校验失败", ex);
            }
        }

        // ================= 映射工具 =================
        public static string MakeKey(Workshop workshop)
        {
            return WorkshopModLevelStore.MakeKey(workshop);
        }

        private static MobileParty FindPartyById(string partyId)
        {
            try
            {
                if (string.IsNullOrEmpty(partyId)) return null;
                MBReadOnlyList<MobileParty> all = MobileParty.All;
                for (int i = 0; i < all.Count; i++)
                {
                    MobileParty p = all[i];
                    if (p != null && p.StringId == partyId) return p;
                }
                return null;
            }
            catch { return null; }
        }

        private static Workshop FindWorkshopByKey(string key)
        {
            try
            {
                if (string.IsNullOrEmpty(key)) return null;
                Workshop found = FindWorkshopInTownList(Town.AllTowns, key);
                if (found != null) return found;
                // ⚠️ 城堡市场类 mod 会把工坊挂在城堡的 Town 上（AllCastles，不在 AllTowns）
                return FindWorkshopInTownList(Town.AllCastles, key);
            }
            catch { return null; }
        }

        private static Workshop FindWorkshopInTownList(MBReadOnlyList<Town> towns, string key)
        {
            try
            {
                if (towns == null) return null;
                for (int i = 0; i < towns.Count; i++)
                {
                    Town town = towns[i];
                    if (town == null) continue;
                    Workshop[] ws = town.Workshops;
                    if (ws == null) continue;
                    for (int j = 0; j < ws.Length; j++)
                    {
                        Workshop w = ws[j];
                        if (w != null && MakeKey(w) == key) return w;
                    }
                }
            }
            catch { }
            return null;
        }

        private static CaravanState GetRecord(Workshop workshop)
        {
            try
            {
                EnsureCampaignBound();
                string key = MakeKey(workshop);
                if (key == null) return null;
                CaravanState state;
                return _records.TryGetValue(key, out state) ? state : null;
            }
            catch { return null; }
        }

        private static CaravanState GetRecordByKey(string key)
        {
            try
            {
                EnsureCampaignBound();
                if (string.IsNullOrEmpty(key)) return null;
                CaravanState state;
                return _records.TryGetValue(key, out state) ? state : null;
            }
            catch { return null; }
        }

        public static bool HasCaravanRecord(Workshop workshop)
        {
            return GetRecord(workshop) != null;
        }

        public static bool HasCaravan(Workshop workshop)
        {
            return GetCaravanParty(workshop) != null;
        }

        public static MobileParty GetCaravanParty(Workshop workshop)
        {
            try
            {
                CaravanState state = GetRecord(workshop);
                if (state == null || string.IsNullOrEmpty(state.PartyId)) return null;
                MobileParty p = FindPartyById(state.PartyId);
                if (p == null || !p.IsActive) return null;
                return p;
            }
            catch { return null; }
        }

        public static int GetCaravanLevel(Workshop workshop)
        {
            CaravanState state = GetRecord(workshop);
            return state != null ? state.Level : 0;
        }

        /// <summary>判断这支部队是不是我们的工坊商队（供家族部队界面隐藏 / 移速补正等补丁用）。</summary>
        internal static bool IsWorkshopCaravan(MobileParty party)
        {
            try
            {
                if (party == null) return false;
                EnsureCampaignBound();
                return GetKeyByParty(party) != null;
            }
            catch { return false; }
        }

        /// <summary>供 PartySizeLimit 补丁用：取这支工坊商队的当前编制上限（= 目标人数 50/75/100）；不是工坊商队返回 false。</summary>
        internal static bool TryGetCaravanSizeLimit(MobileParty party, out int limit)
        {
            limit = 0;
            try
            {
                EnsureCampaignBound();
                string key = GetKeyByParty(party);
                if (key == null) return false;
                CaravanState state = GetRecordByKey(key);
                if (state == null) return false;
                limit = GetTargetCount(state.Level);
                return limit > 0;
            }
            catch { return false; }
        }

        private static string GetKeyByParty(MobileParty party)
        {
            try
            {
                if (party == null) return null;
                foreach (KeyValuePair<string, CaravanState> kv in _records)
                {
                    if (kv.Value != null && kv.Value.PartyId == party.StringId) return kv.Key;
                }
            }
            catch { }
            return null;
        }

        /// <summary>商队显示名 = 「城镇·工坊名 的商队」（例：萨哥特·陶器工坊的商队）。</summary>
        internal static string GetCaravanName(Workshop workshop)
        {
            try
            {
                if (workshop == null) return "工坊商队";
                Settlement s = workshop.Settlement;
                string town = s != null && s.Name != null ? s.Name.ToString() : "?";
                string wn = workshop.Name != null ? workshop.Name.ToString() : "?";
                return string.Format("{0}·{1}的商队", town, wn);
            }
            catch { return "工坊商队"; }
        }

        private static void Broadcast(string text, Color color)
        {
            try
            {
                InformationManager.DisplayMessage(new InformationMessage(text, color));
            }
            catch { }
            WorkshopModSubModule.LogInfo(text);
        }

        // ================= 兵种池与权重 =================
        private static Dictionary<string, CharacterObject> BuildTroopLookup()
        {
            Dictionary<string, CharacterObject> map = new Dictionary<string, CharacterObject>(StringComparer.Ordinal);
            try
            {
                foreach (CharacterObject t in Game.Current.ObjectManager.GetObjectTypeList<CharacterObject>())
                {
                    if (t == null || t.IsHero) continue;
                    if (string.IsNullOrEmpty(t.StringId)) continue;
                    map[t.StringId] = t;
                }
            }
            catch { }
            return map;
        }

        private static bool IsMercenaryTroop(CharacterObject t)
        {
            try { return t != null && !t.IsHero && t.Occupation == Occupation.Mercenary; }
            catch { return false; }
        }

        private static bool IsCustomGuard(CharacterObject t)
        {
            return t != null && !string.IsNullOrEmpty(t.StringId) && t.StringId.StartsWith("workshop_guard_", StringComparison.Ordinal);
        }

        private static Dictionary<string, CharacterObject> GetAvailableMercenaries(int level, bool unlockedOnly = true)
        {
            Dictionary<string, CharacterObject> result = new Dictionary<string, CharacterObject>(StringComparer.Ordinal);
            try
            {
                int maxTier = 2 + Math.Max(1, Math.Min(MaxLevel, level));
                foreach (CharacterObject t in Game.Current.ObjectManager.GetObjectTypeList<CharacterObject>())
                {
                    if (!IsMercenaryTroop(t)) continue;
                    int tier = 0;
                    try { tier = t.Tier; } catch { }
                    if (tier <= 0) continue;
                    if (unlockedOnly && tier > maxTier) continue;
                    result[t.StringId] = t;
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 枚举雇佣兵兵种失败", ex);
            }
            return result;
        }

        private static Dictionary<string, int> GetDefaultWeights(int level)
        {
            Dictionary<string, int> d = new Dictionary<string, int>(StringComparer.Ordinal);
            int tier = 2 + Math.Max(1, Math.Min(MaxLevel, level));
            string suffix = "t" + tier;
            string[] ids = new string[]
            {
                "workshop_guard_infantry_" + suffix,
                "workshop_guard_crossbow_" + suffix,
                "workshop_guard_cavalry_" + suffix
            };
            int[] w = new int[] { 5, 3, 2 };
            Dictionary<string, CharacterObject> lookup = BuildTroopLookup();
            bool all = true;
            for (int i = 0; i < ids.Length; i++)
            {
                CharacterObject t;
                if (!lookup.TryGetValue(ids[i], out t) || !IsMercenaryTroop(t)) { all = false; break; }
            }
            if (all)
            {
                for (int i = 0; i < ids.Length; i++) d[ids[i]] = w[i];
                return d;
            }
            // 兜底：自定义兵种 XML 未加载时，用原版该 Tier 雇佣兵里挑最多 3 个（按名称/ID 稳定顺序）
            List<CharacterObject> pool = new List<CharacterObject>();
            foreach (KeyValuePair<string, CharacterObject> kv in GetAvailableMercenaries(level, true))
            {
                CharacterObject t = kv.Value;
                try { if (t.Tier == tier) pool.Add(t); } catch { }
            }
            pool.Sort(delegate (CharacterObject a, CharacterObject b) { return string.CompareOrdinal(a.StringId, b.StringId); });
            for (int i = 0; i < pool.Count && i < 3; i++) d[pool[i].StringId] = w[i];
            return d;
        }

        public static Dictionary<string, int> ParseWeights(string s)
        {
            Dictionary<string, int> d = new Dictionary<string, int>(StringComparer.Ordinal);
            try
            {
                if (string.IsNullOrEmpty(s)) return d;
                string[] parts = s.Split(',');
                for (int i = 0; i < parts.Length; i++)
                {
                    string p = parts[i].Trim();
                    if (p.Length == 0) continue;
                    int idx = p.LastIndexOf(':');
                    if (idx <= 0) continue;
                    string id = p.Substring(0, idx);
                    int w;
                    if (!int.TryParse(p.Substring(idx + 1), out w)) continue;
                    if (w <= 0) continue;
                    if (w > 99) w = 99;
                    d[id] = w;
                }
            }
            catch { }
            return d;
        }

        public static string SerializeWeights(Dictionary<string, int> d)
        {
            StringBuilder sb = new StringBuilder();
            try
            {
                if (d == null) return "";
                foreach (KeyValuePair<string, int> kv in d)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value <= 0) continue;
                    if (sb.Length > 0) sb.Append(',');
                    sb.Append(kv.Key).Append(':').Append(kv.Value);
                }
            }
            catch { }
            return sb.ToString();
        }

        private static Dictionary<string, int> GetEffectiveWeights(Workshop workshop, CaravanState state)
        {
            Dictionary<string, int> raw = ParseWeights(state != null ? state.Weights : null);
            Dictionary<string, CharacterObject> avail = GetAvailableMercenaries(state != null ? state.Level : 1, true);
            Dictionary<string, int> eff = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, int> kv in raw)
            {
                if (kv.Value > 0 && avail.ContainsKey(kv.Key)) eff[kv.Key] = kv.Value;
            }
            if (eff.Count == 0) return GetDefaultWeights(state != null ? state.Level : 1);
            return eff;
        }

        private static Dictionary<string, int> ComputeTargetCounts(Workshop workshop, CaravanState state)
        {
            Dictionary<string, int> target = new Dictionary<string, int>(StringComparer.Ordinal);
            try
            {
                if (state == null) return target;
                Dictionary<string, int> weights = GetEffectiveWeights(workshop, state);
                Dictionary<string, CharacterObject> lookup = BuildTroopLookup();
                List<KeyValuePair<string, int>> list = new List<KeyValuePair<string, int>>();
                int sum = 0;
                foreach (KeyValuePair<string, int> kv in weights)
                {
                    if (kv.Value <= 0) continue;
                    list.Add(kv);
                    sum += kv.Value;
                }
                if (sum <= 0 || list.Count == 0) return target;
                int total = GetTargetCount(state.Level);
                int assigned = 0;
                List<KeyValuePair<string, double>> remainders = new List<KeyValuePair<string, double>>();
                for (int i = 0; i < list.Count; i++)
                {
                    double exact = (double)total * list[i].Value / sum;
                    int n = (int)Math.Floor(exact);
                    target[list[i].Key] = n;
                    assigned += n;
                    remainders.Add(new KeyValuePair<string, double>(list[i].Key, exact - n));
                }
                remainders.Sort(delegate (KeyValuePair<string, double> a, KeyValuePair<string, double> b)
                {
                    int c = b.Value.CompareTo(a.Value);
                    if (c != 0) return c;
                    return string.CompareOrdinal(a.Key, b.Key);
                });
                int left = total - assigned;
                for (int i = 0; i < remainders.Count && left > 0; i++)
                {
                    string id = remainders[i].Key;
                    target[id] = target[id] + 1;
                    left--;
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 计算目标编制失败", ex);
            }
            return target;
        }

        /// <summary>工坊商队必须无英雄队长：清掉 LeaderHero 与成员表里的英雄（旧存档可能通过旧界面/其它方式塞过指挥官）。</summary>
        private static void EnforceNoLeaderAndRemoveHeroes(MobileParty party)
        {
            try
            {
                if (party == null) return;
                bool changed = false;
                try
                {
                    if (party.LeaderHero != null)
                    {
                        party.ChangePartyLeader(null);
                        changed = true;
                    }
                }
                catch { }
                TroopRoster roster = party.MemberRoster;
                if (roster != null)
                {
                    List<TroopRosterElement> snap = new List<TroopRosterElement>();
                    for (int i = 0; i < roster.Count; i++) snap.Add(roster.GetElementCopyAtIndex(i));
                    for (int i = 0; i < snap.Count; i++)
                    {
                        CharacterObject troop = snap[i].Character;
                        if (troop == null || !troop.IsHero) continue;
                        int num = snap[i].Number;
                        if (num > 0)
                        {
                            roster.AddToCounts(troop, -num);
                            changed = true;
                        }
                    }
                }
                if (changed && WorkshopModDebug.MasterEnabled)
                {
                    WorkshopModDebug.Log("工坊商队", "已清理商业队里的英雄队长/英雄成员（工坊商队保持无队长）");
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 清理英雄队长失败", ex);
            }
        }

        private static void ApplyTargetRoster(Workshop workshop, MobileParty party, CaravanState state, bool log)
        {
            try
            {
                if (workshop == null || party == null || state == null) return;
                EnforceNoLeaderAndRemoveHeroes(party);
                Dictionary<string, int> target = ComputeTargetCounts(workshop, state);
                if (target.Count == 0) return;
                Dictionary<string, CharacterObject> lookup = BuildTroopLookup();
                TroopRoster roster = party.MemberRoster;

                // 先移除不在目标里 / 超编的兵（保留目标兵种里不超编的存活者；含伤员计数）
                List<TroopRosterElement> snapshot = new List<TroopRosterElement>();
                for (int i = 0; i < roster.Count; i++) snapshot.Add(roster.GetElementCopyAtIndex(i));
                for (int i = 0; i < snapshot.Count; i++)
                {
                    CharacterObject troop = snapshot[i].Character;
                    if (troop == null || troop.IsHero) continue;
                    int want;
                    if (!target.TryGetValue(troop.StringId, out want)) want = 0;
                    int cur = roster.GetTroopCount(troop);
                    if (cur > want) roster.AddToCounts(troop, -(cur - want));
                }
                int added = 0;
                foreach (KeyValuePair<string, int> kv in target)
                {
                    CharacterObject troop;
                    if (!lookup.TryGetValue(kv.Key, out troop)) continue;
                    int cur = roster.GetTroopCount(troop);
                    int need = kv.Value - cur;
                    if (need > 0)
                    {
                        roster.AddToCounts(troop, need);
                        added += need;
                    }
                }
                if (log && added > 0)
                {
                    WorkshopModSubModule.LogInfo(string.Format(
                        "[工坊商队] 虚空补员：{0} 补入 {1} 人，现 {2} 人（Lv.{3}）",
                        workshop.Name, added, party.MemberRoster.TotalManCount, state.Level));
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 应用虚空编制失败", ex);
            }
        }

        // ================= UI 查询/动作 =================
        public static bool CanCreateForUi(Workshop workshop, out string detail)
        {
            detail = null;
            try
            {
                if (!WorkshopModSettings.EnableFeaturesCached) { detail = "工坊扩展功能已关闭"; return false; }
                if (!WorkshopModLevelBehavior.IsPlayerWorkshop(workshop)) { detail = "这不是你的工坊"; return false; }
                if (HasCaravanRecord(workshop)) { detail = "该工坊已有一支工坊商队（每间工坊限 1 支）"; return false; }
                Hero player = Hero.MainHero;
                if (player == null) { detail = "取不到玩家角色"; return false; }
                if (player.Gold < CaravanFormingCost)
                {
                    detail = string.Format("金币不足（组建需要 {0}，你只有 {1}）", CaravanFormingCost, player.Gold);
                    return false;
                }
                detail = string.Format("组建工坊商队 Lv.1（50 人）— 花费 {0}（初始贸易金 {1}）", CaravanFormingCost, InitialTradeGold);
                return true;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 查询可用性失败", ex);
                detail = "内部错误";
                return false;
            }
        }

        public static bool CanUpgradeForUi(Workshop workshop, out string detail)
        {
            detail = null;
            try
            {
                if (!WorkshopModSettings.EnableFeaturesCached) { detail = "工坊扩展功能已关闭"; return false; }
                if (!WorkshopModLevelBehavior.IsPlayerWorkshop(workshop)) { detail = "这不是你的工坊"; return false; }
                CaravanState state = GetRecord(workshop);
                if (state == null) { detail = "尚未组建工坊商队"; return false; }
                if (state.Level >= MaxLevel) { detail = string.Format("工坊商队已满级 Lv.{0}（{1} 人）", MaxLevel, GetTargetCount(MaxLevel)); return false; }
                int cost = GetUpgradeCost(state.Level);
                Hero player = Hero.MainHero;
                if (player == null) { detail = "取不到玩家角色"; return false; }
                if (player.Gold < cost)
                {
                    detail = string.Format("金币不足（升级 Lv.{0}→{1} 需要 {2}，你只有 {3}）", state.Level, state.Level + 1, cost, player.Gold);
                    return false;
                }
                detail = string.Format("升级工坊商队 Lv.{0}→{1}（{2} 人）— 花费 {3}",
                    state.Level, state.Level + 1, GetTargetCount(state.Level + 1), cost);
                return true;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 查询升级可用性失败", ex);
                detail = "内部错误";
                return false;
            }
        }

        public static string GetCaravanButtonHint(Workshop workshop)
        {
            try
            {
                CaravanState state = GetRecord(workshop);
                if (state == null)
                {
                    string d;
                    CanCreateForUi(workshop, out d);
                    return string.IsNullOrEmpty(d) ? "工坊商队" : d;
                }
                if (state.Level >= MaxLevel) return string.Format("工坊商队 Lv.{0}（{1} 人，满级）", state.Level, GetTargetCount(state.Level));
                string detail;
                if (CanUpgradeForUi(workshop, out detail)) return detail;
                return string.IsNullOrEmpty(detail) ? string.Format("工坊商队 Lv.{0}（{1} 人）", state.Level, GetTargetCount(state.Level)) : detail;
            }
            catch { return "工坊商队"; }
        }

        public static bool IsCaravanButtonEnabled(Workshop workshop)
        {
            try
            {
                string d;
                return CanCreateForUi(workshop, out d) || CanUpgradeForUi(workshop, out d);
            }
            catch { return false; }
        }

        public static CharacterObject GetMercenaryTroop(string troopId)
        {
            try
            {
                if (string.IsNullOrEmpty(troopId) || Game.Current == null) return null;
                return Game.Current.ObjectManager.GetObject<CharacterObject>(troopId);
            }
            catch { return null; }
        }

        public static bool IsCustomGuardId(string troopId)
        {
            return !string.IsNullOrEmpty(troopId) && troopId.StartsWith("workshop_guard_", StringComparison.Ordinal);
        }

        public static Dictionary<string, int> GetTargetCountsForUi(Workshop workshop)
        {
            try
            {
                CaravanState state = GetRecord(workshop);
                if (state == null) return new Dictionary<string, int>();
                return ComputeTargetCounts(workshop, state);
            }
            catch { return new Dictionary<string, int>(); }
        }

        public static int GetWeightsSumForUi(Workshop workshop)
        {
            try
            {
                CaravanState state = GetRecord(workshop);
                if (state == null) return 0;
                int sum = 0;
                foreach (KeyValuePair<string, int> kv in GetEffectiveWeights(workshop, state)) sum += kv.Value;
                return sum;
            }
            catch { return 0; }
        }

        private static string ShortTroopName(CharacterObject troop, string fallbackId)
        {
            try
            {
                if (troop == null) return fallbackId ?? "?";
                if (IsCustomGuard(troop))
                {
                    string id = troop.StringId ?? "";
                    if (id.IndexOf("infantry", StringComparison.OrdinalIgnoreCase) >= 0) return "步战";
                    if (id.IndexOf("crossbow", StringComparison.OrdinalIgnoreCase) >= 0) return "弩手";
                    if (id.IndexOf("horsearcher", StringComparison.OrdinalIgnoreCase) >= 0) return "骑射";
                    if (id.IndexOf("cavalry", StringComparison.OrdinalIgnoreCase) >= 0) return "骑手";
                }
                return troop.Name != null ? troop.Name.ToString() : (fallbackId ?? "?");
            }
            catch { return fallbackId ?? "?"; }
        }

        public static string GetSummaryText(Workshop workshop)
        {
            try
            {
                CaravanState state = GetRecord(workshop);
                if (state == null) return "工坊护卫：未组建";
                MobileParty party = GetCaravanParty(workshop);
                if (party == null || !party.IsActive)
                {
                    return string.Format("工坊护卫：Lv.{0} · {1} 人（次日自动重建中）", state.Level, GetTargetCount(state.Level));
                }
                Dictionary<string, int> target = ComputeTargetCounts(workshop, state);
                Dictionary<string, CharacterObject> lookup = BuildTroopLookup();
                StringBuilder sb = new StringBuilder();
                int total = party.MemberRoster.TotalManCount;
                int shown = 0;
                foreach (KeyValuePair<string, int> kv in target)
                {
                    if (kv.Value <= 0) continue;
                    CharacterObject troop;
                    lookup.TryGetValue(kv.Key, out troop);
                    if (troop == null) continue;
                    if (shown > 0) sb.Append(" / ");
                    sb.Append(ShortTroopName(troop, kv.Key)).Append(" ").Append(kv.Value);
                    shown++;
                    if (shown >= 3) break;
                }
                if (target.Count > 3) sb.Append(" 等").Append(target.Count).Append("种");
                return string.Format("工坊护卫：Lv.{0} · {1} 人｜{2}", state.Level, total, sb.ToString());
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 生成数量摘要失败", ex);
                return "工坊护卫：?";
            }
        }

        public static bool TryCreateCaravan(Workshop workshop, out string failReason)
        {
            failReason = null;
            try
            {
                string detail;
                if (!CanCreateForUi(workshop, out detail)) { failReason = detail; return false; }
                Hero player = Hero.MainHero;
                Settlement settlement = workshop.Settlement;
                if (settlement == null || settlement.Town == null) { failReason = "工坊所在城镇异常"; return false; }
                EnsureCampaignBound();
                string key = MakeKey(workshop);
                if (key == null) { failReason = "工坊键异常"; return false; }
                CaravanState state = new CaravanState();
                state.PartyId = "";
                state.Level = 1;
                state.Weights = "";
                string err;
                MobileParty party = CreateCaravanPartyForWorkshop(workshop, state, out err);
                if (party == null) { failReason = err ?? "组建工坊商队失败"; WorkshopModSubModule.LogInfo("[工坊商队] 组建失败：" + failReason); return false; }
                state.PartyId = party.StringId;
                _records[key] = state;
                player.Gold -= CaravanFormingCost;
                string wname = workshop.Name != null ? workshop.Name.ToString() : workshop.Tag;
                Broadcast(string.Format("[工坊商队] {0} 已组建 Lv.1（50 人，花费 {1}）", wname, CaravanFormingCost), Colors.Green);
                return true;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 组建失败", ex);
                failReason = "内部错误（详见运行日志）";
                return false;
            }
        }

        public static bool TryUpgradeCaravan(Workshop workshop, out string failReason)
        {
            failReason = null;
            try
            {
                string detail;
                if (!CanUpgradeForUi(workshop, out detail)) { failReason = detail; return false; }
                CaravanState state = GetRecord(workshop);
                Hero player = Hero.MainHero;
                int cost = GetUpgradeCost(state.Level);
                player.Gold -= cost;
                state.Level++;
                MobileParty party = GetCaravanParty(workshop);
                if (party != null) ApplyTargetRoster(workshop, party, state, true);
                string wname = workshop.Name != null ? workshop.Name.ToString() : workshop.Tag;
                Broadcast(string.Format("[工坊商队] {0} 的工坊商队已升级到 Lv.{1}（{2} 人，花费 {3}）",
                    wname, state.Level, GetTargetCount(state.Level), cost), Colors.Green);
                return true;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 升级失败", ex);
                failReason = "内部错误（详见运行日志）";
                return false;
            }
        }

        /// <summary>解散当前工坊商队（维护者定）：销毁实体并整条移除记录；重建从 Lv.1 重新开始、权重回默认。</summary>
        public static bool TryDisbandCaravan(Workshop workshop, out string failReason)
        {
            failReason = null;
            try
            {
                if (!WorkshopModSettings.EnableFeaturesCached) { failReason = "工坊扩展功能已关闭"; return false; }
                if (!WorkshopModLevelBehavior.IsPlayerWorkshop(workshop)) { failReason = "这不是你的工坊"; return false; }
                EnsureCampaignBound();
                string key = MakeKey(workshop);
                if (key == null) { failReason = "工坊键异常"; return false; }
                CaravanState state;
                if (!_records.TryGetValue(key, out state) || state == null) { failReason = "尚未组建工坊商队"; return false; }
                MobileParty party = string.IsNullOrEmpty(state.PartyId) ? null : FindPartyById(state.PartyId);
                // 先移除记录再销毁实体：OnMobilePartyDestroyed 查不到键，不会触发「次日自动重建」。
                _records.Remove(key);
                if (party != null && party.IsActive)
                {
                    try
                    {
                        try { EnforceNoLeaderAndRemoveHeroes(party); } catch { }
                        DestroyPartyAction.Apply(null, party);
                    }
                    catch (Exception exDel)
                    {
                        // 销毁失败：回滚记录，避免留下「实体还在但记录没了」的半解散商队
                        try { _records[key] = state; } catch { }
                        WorkshopModSubModule.LogError("[工坊商队] 解散时销毁实体失败（记录已回滚）", exDel);
                        failReason = "解散失败（详见运行日志）";
                        return false;
                    }
                }
                string wname = workshop.Name != null ? workshop.Name.ToString() : key;
                Broadcast(string.Format("[工坊商队] {0} 的工坊商队已解散（重建需从 Lv.1 重新开始）", wname), Colors.Yellow);
                WorkshopModSubModule.LogInfo("[工坊商队] 已解散：" + key + "（重建从 Lv.1 开始）");
                return true;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 解散失败", ex);
                failReason = "解散失败（详见运行日志）";
                return false;
            }
        }

        // ================= 「雇佣兵」配置面板数据 =================
        public static List<ConfigRowData> GetConfigRows(Workshop workshop)
        {
            List<ConfigRowData> rows = new List<ConfigRowData>();
            try
            {
                CaravanState state = GetRecord(workshop);
                int level = state != null ? state.Level : 1;
                Dictionary<string, int> weights = state != null ? GetEffectiveWeights(workshop, state) : GetDefaultWeights(1);
                Dictionary<string, CharacterObject> all = GetAvailableMercenaries(level, false);
                MobileParty party = GetCaravanParty(workshop);
                Dictionary<string, int> target = state != null ? ComputeTargetCounts(workshop, state) : new Dictionary<string, int>();
                List<CharacterObject> list = new List<CharacterObject>();
                foreach (KeyValuePair<string, CharacterObject> kv in all) list.Add(kv.Value);
                list.Sort(delegate (CharacterObject a, CharacterObject b)
                {
                    int ta = 0, tb = 0;
                    try { ta = a.Tier; } catch { }
                    try { tb = b.Tier; } catch { }
                    int c = ta.CompareTo(tb);
                    if (c != 0) return c;
                    return string.CompareOrdinal(a.StringId, b.StringId);
                });
                for (int i = 0; i < list.Count; i++)
                {
                    CharacterObject t = list[i];
                    int tier = 0;
                    try { tier = t.Tier; } catch { }
                    ConfigRowData row = new ConfigRowData();
                    row.TroopId = t.StringId;
                    row.Name = t.Name != null ? t.Name.ToString() : t.StringId;
                    row.Tier = tier;
                    row.Unlocked = tier <= 2 + Math.Max(1, Math.Min(MaxLevel, level));
                    int w;
                    weights.TryGetValue(t.StringId, out w);
                    row.Weight = w;
                    int c = 0;
                    if (party != null) c = party.MemberRoster.GetTroopCount(t);
                    else target.TryGetValue(t.StringId, out c);
                    row.Count = c;
                    row.IsCustomGuard = IsCustomGuard(t);
                    rows.Add(row);
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 读取雇佣兵配置失败", ex);
            }
            return rows;
        }

        public static bool SetWeights(Workshop workshop, Dictionary<string, int> weights, out string reason)
        {
            reason = null;
            try
            {
                CaravanState state = GetRecord(workshop);
                if (state == null) { reason = "尚未组建工坊商队"; return false; }
                if (weights == null || weights.Count == 0) { state.Weights = ""; }
                else
                {
                    Dictionary<string, int> clean = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (KeyValuePair<string, int> kv in weights)
                    {
                        if (kv.Value <= 0) continue;
                        clean[kv.Key] = Math.Min(99, kv.Value);
                    }
                    state.Weights = SerializeWeights(clean);
                }
                MobileParty party = GetCaravanParty(workshop);
                if (party != null) ApplyTargetRoster(workshop, party, state, true);
                return true;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 保存雇佣兵配置失败", ex);
                reason = "内部错误";
                return false;
            }
        }

        public static bool GetEffectiveWeightsForUi(Workshop workshop, out Dictionary<string, int> weights)
        {
            weights = new Dictionary<string, int>();
            try
            {
                CaravanState state = GetRecord(workshop);
                if (state == null) return false;
                weights = GetEffectiveWeights(workshop, state);
                return true;
            }
            catch { return false; }
        }

        public static Dictionary<string, int> GetConfigWeightsClone(Workshop workshop)
        {
            Dictionary<string, int> w = new Dictionary<string, int>(StringComparer.Ordinal);
            try
            {
                CaravanState state = GetRecord(workshop);
                if (state == null) return w;
                foreach (KeyValuePair<string, int> kv in GetEffectiveWeights(workshop, state)) w[kv.Key] = kv.Value;
            }
            catch { }
            return w;
        }

        // ================= 组建/自动重建 =================
        private static MobileParty CreateCaravanPartyForWorkshop(Workshop workshop, CaravanState state, out string err)
        {
            err = null;
            Settlement settlement = workshop.Settlement;
            Hero owner = Hero.MainHero;
            if (settlement == null || owner == null) { err = "缺少城镇或玩家角色"; return null; }

            PartyTemplateObject template = null;
            CultureObject culture = settlement.Culture;
            if (culture == null) culture = owner.Culture;
            if (culture != null && culture.CaravanPartyTemplates != null)
            {
                MBReadOnlyList<PartyTemplateObject> list = culture.CaravanPartyTemplates;
                for (int i = 0; i < list.Count; i++)
                {
                    PartyTemplateObject t = list[i];
                    if (t == null) continue;
                    if (t.ShipHulls == null || t.ShipHulls.Count == 0) { template = t; break; }
                }
            }
            if (template == null) { err = "找不到可用的陆地商队模板"; return null; }

            CaravanPartyComponent component = null;
            try
            {
                ConstructorInfo ctor = null;
                ConstructorInfo[] ctors = typeof(CaravanPartyComponent).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                for (int i = 0; i < ctors.Length; i++)
                {
                    ParameterInfo[] ps = ctors[i].GetParameters();
                    if (ps.Length == 5 && ps[0].ParameterType == typeof(Settlement) && ps[1].ParameterType == typeof(Hero)
                        && ps[2].ParameterType == typeof(Hero) && ps[3].ParameterType == typeof(bool))
                    {
                        ctor = ctors[i];
                        break;
                    }
                }
                if (ctor == null) { err = "CaravanPartyComponent 构造签名变化"; return null; }
                component = ctor.Invoke(new object[] { settlement, owner, null, false, null }) as CaravanPartyComponent;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 构造 CaravanPartyComponent 失败", ex);
                err = "构造商队组件失败";
                return null;
            }
            if (component == null) { err = "构造商队组件失败"; return null; }

            MobileParty party = null;
            try
            {
                party = MobileParty.CreateParty("workshop_guard_caravan_" + settlement.StringId.ToLowerInvariant(), component);
                if (party == null) { err = "MobileParty.CreateParty 返回空"; return null; }
                party.InitializeMobilePartyAtPosition(template, settlement.GatePosition);
                // 清掉模板兵（工坊商队不带原版商队模板兵与 CaravanMaster；由虚空编制接管）
                party.MemberRoster.Clear();
                ApplyTargetRoster(workshop, party, state, false);

                // 驮畜（保持原版商队运力口径：最便宜非商品驮畜 × 兵力 0.5）
                try
                {
                    ItemObject pack = null;
                    int bestValue = 10000;
                    foreach (ItemObject item in Game.Current.ObjectManager.GetObjectTypeList<ItemObject>())
                    {
                        if (item == null) continue;
                        if (item.ItemCategory == DefaultItemCategories.PackAnimal && !item.NotMerchandise && item.Value < bestValue)
                        {
                            pack = item;
                            bestValue = item.Value;
                        }
                    }
                    if (pack != null)
                    {
                        int count = (int)(party.MemberRoster.TotalManCount * 0.5f);
                        if (count > 0) party.ItemRoster.AddToCounts(pack, count);
                    }
                }
                catch (Exception exPack)
                {
                    WorkshopModSubModule.LogError("[工坊商队] 加驮畜失败（继续）", exPack);
                }

                try { party.Party.SetCustomName(new TextObject(GetCaravanName(workshop))); } catch { }
                party.PartyTradeGold = InitialTradeGold;

                try
                {
                    if (settlement.Party.MapEvent == null && settlement.SiegeEvent == null)
                    {
                        party.SetMoveGoToSettlement(settlement, MobileParty.NavigationType.Default, false);
                        party.RecalculateShortTermBehavior();
                        EnterSettlementAction.ApplyForParty(party, settlement);
                    }
                    else party.SetMoveModeHold();
                }
                catch (Exception exPos)
                {
                    WorkshopModSubModule.LogError("[工坊商队] 入场初始化失败（留在城门外）", exPos);
                }
                return party;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 初始化商队失败", ex);
                err = "初始化商队失败";
                return null;
            }
        }

        // ================= 产出出口接管（供 UpgradePatch 调用） =================
        internal static bool TryRedirectOutputToWarehouse(EquipmentElement outputItem, Workshop workshop, bool effectCapital)
        {
            try
            {
                if (workshop == null || outputItem.IsEmpty) return false;
                // ⚠️ 仓库界面（InventoryMode.Warehouse）只允许转移 Item.IsTradeGood 的物品（SPItemVM.cs:487）
                //    ⇒ 非贸易品（羊毛纺织工坊的 garment 衣物、武器防具等）绝不能改道入库，否则仓库里没有转移按钮。
                //    非贸易品放行 ⇒ 原生 ProduceAnOutputToTown 按原版卖给本地城镇。
                if (outputItem.Item == null || !outputItem.Item.IsTradeGood) return false;
                MobileParty party = GetCaravanParty(workshop);
                if (party == null) return false;
                Settlement settlement = workshop.Settlement;
                if (settlement == null || settlement.Town == null) return false;
                ItemRoster warehouse = GetWarehouseRoster(settlement);
                if (warehouse == null) return false;
                int capacity = GetWarehouseCapacity(settlement);
                float weight = GetRosterWeight(warehouse);
                float itemWeight = outputItem.Weight;
                if (capacity > 0 && weight + itemWeight > capacity) return false;

                int payable = 0;
                if (effectCapital)
                {
                    Town town = settlement.Town;
                    int native = Math.Min(PerItemPriceCap, town.GetItemPrice(outputItem));
                    float bonus = 1f;
                    int level = WorkshopModLevelStore.GetLevel(workshop);
                    if (level > WorkshopModLevelTable.MinLevel) bonus = WorkshopModLevelTable.GetIncomeMultiplier(level);
                    int wanted = Math.Min(PerItemPriceCap, (int)Math.Floor(native * (bonus > 1f ? bonus : 1f)));
                    payable = Math.Min(wanted, Math.Max(0, party.PartyTradeGold));
                    if (payable > 0)
                    {
                        party.PartyTradeGold -= payable;
                        workshop.ChangeGold(payable);
                    }
                    try { WorkshopModIncomeProbe.AddOutput(payable, 0); } catch { }
                }
                warehouse.AddToCounts(outputItem, 1);
                if (WorkshopModDebug.MasterEnabled)
                {
                    WorkshopModDebug.Log("工坊商队", string.Format(
                        "成品改道入库：{0} 件 → 仓库；商队垫付 {1}（商队余 {2}）",
                        outputItem.Item != null ? outputItem.Item.Name.ToString() : "?", payable, party.PartyTradeGold));
                }
                return true;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 产出改道失败（本件交回原生）", ex);
                return false;
            }
        }

        internal static bool HasWarehouseRoom(Workshop workshop)
        {
            try
            {
                if (workshop == null) return false;
                Settlement settlement = workshop.Settlement;
                if (settlement == null) return false;
                ItemRoster warehouse = GetWarehouseRoster(settlement);
                if (warehouse == null) return false;
                int capacity = GetWarehouseCapacity(settlement);
                if (capacity <= 0) return false;
                return GetRosterWeight(warehouse) < capacity - 0.5f;
            }
            catch { return false; }
        }

        private static MethodInfo _getWarehouseRosterMethod;
        private static ItemRoster GetWarehouseRoster(Settlement settlement)
        {
            try
            {
                if (settlement == null || Campaign.Current == null) return null;
                WorkshopsCampaignBehavior behavior = Campaign.Current.GetCampaignBehavior<WorkshopsCampaignBehavior>();
                if (behavior == null) return null;
                if (_getWarehouseRosterMethod == null)
                {
                    _getWarehouseRosterMethod = typeof(WorkshopsCampaignBehavior).GetMethod(
                        "GetWarehouseRoster", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                        null, new Type[] { typeof(Settlement) }, null);
                }
                if (_getWarehouseRosterMethod == null) return null;
                return _getWarehouseRosterMethod.Invoke(behavior, new object[] { settlement }) as ItemRoster;
            }
            catch { return null; }
        }

        private static int GetWarehouseCapacity(Settlement settlement)
        {
            try
            {
                int counted;
                int scaled = WorkshopModWarehousePatch.GetScaledCapacity(null, settlement, out counted);
                if (scaled > 0) return scaled;
            }
            catch { }
            return NativeWarehouseBaseCapacity;
        }

        private static float GetRosterWeight(ItemRoster roster)
        {
            float weight = 0f;
            try
            {
                if (roster == null) return 0f;
                for (int i = 0; i < roster.Count; i++) weight += roster.GetElementCopyAtIndex(i).GetRosterElementWeight();
            }
            catch { }
            return weight;
        }

        private static HashSet<ItemCategory> GetOutputCategories(Workshop workshop)
        {
            HashSet<ItemCategory> set = new HashSet<ItemCategory>();
            try
            {
                if (workshop == null || workshop.WorkshopType == null || workshop.WorkshopType.Productions == null) return set;
                foreach (WorkshopType.Production production in workshop.WorkshopType.Productions)
                {
                    if (production.Outputs == null) continue;
                    foreach (var output in production.Outputs)
                    {
                        ItemCategory cat = output.Item1;
                        if (cat != null) set.Add(cat);
                    }
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 读取工坊产出类别失败", ex);
            }
            return set;
        }

        // ================= 1.1.1 原料补给（自动采购原料入仓） =================

        /// <summary>工坊生产所需原料类别（全部 productions 的 Inputs 并集）。</summary>
        public static HashSet<ItemCategory> GetInputCategories(Workshop workshop)
        {
            HashSet<ItemCategory> set = new HashSet<ItemCategory>();
            try
            {
                if (workshop == null || workshop.WorkshopType == null || workshop.WorkshopType.Productions == null) return set;
                foreach (WorkshopType.Production production in workshop.WorkshopType.Productions)
                {
                    if (production.Inputs == null) continue;
                    foreach (var input in production.Inputs)
                    {
                        ItemCategory cat = input.Item1;
                        if (cat != null) set.Add(cat);
                    }
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 读取工坊原料类别失败", ex);
            }
            return set;
        }

        /// <summary>该工坊的原料储备比例（0..MaxMaterialRatio）；未设置过 = DefaultMaterialRatio（0.25）。</summary>
        public static float GetMaterialRatio(Workshop workshop)
        {
            try
            {
                if (workshop == null) return 0f;
                EnsureCampaignBound();
                string key = MakeKey(workshop);
                if (string.IsNullOrEmpty(key)) return DefaultMaterialRatio;
                float ratio;
                if (_materialRatios.TryGetValue(key, out ratio))
                {
                    if (ratio < 0f) ratio = 0f;
                    if (ratio > MaxMaterialRatio) ratio = MaxMaterialRatio;
                    return ratio;
                }
                return DefaultMaterialRatio;
            }
            catch { return DefaultMaterialRatio; }
        }

        /// <summary>设置该工坊的原料储备比例（0..MaxMaterialRatio，按 5% 步进取整）；0 = 关闭。</summary>
        public static void SetMaterialRatio(Workshop workshop, float ratio)
        {
            try
            {
                if (workshop == null) return;
                EnsureCampaignBound();
                string key = MakeKey(workshop);
                if (string.IsNullOrEmpty(key)) return;
                if (ratio < 0f) ratio = 0f;
                if (ratio > MaxMaterialRatio) ratio = MaxMaterialRatio;
                float stepped = (float)Math.Round(ratio / MaterialRatioStep) * MaterialRatioStep;
                if (stepped < 0f) stepped = 0f;
                if (stepped > MaxMaterialRatio) stepped = MaxMaterialRatio;
                float old;
                bool had = _materialRatios.TryGetValue(key, out old);
                _materialRatios[key] = stepped;
                if (!had || Math.Abs(old - stepped) > 0.001f)
                {
                    WorkshopModSubModule.LogInfo(string.Format("[工坊商队] 原料储备比例 {0} → {1}%", key, (int)Math.Round(stepped * 100f)));
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 设置原料储备比例失败", ex);
            }
        }

        /// <summary>单间工坊的仓库容量份额 = 原生基准 6000 × 该工坊等级（本 mod「仓库容量随工坊等级」口径）。</summary>
        public static float GetWorkshopCapacityShare(Workshop workshop)
        {
            try
            {
                if (workshop == null) return 0f;
                int level = WorkshopModLevelStore.GetLevel(workshop);
                if (level < WorkshopModLevelTable.MinLevel) level = WorkshopModLevelTable.MinLevel;
                return (float)NativeWarehouseBaseCapacity * (float)level;
            }
            catch { return 0f; }
        }

        /// <summary>该工坊的原料目标库存重量（= 单间份额 × 比例）。</summary>
        public static float GetMaterialTargetWeight(Workshop workshop)
        {
            try
            {
                float share = GetWorkshopCapacityShare(workshop);
                if (share <= 0f) return 0f;
                return share * GetMaterialRatio(workshop);
            }
            catch { return 0f; }
        }

        /// <summary>原生「从仓库获取原材料」开关（关 ⇒ 工坊不从仓库取料，本功能不采购）。</summary>
        private static bool IsWarehouseInputOn(Workshop workshop)
        {
            try
            {
                if (workshop == null || Campaign.Current == null) return false;
                WorkshopsCampaignBehavior behavior = Campaign.Current.GetCampaignBehavior<WorkshopsCampaignBehavior>();
                IWorkshopWarehouseCampaignBehavior wb = behavior as IWorkshopWarehouseCampaignBehavior;
                return wb != null && wb.IsGettingInputsFromWarehouse(workshop);
            }
            catch { return false; }
        }

        /// <summary>某类别在 roster 里的总重量。</summary>
        private static float GetCategoryWeight(ItemRoster roster, ItemCategory cat)
        {
            float weight = 0f;
            try
            {
                if (roster == null || cat == null) return 0f;
                for (int i = 0; i < roster.Count; i++)
                {
                    ItemRosterElement el = roster.GetElementCopyAtIndex(i);
                    EquipmentElement eq = el.EquipmentElement;
                    ItemObject item = eq.Item;
                    if (item == null || item.ItemCategory != cat) continue;
                    weight += el.GetRosterElementWeight();
                }
            }
            catch { }
            return weight;
        }

        /// <summary>某组类别在 roster 里的总重量。</summary>
        private static float GetRawWeight(ItemRoster roster, HashSet<ItemCategory> inputCats)
        {
            float weight = 0f;
            try
            {
                if (roster == null || inputCats == null || inputCats.Count == 0) return 0f;
                for (int i = 0; i < roster.Count; i++)
                {
                    ItemRosterElement el = roster.GetElementCopyAtIndex(i);
                    EquipmentElement eq = el.EquipmentElement;
                    ItemObject item = eq.Item;
                    if (item == null || !inputCats.Contains(item.ItemCategory)) continue;
                    weight += el.GetRosterElementWeight();
                }
            }
            catch { }
            return weight;
        }

        /// <summary>
        /// 计算每种原料的分类采购缺口（重量）：目标总量 = 本工坊仓库份额 × 比例，平均分给各原料类别；
        /// 现有库存 = 工坊城仓库 + 商队随身里对应类别的重量。开关未开/比例为 0/库存已够 ⇒ false。
        /// </summary>
        private static bool ComputeMaterialNeeds(Workshop workshop, MobileParty party, HashSet<ItemCategory> inputCats, out Dictionary<ItemCategory, float> needs, out float totalNeed)
        {
            needs = new Dictionary<ItemCategory, float>();
            totalNeed = 0f;
            try
            {
                if (workshop == null || party == null || inputCats == null || inputCats.Count == 0) return false;
                if (!IsWarehouseInputOn(workshop)) return false;
                float ratio = GetMaterialRatio(workshop);
                if (ratio <= 0f) return false;
                Settlement home = workshop.Settlement;
                if (home == null) return false;
                ItemRoster warehouse = GetWarehouseRoster(home);
                if (warehouse == null) return false;
                float target = ratio * GetWorkshopCapacityShare(workshop);
                if (target <= 0f) return false;
                float perCat = target / (float)inputCats.Count;
                foreach (ItemCategory cat in inputCats)
                {
                    if (cat == null) continue;
                    float cur = GetCategoryWeight(warehouse, cat) + GetCategoryWeight(party.ItemRoster, cat);
                    float need = perCat - cur;
                    if (need > 0.01f)
                    {
                        needs[cat] = need;
                        totalNeed += need;
                    }
                }
                return totalNeed > 0.01f;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 计算原料缺口失败", ex);
                needs.Clear();
                totalNeed = 0f;
                return false;
            }
        }

        /// <summary>选原料采购地：优先本工坊缺的原料在市场上存量多、离工坊城近的城镇。</summary>
        private static Town ChooseMaterialDestination(Workshop workshop, MobileParty party, HashSet<ItemCategory> inputCats)
        {
            try
            {
                if (workshop == null || party == null || inputCats == null || inputCats.Count == 0) return null;
                if (party.PartyTradeGold <= 0) return null;
                Dictionary<ItemCategory, float> needs;
                float totalNeed;
                if (!ComputeMaterialNeeds(workshop, party, inputCats, out needs, out totalNeed)) return null;
                Settlement home = workshop.Settlement;
                if (home == null) return null;
                ItemRoster homeWarehouse = GetWarehouseRoster(home);
                if (homeWarehouse == null) return null;
                float homeFree = (float)GetWarehouseCapacity(home) - GetRosterWeight(homeWarehouse);
                if (homeFree <= 0.5f) return null;
                float homeRoom = homeFree - GetRawWeight(party.ItemRoster, inputCats);
                if (homeRoom <= 0.5f) return null;
                Town best = null;
                double bestScore = 0.0;
                MBReadOnlyList<Town> towns = Town.AllTowns;
                for (int i = 0; i < towns.Count; i++)
                {
                    Town town = towns[i];
                    if (town == null || town.Settlement == null) continue;
                    if (town.Settlement == home) continue;
                    if (town.IsUnderSiege) continue;
                    if (town.MapFaction == null || party.MapFaction == null || party.MapFaction.IsAtWarWith(town.MapFaction)) continue;
                    ItemRoster market = town.Owner != null ? town.Owner.ItemRoster : null;
                    if (market == null) continue;
                    double available = 0.0;
                    for (int j = 0; j < market.Count; j++)
                    {
                        ItemRosterElement el = market.GetElementCopyAtIndex(j);
                        EquipmentElement eq = el.EquipmentElement;
                        ItemObject item = eq.Item;
                        if (item == null) continue;
                        float need;
                        if (!needs.TryGetValue(item.ItemCategory, out need) || need <= 0.01f) continue;
                        int amount = market.GetElementNumber(j);
                        float w = item.Weight;
                        if (amount <= 0 || w <= 0f) continue;
                        int price = town.GetItemPrice(eq, party, false);
                        if (price <= 0) continue;
                        int affordable = party.PartyTradeGold / price;
                        if (affordable <= 0) continue;
                        int usable = Math.Min(amount, affordable);
                        if (usable <= 0) continue;
                        double stackWeight = (double)usable * w;
                        available += Math.Min(stackWeight, (double)need);
                    }
                    if (available <= 0.01) continue;
                    float dist = 0f;
                    try { dist = town.Settlement.Position.Distance(home.Position); } catch { }
                    double score = available / (1.0 + dist / 100.0);
                    if (score > bestScore) { bestScore = score; best = town; }
                }
                return best;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 选原料采购地失败", ex);
                return null;
            }
        }

        /// <summary>回工坊城时把商队携带的原料放进仓库（受总容量限制；放不下的留在商队）。</summary>
        private static void UnloadMaterialsToWarehouse(MobileParty party, ItemRoster warehouse, HashSet<ItemCategory> inputCats, Settlement settlement)
        {
            try
            {
                if (party == null || warehouse == null || inputCats == null || inputCats.Count == 0 || settlement == null) return;
                int capacity = GetWarehouseCapacity(settlement);
                float weight = GetRosterWeight(warehouse);
                for (int i = party.ItemRoster.Count - 1; i >= 0; i--)
                {
                    EquipmentElement eq = party.ItemRoster.GetElementCopyAtIndex(i).EquipmentElement;
                    ItemObject item = eq.Item;
                    if (item == null || !inputCats.Contains(item.ItemCategory)) continue;
                    int amount = party.ItemRoster.GetElementNumber(i);
                    if (amount <= 0) continue;
                    float w = item.Weight;
                    int maxFit = w > 0f ? (int)Math.Floor(((float)capacity - weight) / w) : amount;
                    if (maxFit <= 0) continue;
                    int n = Math.Min(amount, maxFit);
                    if (n <= 0) continue;
                    party.ItemRoster.AddToCounts(eq, -n);
                    warehouse.AddToCounts(eq, n);
                    weight += n * w;
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 卸原料入仓失败", ex);
            }
        }

        /// <summary>在目的地城镇市场买本工坊原料（用商队贸易金；受载重、贸易金、配方缺口、仓库余量限制）。</summary>
        private static int BuyMaterialsAtDestination(Workshop workshop, MobileParty party, Town town, HashSet<ItemCategory> inputCats)
        {
            int boughtTotal = 0;
            try
            {
                if (workshop == null || party == null || town == null || town.Owner == null || inputCats == null || inputCats.Count == 0) return 0;
                Dictionary<ItemCategory, float> needs;
                float totalNeed;
                if (!ComputeMaterialNeeds(workshop, party, inputCats, out needs, out totalNeed)) return 0;
                ItemRoster market = town.Owner.ItemRoster;
                if (market == null) return 0;
                int budget = party.PartyTradeGold;
                if (budget <= 0) return 0;
                Settlement home = workshop.Settlement;
                if (home == null) return 0;
                ItemRoster homeWh = GetWarehouseRoster(home);
                if (homeWh == null) return 0;
                float homeFree = (float)GetWarehouseCapacity(home) - GetRosterWeight(homeWh);
                float homeRoom = homeFree - GetRawWeight(party.ItemRoster, inputCats);
                if (homeRoom <= 0.5f) return 0;
                float headroom = party.InventoryCapacity * LoadFraction - party.TotalWeightCarried;
                if (headroom > homeRoom) headroom = homeRoom;
                if (headroom <= 0.01f) return 0;
                int bought = 0;
                int spent = 0;
                int guard = 0;
                for (int i = market.Count - 1; i >= 0 && budget > 0 && headroom > 0.01f && guard < 3000; i--)
                {
                    guard++;
                    EquipmentElement eq = market.GetElementCopyAtIndex(i).EquipmentElement;
                    ItemObject item = eq.Item;
                    if (item == null || !inputCats.Contains(item.ItemCategory)) continue;
                    float need;
                    if (!needs.TryGetValue(item.ItemCategory, out need) || need <= 0.01f) continue;
                    int amount = market.GetElementNumber(i);
                    if (amount <= 0) continue;
                    int price = town.GetItemPrice(eq, party, false);
                    if (price <= 0) continue;
                    float w = item.Weight;
                    if (w <= 0f) continue;
                    int byGold = budget / price;
                    int byWeight = (int)Math.Floor(headroom / w);
                    int byNeed = (int)Math.Floor((need + 0.001f) / w);
                    int n = Math.Min(amount, Math.Min(byGold, Math.Min(byWeight, byNeed)));
                    if (n <= 0) continue;
                    market.AddToCounts(eq, -n);
                    party.ItemRoster.AddToCounts(eq, n);
                    int cost = n * price;
                    party.PartyTradeGold -= cost;
                    town.ChangeGold(cost);
                    budget -= cost;
                    headroom -= n * w;
                    needs[item.ItemCategory] = need - n * w;
                    bought += n;
                    spent += cost;
                }
                if (bought > 0)
                {
                    boughtTotal = bought;
                    WorkshopModSubModule.LogInfo(string.Format(
                        "[工坊商队] 在 {0} 采购原料 {1} 件（花 {2}，余贸易金 {3}）",
                        town.Name, bought, spent, party.PartyTradeGold));
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 在目的地采购原料失败", ex);
            }
            return boughtTotal;
        }

        // ================= 每日/每小时/到城 =================
        private static void RefreshCaravanNames()
        {
            try
            {
                foreach (KeyValuePair<string, CaravanState> kv in _records)
                {
                    CaravanState st = kv.Value;
                    if (st == null || string.IsNullOrEmpty(st.PartyId)) continue;
                    Workshop w = FindWorkshopByKey(kv.Key);
                    if (w == null) continue;
                    MobileParty p = GetCaravanParty(w);
                    if (p == null) continue;
                    EnforceNoLeaderAndRemoveHeroes(p);
                    try { p.Party.SetCustomName(new TextObject(GetCaravanName(w))); } catch { }
                }
            }
            catch { }
        }

        private void OnDailyTick()
        {
            try
            {
                EnsureCampaignBound();
                PruneAndCleanup();
                RefreshCaravanNames();
                List<string> keys = new List<string>(_records.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    string key = keys[i];

                    CaravanState state = GetRecordByKey(key);
                    Workshop w = FindWorkshopByKey(key);
                    if (state == null || w == null) continue;
                    MobileParty party = string.IsNullOrEmpty(state.PartyId) ? null : FindPartyById(state.PartyId);
                    if (party == null || !party.IsActive)
                    {
                        // 自动重建（被摧毁/丢失实体后次日；不扣玩家金币；恢复同等级/同配置）
                        string err;
                        MobileParty rebuilt = CreateCaravanPartyForWorkshop(w, state, out err);
                        if (rebuilt != null)
                        {
                            state.PartyId = rebuilt.StringId;
                            string wname = w.Name != null ? w.Name.ToString() : w.Tag;
                            Broadcast(string.Format("[工坊商队] {0} 的工坊商队已自动重新组建（Lv.{1}，{2} 人）",
                                wname, state.Level, GetTargetCount(state.Level)), Colors.Green);
                            party = rebuilt;
                        }
                        else
                        {
                            WorkshopModSubModule.LogInfo("[工坊商队] 自动重建失败（次日再试）：" + (err ?? "?"));
                            continue;
                        }
                    }
                    if (party.MapEvent == null && party.SiegeEvent == null)
                    {
                        ApplyTargetRoster(w, party, state, true);
                    }
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 每日 tick 失败", ex);
            }
        }

        private void OnHourlyTickParty(MobileParty mobileParty)
        {
            try
            {
                if (mobileParty == null) return;
                string key = GetKeyByParty(mobileParty);
                if (key == null) return;
                Workshop w = FindWorkshopByKey(key);
                if (w == null || !WorkshopModLevelBehavior.IsPlayerWorkshop(w)) return;
                if (mobileParty.CurrentSettlement == null || mobileParty.MapEvent != null) return;
                if (mobileParty.CurrentSettlement == w.Settlement) ProcessAtHome(w, mobileParty);
                else if (mobileParty.CurrentSettlement.IsTown) ProcessAtDestination(w, mobileParty);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 每小时 tick 失败", ex);
            }
        }

        private void OnSettlementEntered(MobileParty mobileParty, Settlement settlement, Hero hero)
        {
            try
            {
                if (mobileParty == null || settlement == null) return;
                string key = GetKeyByParty(mobileParty);
                if (key == null) return;
                Workshop w = FindWorkshopByKey(key);
                if (w == null || !WorkshopModLevelBehavior.IsPlayerWorkshop(w)) return;
                if (settlement == w.Settlement) ProcessAtHome(w, mobileParty);
                else if (settlement.IsTown) ProcessAtDestination(w, mobileParty);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 到城处理失败", ex);
            }
        }

        private void OnMobilePartyDestroyed(MobileParty mobileParty, PartyBase destroyerParty)
        {
            try
            {
                if (mobileParty == null) return;
                string key = GetKeyByParty(mobileParty);
                if (key == null) return;
                CaravanState state = GetRecordByKey(key);
                if (state == null) return;
                state.PartyId = "";   // 保留等级/权重，次日自动重建
                Workshop w = FindWorkshopByKey(key);
                string wname = w != null && w.Name != null ? w.Name.ToString() : key;
                Broadcast(string.Format("[工坊商队] {0} 的工坊商队被摧毁，将于次日自动重新组建（Lv.{1}）", wname, state.Level), Colors.Yellow);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 处理商队摧毁失败", ex);
            }
        }

        private void OnWorkshopOwnerChanged(Workshop workshop, Hero newOwner)
        {
            try
            {
                if (workshop == null) return;
                EnsureCampaignBound();
                string key = MakeKey(workshop);
                if (key == null) return;
                CaravanState state;
                if (!_records.TryGetValue(key, out state)) return;
                if (WorkshopModLevelBehavior.IsPlayerWorkshop(workshop)) return;
                CleanupWorkshopRecord(key, state, workshop);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 工坊易主事件处理失败", ex);
            }
        }

        private void CleanupWorkshopRecord(string key, CaravanState state, Workshop w)
        {
            try
            {
                _records.Remove(key);
                _materialRatios.Remove(key);
                try
                {
                    MobileParty p = state != null && !string.IsNullOrEmpty(state.PartyId) ? FindPartyById(state.PartyId) : null;
                    if (p != null && p.IsActive) DestroyPartyAction.Apply(null, p);
                }
                catch (Exception exDel)
                {
                    WorkshopModSubModule.LogError("[工坊商队] 清除失去工坊的商队实体失败", exDel);
                }
                string wname = w != null && w.Name != null ? w.Name.ToString() : key;
                Broadcast(string.Format("[工坊商队] {0} 已失去，工坊商队已清除", wname), Colors.Yellow);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 清理工坊商队记录失败", ex);
            }
        }

        private void PruneAndCleanup()
        {
            try
            {
                List<string> keys = new List<string>(_records.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    string key = keys[i];
                    CaravanState state;
                    if (!_records.TryGetValue(key, out state)) continue;
                    Workshop w = FindWorkshopByKey(key);
                    if (w != null && WorkshopModLevelBehavior.IsPlayerWorkshop(w)) continue;
                    CleanupWorkshopRecord(key, state, w);
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 清理失效记录失败", ex);
            }
        }

        // ================= 行为：到城 =================
        private static void ProcessAtHome(Workshop workshop, MobileParty party)
        {
            try
            {
                Settlement settlement = workshop.Settlement;
                if (settlement == null) return;
                HashSet<ItemCategory> cats = GetOutputCategories(workshop);
                HashSet<ItemCategory> inputCats = GetInputCategories(workshop);
                ItemRoster warehouse = GetWarehouseRoster(settlement);
                if (warehouse == null) return;
                if (inputCats.Count > 0) UnloadMaterialsToWarehouse(party, warehouse, inputCats, settlement);
                if (cats.Count > 0) UnloadCargoToWarehouse(party, warehouse, cats);
                int loaded = cats.Count > 0 ? LoadCargoFromWarehouse(workshop, party, warehouse, cats) : 0;
                Town target = null;
                bool forMaterials = false;
                if (inputCats.Count > 0)
                {
                    target = ChooseMaterialDestination(workshop, party, inputCats);
                    if (target != null) forMaterials = true;
                }
                if (target == null && loaded > 0) target = ChooseDestination(workshop, party, cats);
                if (target == null)
                {
                    if (party.DefaultBehavior != AiBehavior.Hold) party.SetMoveModeHold();
                    return;
                }
                MoveTo(party, target.Settlement);
                if (WorkshopModDebug.MasterEnabled)
                {
                    WorkshopModDebug.Log("工坊商队", string.Format(
                        "装货 {0} 件，前往 {1}{2}", loaded, target.Name, forMaterials ? "（采购原料）" : ""));
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 工坊城装货失败", ex);
            }
        }

        private static void ProcessAtDestination(Workshop workshop, MobileParty party)
        {
            try
            {
                if (party.CurrentSettlement == null || !party.CurrentSettlement.IsTown) return;
                Town town = party.CurrentSettlement.Town;
                if (town == null) return;
                HashSet<ItemCategory> cats = GetOutputCategories(workshop);
                HashSet<ItemCategory> inputCats = GetInputCategories(workshop);
                if (cats.Count == 0 && inputCats.Count == 0) return;
                int level = WorkshopModLevelStore.GetLevel(workshop);
                float mult = 1f;
                if (level > WorkshopModLevelTable.MinLevel) mult = WorkshopModLevelTable.GetIncomeMultiplier(level);
                if (mult < 1f) mult = 1f;
                int sold = 0;
                int gold = 0;
                int guard = 0;
                if (cats.Count > 0)
                {
                    for (int i = party.ItemRoster.Count - 1; i >= 0 && guard < 5000; i--)
                    {
                        EquipmentElement eq = party.ItemRoster.GetElementCopyAtIndex(i).EquipmentElement;
                        ItemObject item = eq.Item;
                        if (item == null || !cats.Contains(item.ItemCategory)) continue;
                        int amount = party.ItemRoster.GetElementNumber(i);
                        while (amount > 0 && guard < 5000)
                        {
                            guard++;
                            int basePrice = town.GetItemPrice(eq, party, true);
                            if (basePrice <= 0) break;
                            int price = (int)Math.Floor(basePrice * mult);
                            if (price > PerItemPriceCap) price = PerItemPriceCap;
                            if (price <= 0) break;
                            if (town.Gold < price) break;
                            party.ItemRoster.AddToCounts(eq, -1);
                            town.Owner.ItemRoster.AddToCounts(eq, 1);
                            town.ChangeGold(-price);
                            party.PartyTradeGold += price;
                            amount--;
                            sold++;
                            gold += price;
                        }
                    }
                }
                if (sold > 0)
                {
                    WorkshopModSubModule.LogInfo(string.Format(
                        "[工坊商队] 在 {0} 售出 {1} 件（回笼 {2}，商队贸易金 {3}）",
                        town.Name, sold, gold, party.PartyTradeGold));
                }
                if (inputCats.Count > 0) BuyMaterialsAtDestination(workshop, party, town, inputCats);
                if (workshop.Settlement != null) MoveTo(party, workshop.Settlement);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 到城卖货失败", ex);
            }
        }

        private static int LoadCargoFromWarehouse(Workshop workshop, MobileParty party, ItemRoster warehouse, HashSet<ItemCategory> cats)
        {
            int loaded = 0;
            try
            {
                float capacity = party.InventoryCapacity;
                float limit = capacity * LoadFraction;
                float weight = party.TotalWeightCarried;
                if (limit <= weight) return 0;
                for (int i = warehouse.Count - 1; i >= 0; i--)
                {
                    EquipmentElement eq = warehouse.GetElementCopyAtIndex(i).EquipmentElement;
                    ItemObject item = eq.Item;
                    if (item == null || !cats.Contains(item.ItemCategory)) continue;
                    int amount = warehouse.GetElementNumber(i);
                    if (amount <= 0) continue;
                    float w = item.Weight;
                    int maxByWeight = w > 0f ? (int)Math.Floor((limit - weight) / w) : amount;
                    if (maxByWeight <= 0) continue;
                    int n = Math.Min(amount, maxByWeight);
                    if (n <= 0) continue;
                    warehouse.AddToCounts(eq, -n);
                    party.ItemRoster.AddToCounts(eq, n);
                    weight += n * w;
                    loaded += n;
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 装货失败", ex);
            }
            return loaded;
        }

        private static void UnloadCargoToWarehouse(MobileParty party, ItemRoster warehouse, HashSet<ItemCategory> cats)
        {
            try
            {
                for (int i = party.ItemRoster.Count - 1; i >= 0; i--)
                {
                    EquipmentElement eq = party.ItemRoster.GetElementCopyAtIndex(i).EquipmentElement;
                    ItemObject item = eq.Item;
                    if (item == null || !cats.Contains(item.ItemCategory)) continue;
                    int amount = party.ItemRoster.GetElementNumber(i);
                    if (amount <= 0) continue;
                    party.ItemRoster.AddToCounts(eq, -amount);
                    warehouse.AddToCounts(eq, amount);
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 卸货失败", ex);
            }
        }

        private static Town ChooseDestination(Workshop workshop, MobileParty party, HashSet<ItemCategory> cats)
        {
            try
            {
                Settlement home = workshop.Settlement;
                if (home == null) return null;
                int level = WorkshopModLevelStore.GetLevel(workshop);
                float mult = level > WorkshopModLevelTable.MinLevel ? WorkshopModLevelTable.GetIncomeMultiplier(level) : 1f;
                if (mult < 1f) mult = 1f;
                Town best = null;
                double bestScore = 0.0;
                MBReadOnlyList<Town> towns = Town.AllTowns;
                for (int i = 0; i < towns.Count; i++)
                {
                    Town town = towns[i];
                    if (town == null || town.Settlement == null) continue;
                    if (town.Settlement == home) continue;
                    if (town.IsUnderSiege) continue;
                    if (town.MapFaction == null || party.MapFaction == null || party.MapFaction.IsAtWarWith(town.MapFaction)) continue;
                    double value = 0.0;
                    int count = 0;
                    for (int j = 0; j < party.ItemRoster.Count; j++)
                    {
                        EquipmentElement eq = party.ItemRoster.GetElementCopyAtIndex(j).EquipmentElement;
                        ItemObject item = eq.Item;
                        if (item == null || !cats.Contains(item.ItemCategory)) continue;
                        int amount = party.ItemRoster.GetElementNumber(j);
                        if (amount <= 0) continue;
                        int basePrice = town.GetItemPrice(eq, party, true);
                        if (basePrice <= 0) continue;
                        int unit = (int)Math.Floor(basePrice * mult);
                        if (unit > PerItemPriceCap) unit = PerItemPriceCap;
                        value += (double)unit * amount;
                        count += amount;
                    }
                    if (count <= 0 || value <= 0.0) continue;
                    if (town.Gold > 0) value = Math.Min(value, town.Gold);
                    float dist = 0f;
                    try { dist = town.Settlement.Position.Distance(home.Position); } catch { }
                    double score = value / (1.0 + dist / 100.0);
                    if (score > bestScore) { bestScore = score; best = town; }
                }
                return best;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 选目的地失败", ex);
                return null;
            }
        }

        private static void MoveTo(MobileParty party, Settlement target)
        {
            try
            {
                if (party == null || target == null) return;
                SetPartyAiAction.GetActionForVisitingSettlement(party, target, MobileParty.NavigationType.Default, false, false);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 移动指令失败", ex);
            }
        }

    }
}
