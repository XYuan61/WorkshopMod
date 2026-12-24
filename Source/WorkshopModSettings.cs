using System;
using MCM.Abstractions.Attributes;
using MCM.Abstractions.Attributes.v2;
using MCM.Abstractions.Base.Global;
using WorkshopMod.Core;

namespace WorkshopMod
{
    /// <summary>
    /// WorkshopMod 全局设置（MCM）：`Id = WorkshopMod_GlobalSettings`，显示名「W-WorkshopMod 工坊扩展」。
    ///
    /// 【当前分组与设置项（骨架期，共 2 项）】
    ///   · 「开发者选项」2 项：
    ///       调试日志总开关（默认关）／**启用工坊扩展功能（总开关，默认开；关掉则本 mod 只加载不介入）**
    ///
    /// 【文案规范】MCM 提示用简洁一行中文；界面只留必要开关，细节藏进 JSON。
    /// 【注意】JSON 里已有的值会**覆盖**代码里的新默认值 —— 换默认值时要么改键名、要么让玩家删配置重建。
    ///   JSON 实际路径：`文档\Mount and Blade II Bannerlord\Configs\ModSettings\Global\WorkshopMod\WorkshopMod_GlobalSettings.json`
    ///   （⚠️ 注意中间有 `Global\` 这一层）
    /// </summary>
    public sealed class WorkshopModSettings : AttributeGlobalSettings<WorkshopModSettings>
    {
        public override string Id { get { return "WorkshopMod_GlobalSettings"; } }
        public override string DisplayName { get { return "W-WorkshopMod 工坊扩展"; } }
        public override string FolderName { get { return "WorkshopMod"; } }
        public override string FormatType { get { return "json"; } }

        // ===== 开发者选项 =====
        // 本组只控制「日志 / 诊断输出」与总开关，不影响游戏数值。
        // 错误日志（LogError）与生命周期摘要（LogInfo）永远输出，不受本开关影响，保证出问题时有据可查。

        private bool _debugLogMaster = false;

        [SettingPropertyBool(
            "调试日志总开关",
            RequireRestart = false,
            HintText = "开启后输出各功能模块的详细调试日志；关闭时只保留错误日志与生命周期摘要。默认关闭")]
        [SettingPropertyGroup("开发者选项")]
        public bool DebugLogMaster
        {
            get { return _debugLogMaster; }
            set
            {
                if (_debugLogMaster == value) return;
                _debugLogMaster = value;
                // 让日志门面下次判定重新取值，改开关即时生效
                WorkshopModDebug.InvalidateCache();
                OnPropertyChanged(nameof(DebugLogMaster));
            }
        }

        // ===== 功能总开关（默认开）=====

        private bool _enableFeatures = true;   // 默认「开」= 正常功能状态

        /// <summary>
        /// 工坊扩展功能的**总开关**（默认开）。
        ///
        /// 【本开关的用途（沿袭 MeritMod / MountMod 的做法）】排障时的「纯净对照组」：
        ///   · **开**（默认）⇒ 全部工坊 / 商队扩展功能生效。
        ///   · **关** ⇒ 本 mod 只加载、写日志：不挂任何 Harmony 补丁、不注册任何 CampaignBehavior /
        ///       GameModel、不注册任何 MissionBehavior。
        ///   ⇒ 用于二分定位：装本 mod 保持默认关若异常仍在 ⇒ 问题在框架层；若正常 ⇒ 问题在功能层。
        ///
        /// 【生效时机】改动后**下一次进入存档 / 新战役生效**（`SyncStaticCache` 在 OnGameStart 会重读）。
        /// </summary>
        [SettingPropertyBool(
            "启用工坊扩展功能",
            RequireRestart = false,
            HintText = "总开关。关闭时本 mod 只加载不介入游戏（排障用）；开启时所有工坊扩展功能生效。默认开启")]
        [SettingPropertyGroup("开发者选项")]
        public bool EnableFeatures
        {
            get { return _enableFeatures; }
            set
            {
                if (_enableFeatures == value) return;
                _enableFeatures = value;
                EnableFeaturesCached = value;
                WorkshopModSubModule.LogInfo(value
                    ? "[总开关] 工坊扩展功能 = 开"
                    : "[总开关] 工坊扩展功能 = 关（本 mod 仅加载，不介入游戏）");
                OnPropertyChanged(nameof(EnableFeatures));
            }
        }

        // ===== 功能开关（**默认全开**：2026-09-29 维护者指示改的）=====

        private bool _mixedInputSourcing = true;

