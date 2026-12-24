using System;
using System.Collections.Generic;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Settlements.Workshops;
using TaleWorlds.Core;

namespace WorkshopMod
{
    /// <summary>
    /// 【出口补件】的**零头数据层** —— 「工坊 × 产出类别 → 不足一件的进度」。
    ///
    /// ==================== 为什么必须有它（不是可选） ====================
    ///   产量要 ×A（Lv.5 = ×1.75），而**件数是整数** ⇒ 每周期只能补 `floor(件数 × (A−1))`：
    ///     · 输出 **1 件**的配方（XML `output_count` 缺省值；`artisans` 多数武器线、`smithy` 的 melee_weapons_2/3 …）
    ///       ⇒ `floor(1 × 0.75) = 0` ⇒ **一件都补不上，产量完全不涨**；
    ///     · 输出 2 件的陶器店 ⇒ `floor(1.5) = 1` ⇒ 实际只到 ×1.5（标称 ×1.75）。
    ///   ⇒ 零头**必须跨周期记**。代价极小：条目数 = 玩家工坊数 × 产出类别数（陶器店 = 1 条）。
    ///
    /// ==================== 为什么不借原生那个"不足一件的进度" ====================
    ///   原生 `WorkshopsCampaignBehavior.WorkshopData`（内部类，`:42-103`）的 5 个 `[SaveableField]`：
    ///   `Workshop` / `IsGettingInputsFromWarehouse` / `ProductionProgressForWarehouse` /
    ///   `ProductionProgressForTown` / `StockProductionInWarehouseRatio` —— **每一个都有确定语义**。
    ///   其中两个进度字段**正是"仓库 / 市场分流比例"的累加器** ⇒ 塞我们的零头会让玩家设的
    ///   「存储产品到仓库 50%」变成别的数（**分流失真**，且完全静默）⇒ **没有空位可借**，只能自建。
    ///
    /// ==================== 存档容器为什么直接用它 ====================
    ///   原生 `SaveableBasicTypeDefiner.cs:171` 已注册 `ConstructContainerDefinition(typeof(Dictionary&lt;string, float&gt;))`
    ///   ⇒ 直接 `IDataStore.SyncData` 就能存，**不需要自己写 `SaveableTypeDefiner`**、也不需要给 5 个 csproj 加引用。
    ///   ⚠️ 换成未注册的容器类型会在存 / 读档时才报错 ⇒ 那时已经晚了（所以这条单独记一笔）。
    ///
    /// ==================== 键 ====================
    ///   `定居点 StringId | 工坊 Tag | 类别 StringId`；前两段直接复用
    ///   `WorkshopModLevelStore.MakeKey(workshop)` ⇒ **"同一个工坊"在等级表与零头表里是同一个标识**，
    ///   绝不能在这里另写一套（同一概念 = 唯一出口）。
    ///   ⚠️ 因此零头与等级表同语义：**跟着店面走**（卖掉工坊再买回，零头还在）。
    ///
    /// ==================== 纪律 ====================
    ///   · 读档**先 `Clear()` 再填**；跨战役由 `EnsureCampaignBound()` 兜（键跨战役固定 ⇒ 必然撞车）；
    ///   · 任何取不到对象的路径一律返回 **0**（= 这一周期不补），绝不抛；
    ///   · 值的合法区间 = `[0, MaxCredit]`，越界一律夹住（防异常存档值一次补出天量件）；
    ///   · 失败路径留日志，绝不静默 catch。
    /// </summary>
    internal static class WorkshopModOutputCreditStore
    {
        /// <summary>存档键（**新键** ⇒ 老键 `WorkshopMod_WorkshopLevels` 完全不动，老档不受影响）</summary>
        public const string SaveDataKey = "WorkshopMod_WorkshopOutputCredits";

        /// <summary>零头上限：不足一件的进度最多攒这么多（防御异常值 ⇒ 不允许一次补出天量件）。</summary>
        public const float MaxCredit = 10f;

