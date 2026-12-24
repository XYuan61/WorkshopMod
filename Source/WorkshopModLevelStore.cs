using System;
using System.Collections.Generic;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.Settlements.Workshops;

namespace WorkshopMod
{
    /// <summary>
    /// 工坊等级的**数据层**：等级 ↔ 存档字符串键 的映射。
    ///
    /// 【为什么用 `Dictionary&lt;string, int&gt;` 而不是 `Dictionary&lt;Workshop, int&gt;`】
    ///   原生 `SaveableBasicTypeDefiner.cs:166` **已经注册了 `Dictionary&lt;string, int&gt;` 容器**
    ///   （实核：`ConstructContainerDefinition(typeof(Dictionary&lt;string, int&gt;));`）
    ///   ⇒ 直接 `IDataStore.SyncData` 就能存，**不需要自己写 `SaveableTypeDefiner`**，
    ///   也不需要给 5 个 csproj 补 `TaleWorlds.SaveSystem` 引用。
    ///
    /// 【键的设计（对应核心记忆「存档三件事」）】
    ///   键 = `定居点 StringId | 工坊 Tag`，例如 `town_V1|workshop_0`。
    ///   · `Settlement.StringId` 是游戏对象稳定 id；
    ///   · `Workshop.Tag` 由原生 `Town.InitializeWorkshops`（`Town.cs:502`）写成 `"workshop_" + i`。
    ///   ⇒ 读档时**按当前世界里真实存在的工坊重建键**再去查表：
    ///     查不到 ⇒ 按 1 级处理（工坊新买的 / 老档没数据）；表里有但世界没了 ⇒ `Prune()` 清掉。
    ///     **绝不信任存档里的键能对应到活对象** —— 工坊会被名人买走、易主、城镇易手。
    ///   ⚠️ 注意这条键的**语义**：它标识的是"**店面**"（某个城镇的某个工坊槽），**不是"店主"**
    ///     ⇒ 工坊易主（卖掉 / 被名人买走）时**等级会跟着店面留下**，`Prune()` **不会**清它
    ///     （`Prune` 只清"世界里已不存在"的键）。这是刻意选择（花过钱的升级跟着店面走，
    ///      卖掉再买回不用重新花钱），要改成"换店主就清零"只需在这里加一个 `Owner` 判据 —— 但**要改就只改这一处**。
    ///
    /// 【静态状态的四条纪律】
    ///   1. 读档**必须先 `Clear()` 再填**（否则上一个档的等级会残留在新档里 —— MeritMod 栽过这个坑）；
    ///   2. ⚠️ **同进程内"开新战役"也要清**：`SyncData` 只在存档/读档时被调用，
    ///      **开新战役根本不会被调** ⇒ 静态表会带着上个战役的数据活下来；
    ///      而键里的 `StringId` 与 `workshop_i` 是**跨战役固定**的 ⇒ **键必然撞上，新战役白捡等级**。
    ///      ⇒ 用 `EnsureCampaignBound()` 兜：每次读写前比对 `Campaign.Current` 的引用，
    ///        **战役对象一换就清空**（与事件顺序无关，不依赖 `OnNewGameCreatedEvent` 的触发时机）。
    ///   3. 任何取不到对象的路径一律**返回默认值 1**，绝不抛异常打断读档；
    ///   4. 失败路径**留日志**（绝不静默 catch）。
    /// </summary>
    internal static class WorkshopModLevelStore
    {
        /// <summary>存档键（改动它 = 老档读不到等级，所以要改必须配合迁移）</summary>
        public const string SaveDataKey = "WorkshopMod_WorkshopLevels";

        /// <summary>等级表：键 = 定居点 id | 工坊 tag，值 = 等级。**只通过下面的方法读写。**</summary>
        private static Dictionary<string, int> _levels = new Dictionary<string, int>();

        /// <summary>
        /// 【跨战役保险】当前绑定的是哪个战役对象。
        /// 静态表会在**同一个游戏进程内跨战役存活**，而键是跨战役固定的 ⇒ 必须靠它识别"换了战役"。
        /// </summary>
        private static Campaign _boundCampaign;