        /// <summary>
        /// 【混合取料】仓库原料不足时，**不足的部分自动从城镇市场购买**。
        /// 原版判据是「仓库 / 市场二选一，且必须一个来源一次凑齐」⇒ 仓库有一点、市场没有时工坊直接停产；
        /// 开启后改为"仓库优先，不足从市场补"（成本按要从市场买的那部分计）。
        /// 【默认开】（2026-09-29 维护者指示）。改动即时生效（补丁里读静态缓存）。
        /// </summary>
        [SettingPropertyBool(
            "混合取料",
            RequireRestart = false,
            HintText = "仓库原料不足时，不足的部分自动从城镇市场购买（原版会直接停产）。默认开启")]
        [SettingPropertyGroup("功能开关")]
        public bool MixedInputSourcing
        {
            get { return _mixedInputSourcing; }
            set
            {
                if (_mixedInputSourcing == value) return;
                _mixedInputSourcing = value;
                MixedInputSourcingCached = value;
                WorkshopModSubModule.LogInfo(value ? "[功能开关] 混合取料 = 开" : "[功能开关] 混合取料 = 关");
                OnPropertyChanged(nameof(MixedInputSourcing));
            }
        }

        private bool _warehouseCapacityByLevel = true;

        /// <summary>
        /// 【仓库容量随工坊等级】有效容量 = 原生容量（6000）× **该定居点里玩家工坊的最高等级**（Lv.5 ⇒ 30000）。
        /// ⚠️ 仓库是"每定居点一份"、等级是"每工坊一份" ⇒ 取"最高等级"是刻意口径。
        /// 【默认开】（2026-09-29 维护者指示）。
        /// 【第三十二轮口径】容量 = 该城镇里**玩家自己的**每间工坊各算一份（6000 × 该工坊等级）后**全部相加**。
        ///   例：玩家在同一城里 Lv.5 + Lv.2 ⇒ 30000 + 12000 = 42000。
        /// </summary>
        [SettingPropertyBool(
            "仓库容量随工坊等级",
            RequireRestart = false,
            HintText = "该城镇里你自己的每间工坊各算一份仓库（6000 × 该工坊等级），全部相加。默认开启")]
        [SettingPropertyGroup("功能开关")]
        public bool WarehouseCapacityByLevel
        {
            get { return _warehouseCapacityByLevel; }
            set
            {
                if (_warehouseCapacityByLevel == value) return;
                _warehouseCapacityByLevel = value;
                WarehouseCapacityByLevelCached = value;
                WorkshopModSubModule.LogInfo(value ? "[功能开关] 仓库容量随等级 = 开" : "[功能开关] 仓库容量随等级 = 关");
                OnPropertyChanged(nameof(WarehouseCapacityByLevel));
            }
        }

        private bool _workshopLimit999 = false;

        /// <summary>
        /// 【工坊数量上限 999】把"你自己能持有多少间工坊"的上限从**按氏族阶级**改成固定 **999**。
        ///
        /// 【改的是模型的两处】`WorkshopModWorkshopModel`：
        ///   · `GetMaxWorkshopCountForClanTier(tier)` —— **买工坊时的判据**
        ///     （`WorkshopsCharactersCampaignBehavior:174`：`GetMax(...) <= Hero.MainHero.OwnedWorkshops.Count` ⇒ 已达上限就买不了）；
        ///   · `MaximumWorkshopsPlayerCanHave` —— `WorkshopsCampaignBehavior` 内部数组的尺寸
        ///     （`:153/:157` 建、`:213-234` 读档时**自带"数组太小就扩容"的保护** ⇒ 时序不齐也不会出问题）。
        ///
        /// 【界面不需要我们另加】原生的 家族 → 财务 面板顶部那行「工坊 (3 / 6)」就是读这个上限
        ///   （`ClanIncomeVM:421-424`，用 `str_LEFT_over_RIGHT_in_paranthesis` 拼 LEFT/RIGHT）
        ///   ⇒ 上限改成 999 后它**自动**显示「工坊 (3 / 999)」✓
        ///
        /// ⚠️ 已知副作用（无伤、纯文案）：氏族阶级提升说明里"每级 +N 间工坊"那行的差值会变成 **0**
        ///   （`DefaultClanTierModel:91` 拿相邻两级的上限相减 ⇒ 上限被拉平了）。
        /// 【默认关】（2026-09-29 维护者指示：功能保留，但出厂默认不开）。改动即时生效（模型读静态缓存）。
        /// </summary>
        [SettingPropertyBool(
            "工坊数量上限 999",
            RequireRestart = false,
            HintText = "把你自己能持有的工坊上限固定为 999（原版按氏族阶级）；家族-财务 面板顶部的「工坊 (x / 999)」可看到。默认关闭")]
        [SettingPropertyGroup("功能开关")]
        public bool WorkshopLimit999
        {
            get { return _workshopLimit999; }
            set
            {
                if (_workshopLimit999 == value) return;
                _workshopLimit999 = value;
                WorkshopLimit999Cached = value;
                WorkshopModSubModule.LogInfo(value ? "[功能开关] 工坊数量上限 999 = 开" : "[功能开关] 工坊数量上限 999 = 关（恢复按氏族阶级）");
                OnPropertyChanged(nameof(WorkshopLimit999));
            }
        }