        /// <summary>零头表：键 = 定居点 id | 工坊 tag | 类别 id，值 = [0, MaxCredit] 的进度。**只通过下面的方法读写。**</summary>
        private static Dictionary<string, float> _credits = new Dictionary<string, float>();

        /// <summary>
        /// 【跨战役保险】当前绑定的是哪个战役对象。
        /// 静态表会在**同一个游戏进程内跨战役存活**，而键是跨战役固定的 ⇒ 必须靠它识别"换了战役"。
        /// （与 `WorkshopModLevelStore` 同一套理由与写法。）
        /// </summary>
        private static Campaign _boundCampaign;

        /// <summary>
        /// 战役对象一换就清空缓存。**默认清空**；`clearIfChanged=false` 时只重新绑定。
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
                    _credits = new Dictionary<string, float>();
                    WorkshopModSubModule.LogInfo("[出口补件] 检测到战役对象已更换（新战役 / 换档），已清空零头缓存");
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("出口补件：绑定当前战役失败（本次不清空零头）", ex);
                return false;
            }
        }

        /// <summary>生成零头键；取不到必需字段时返回 null（**调用方必须判空**）。</summary>
        public static string MakeKey(Workshop workshop, ItemCategory category)
        {
            try
            {
                if (workshop == null || category == null) return null;

                // ⚠️ 工坊那一段必须与等级表**同一个函数**（同一概念 = 唯一出口）
                string baseKey = WorkshopModLevelStore.MakeKey(workshop);
                if (baseKey == null) return null;

                string categoryId = category.StringId;
                if (string.IsNullOrEmpty(categoryId)) return null;

                return baseKey + "|" + categoryId;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("出口补件：生成零头键失败", ex);
                return null;
            }
        }

        /// <summary>读零头。**任何异常路径都返回 0**（= 这一周期不补），绝不抛。</summary>
        public static float GetCredit(Workshop workshop, ItemCategory category)
        {
            try
            {
                EnsureCampaignBound();
                string key = MakeKey(workshop, category);
                if (key == null) return 0f;

                float value;
                if (!_credits.TryGetValue(key, out value)) return 0f;
                if (value < 0f) return 0f;
                if (value > MaxCredit) return MaxCredit;
                return value;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("出口补件：读取零头失败（按 0 处理）", ex);
                return 0f;
            }
        }

        /// <summary>写零头（自动夹进 [0, MaxCredit]）。取不到键 / 异常 ⇒ 留日志，不抛。</summary>
        public static void SetCredit(Workshop workshop, ItemCategory category, float value)
        {
            try
            {
                EnsureCampaignBound();
                string key = MakeKey(workshop, category);
                if (key == null) return;

                if (value < 0f) value = 0f;
                if (value > MaxCredit) value = MaxCredit;
                _credits[key] = value;
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("出口补件：写入零头失败", ex);
            }
        }

        /// <summary>清空全部零头（**读档前必须先调**，防上一个档残留）。</summary>
        public static void Clear()
        {
            _credits = new Dictionary<string, float>();
        }

        /// <summary>导出快照（存档用）。返回副本，外部改它不影响内部。</summary>
        public static Dictionary<string, float> Snapshot()
        {
            return new Dictionary<string, float>(_credits);
        }

        /// <summary>从存档还原（**先清零再写**；非法值丢弃 / 夹紧，绝不因坏数据抛异常）。</summary>
        public static void Restore(Dictionary<string, float> data)
        {
            try
            {
                Clear();
                if (data == null) return;

                foreach (KeyValuePair<string, float> kv in data)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;

                    float value = kv.Value;
                    if (value < 0f) continue;                    // 非法（负数）直接丢弃
                    if (float.IsNaN(value) || float.IsInfinity(value)) continue;
                    if (value > MaxCredit) value = MaxCredit;    // 越界夹紧

                    _credits[kv.Key] = value;
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("出口补件：还原零头失败（按空表继续）", ex);
            }
        }

        /// <summary>当前条目数（日志 / 调试用）。</summary>
        public static int Count
        {
            get { return _credits.Count; }
        }
    }
}