        /// <summary>
        /// 战役对象一换就清空缓存。**默认清空**；`clearIfChanged=false` 时只重新绑定（数据刚填好的场景用）。
        /// 绝不抛异常。
        /// </summary>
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
                    _levels = new Dictionary<string, int>();
                    WorkshopModSubModule.LogInfo(
                        "[等级] 检测到战役对象已更换（新战役 / 换档），已清空工坊等级缓存");
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("绑定当前战役失败（本次不清空）", ex);
                return false;
            }
        }

        /// <summary>
        /// 生成工坊的存档键；取不到必需字段时返回 null（**调用方必须判空**）。
        /// </summary>
        public static string MakeKey(Workshop workshop)
        {
            try
            {
                if (workshop == null) return null;
                Settlement settlement = workshop.Settlement;
                if (settlement == null) return null;
                string sid = settlement.StringId;
                string tag = workshop.Tag;
                if (string.IsNullOrEmpty(sid) || string.IsNullOrEmpty(tag)) return null;
                return sid + "|" + tag;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("生成工坊等级键失败", ex);
                return null;
            }
        }

        /// <summary>
        /// 取工坊等级。**任何异常路径都返回 1（= 原生行为）**，绝不抛。
        /// </summary>
        public static int GetLevel(Workshop workshop)
        {
            try
            {
                EnsureCampaignBound();
                string key = MakeKey(workshop);
                if (key == null) return WorkshopModLevelTable.MinLevel;
                int level;
                if (_levels.TryGetValue(key, out level))
                    return WorkshopModLevelTable.ClampLevel(level);
                return WorkshopModLevelTable.MinLevel;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("读取工坊等级失败（按 Lv.1 处理）", ex);
                return WorkshopModLevelTable.MinLevel;
            }
        }

        /// <summary>写入工坊等级（会自动夹进合法区间）。失败留日志，不抛。</summary>
        public static bool SetLevel(Workshop workshop, int level)
        {
            try
            {
                EnsureCampaignBound();
                string key = MakeKey(workshop);
                if (key == null)
                {
                    WorkshopModSubModule.LogInfo("[等级] 写入失败：工坊缺少 Settlement.StringId / Tag，跳过");
                    return false;
                }
                _levels[key] = WorkshopModLevelTable.ClampLevel(level);
                return true;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("写入工坊等级失败", ex);
                return false;
            }
        }

        /// <summary>清空全部等级（**读档前必须先调**，防上一个档残留）。</summary>
        public static void Clear()
        {
            _levels = new Dictionary<string, int>();
        }

        /// <summary>导出快照（存档用）。返回副本，外部改它不影响内部。</summary>
        public static Dictionary<string, int> Snapshot()
        {
            try
            {
                // 存档前也验一次战役身份：万一"没读档就存档"（新战役首次存档），
                // 这里能把上个战役的残留挡在档外。
                EnsureCampaignBound();
                return new Dictionary<string, int>(_levels);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("导出等级快照失败", ex);
                return new Dictionary<string, int>();
            }
        }

        /// <summary>
        /// 从存档数据还原（**调用方应已先 `Clear()`**）。
        /// 逐条校验：键非空、值在合法区间；坏条**跳过并记日志**（不整档失败）。
        /// </summary>
        public static void Restore(Dictionary<string, int> data)
        {
            int ok = 0, bad = 0;
            try
            {
                if (data == null) return;
                foreach (KeyValuePair<string, int> kv in data)
                {
                    if (string.IsNullOrEmpty(kv.Key))
                    {
                        bad++;
                        continue;
                    }
                    if (kv.Value < WorkshopModLevelTable.MinLevel || kv.Value > WorkshopModLevelTable.MaxLevel)
                    {
                        // 越界值：夹一下再用（可能是手改存档 / 旧版本数值表）
                        bad++;
                        _levels[kv.Key] = WorkshopModLevelTable.ClampLevel(kv.Value);
                        continue;
                    }
                    _levels[kv.Key] = kv.Value;
                    ok++;
                }
                WorkshopModSubModule.LogInfo(string.Format(
                    "[等级] 读档还原完成：有效 {0} 条，异常 {1} 条", ok, bad));
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("还原工坊等级失败（已还原的部分保留）", ex);
            }
            finally
            {
                // ⚠️ **只绑定、不清空**：数据是刚填好的，此时若按"战役变了"去清就白读了。
                //   （读档时 Campaign.Current 已经是新战役对象 ⇒ 这一句把身份对齐，
                //     之后的 GetLevel 才不会误判成"换了战役"而把刚读到的数据清掉。）
                EnsureCampaignBound(false);
            }
        }

        /// <summary>
        /// 清理「表里有、但世界里已不存在」的键（城镇没了 / 工坊槽没了时的残留）。
        /// 在读档后调用一次即可。**这就是核心记忆要求的「救不回必须给清理路径」。**
        /// ⚠️ 注意它**不清理"易主"**（键标识的是店面而不是维护者）—— 见类注释里的键语义说明。
        /// </summary>
        public static void Prune()
        {
            try
            {
                EnsureCampaignBound();
                HashSet<string> alive = new HashSet<string>();
                foreach (Town town in Town.AllTowns)
                {
                    if (town == null || town.Workshops == null) continue;
                    foreach (Workshop w in town.Workshops)
                    {
                        string key = MakeKey(w);
                        if (key != null) alive.Add(key);
                    }
                }
                // ⚠️ 城堡市场类 mod 的工坊挂在 AllCastles（城堡的 Town）上；漏扫会把等级读档 Prune 掉
                foreach (Town castle in Town.AllCastles)
                {
                    if (castle == null || castle.Workshops == null) continue;
                    foreach (Workshop w in castle.Workshops)
                    {
                        string key = MakeKey(w);
                        if (key != null) alive.Add(key);
                    }
                }

                List<string> dead = new List<string>();
                foreach (string key in _levels.Keys)
                {
                    if (!alive.Contains(key)) dead.Add(key);
                }
                foreach (string key in dead)
                {
                    _levels.Remove(key);
                }

                if (dead.Count > 0)
                {
                    WorkshopModSubModule.LogInfo(string.Format(
                        "[等级] 清理了 {0} 条已失效的工坊等级记录（工坊已不存在）", dead.Count));
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("清理失效工坊等级记录失败", ex);
            }
        }

        /// <summary>当前记录条数（日志 / 调试用）。</summary>
        public static int Count
        {
            get { return _levels.Count; }
        }
    }
}