        // ===== Bug 修复（专门一类；**默认全开**）=====
        private bool _fixWarehouseOverConsumption = true;

        /// <summary>
        /// 【修复仓库原料超扣（原生 bug）】`WorkshopsCampaignBehavior.ConsumeInputFromWarehouse:684-704`
        /// 算出了 `num2 = min(需要, 该堆有)`，实扣却写 `AddToCounts(item, -inputCount)`，
        /// 且**每个匹配堆叠都扣一次** ⇒ 同一类别分多堆时仓库原料被多扣。开启后整段接手、按实际数量扣。
        /// 【默认开】（2026-09-29 维护者指示；关掉即回到原版行为）。
        /// </summary>
        [SettingPropertyBool(
            "修复仓库原料超扣",
            RequireRestart = false,
            HintText = "原版扣仓库原料时，同类物品分为多个堆栈会重复多扣；开启后按实际数量扣。默认开启")]
        [SettingPropertyGroup("Bug 修复")]
        public bool FixWarehouseOverConsumption
        {
            get { return _fixWarehouseOverConsumption; }
            set
            {
                if (_fixWarehouseOverConsumption == value) return;
                _fixWarehouseOverConsumption = value;
                FixWarehouseOverConsumptionCached = value;
                WorkshopModSubModule.LogInfo(value ? "[Bug修复] 仓库原料超扣修复 = 开" : "[Bug修复] 仓库原料超扣修复 = 关");
                OnPropertyChanged(nameof(FixWarehouseOverConsumption));
            }
        }

        /// <summary>热路径 / 注册前读这个缓存。</summary>
        internal static bool EnableFeaturesCached = true;

        /// <summary>【混合取料】热路径缓存（补丁里读它）。</summary>
        internal static bool MixedInputSourcingCached = true;

        /// <summary>【仓库容量随等级】热路径缓存（补丁里读它）。</summary>
        internal static bool WarehouseCapacityByLevelCached = true;

        /// <summary>【修仓库超扣】热路径缓存（补丁里读它）。</summary>
        internal static bool FixWarehouseOverConsumptionCached = true;

        /// <summary>【工坊数量上限 999】缓存（模型里读它）。</summary>
        internal static bool WorkshopLimit999Cached = false;

        /// <summary>
        /// 把 MCM 设置同步进热路径静态缓存，并把需要"强推"的原生开关应用一次。
        ///
        /// **启动期与每次 OnGameStart 都要调** —— MCM 从 JSON 读到「已有值」时不一定触发 setter，
        /// 只靠 setter 会漏掉（尤其玩家手改 JSON 后重启的情形）。
        /// </summary>
        /// <param name="source">日志里标注来源，便于检索</param>
        /// <param name="forceLog">true = 即使没变化也留一行证据（启动期用）</param>
        internal static void SyncStaticCache(string source, bool forceLog)
        {
            try
            {
                WorkshopModSettings s = Instance;
                if (s == null)
                {
                    WorkshopModSubModule.LogInfo("[设置] MCM 尚未就绪，静态缓存未同步（来源: " + source + "）");
                    return;
                }

                bool enable = s.EnableFeatures;
                bool changed = (EnableFeaturesCached != enable);
                EnableFeaturesCached = enable;

                // 仓库三项可选功能（默认全关）：**也要同步** —— MCM 从 JSON 读到"已有值"时不触发 setter，
                // 只靠 setter 会漏（玩家手改 JSON 后再启动就会漏）。
                MixedInputSourcingCached = s.MixedInputSourcing;
                WarehouseCapacityByLevelCached = s.WarehouseCapacityByLevel;
                FixWarehouseOverConsumptionCached = s.FixWarehouseOverConsumption;
                WorkshopLimit999Cached = s.WorkshopLimit999;

                if (forceLog || changed)
                {
                    WorkshopModSubModule.LogInfo(string.Format(
                        "[设置] 同步静态缓存（来源: {0}）总开关={1} 调试日志={2}｜仓库：混合取料={3} 容量随等级={4} 修超扣={5}｜工坊上限999={6}",
                        source, enable ? "开" : "关", s.DebugLogMaster ? "开" : "关",
                        s.MixedInputSourcing ? "开" : "关",
                        s.WarehouseCapacityByLevel ? "开" : "关",
                        s.FixWarehouseOverConsumption ? "开" : "关",
                        s.WorkshopLimit999 ? "开" : "关"));
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("同步设置静态缓存失败（来源: " + source + "）", ex);
            }
        }
    }
}
