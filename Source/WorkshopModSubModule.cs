using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.CampaignSystem;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using Bannerlord.UIExtenderEx;
using WorkshopMod.Core;

namespace WorkshopMod
{
    /// <summary>
    /// WorkshopMod（工坊 / 商队扩展）模组主入口。
    ///
    /// 【一包多版本机制】SubModule.xml 里挂的是 Bannerlord.ModuleLoader.Workshop.dll（加载器），
    /// 它按 Tag「LoaderFilter = WorkshopMod.v*.dll」找到同目录下的 5 个版本 dll，
    /// 再读各 dll 的 AssemblyMetadata("GameVersion")，挑出与当前游戏版本匹配的那一个加载本类。
    /// 因此：**新增/重命名本类都不会影响 SubModule.xml**，只要保持 default 构造函数即可。
    ///
    /// 【生命周期会被调用多次（血泪教训，2026-09-18 的 MountMod 启动崩溃）】
    ///   Bannerlord.ModuleLoader 的 SubModule 在 `base.OnSubModuleLoad()` 与 Harmony postfix
    ///   （MBSubModuleBasePatch.OnSubModuleLoadPostfix）里各展开一次实现列表 ⇒ 本类的
    ///   OnSubModuleLoad 会被调用【多次】（每多挂一个走 loader 的 mod，展开次数还会变）。
    ///   所以**任何"只该做一次"的操作都必须幂等**：Harmony 注册、UIExtender 注册、数据初始化……
    ///
    /// 【扩展点分布】
    ///   · 【A】`OnGameStart` —— **本 mod 的主场**：工坊 / 商队是战役层系统，
    ///         CampaignBehavior（每日 tick、事件、菜单）与 GameModel（数值/逻辑替换）都在这里注册。
    ///   · 【B】`OnBeforeMissionBehaviorInitialize` —— Mission 层（战场内），
    ///         工坊/商队扩展**预期用不到**，保留以备将来（如护送商队的战斗行为）。
    ///
    /// 【改数值的优先级（重要）】
    ///   1. **首选**：注册自定义 GameModel（`campaignStarter.AddModel<WorkshopModel>(...)`）
    ///      —— 原生 WorkshopModel / CaravanModel 本来就设计成可替换组件，最干净、零补丁。
    ///   2. **次选**：Harmony 补丁。⚠️ 铁律：**绝不在模块加载期 patch 引擎热方法**；
    ///      战役层补丁在 `OnGameStart` 挂（受总开关门控），Mission 层热方法在进战斗前挂。
    ///   3. **最后**：改原生数据 `ModuleData\native_parameters.xml`（本 mod 暂未涉及）。
    ///
    /// 【适配范围】v1.3.15 / v1.4.5 / v1.4.6 / v1.4.7 / v1.4.8 / v1.5.7（当前主平台 v1.5.7，API 对照见 v1.5 反编译源码）。
    /// 版本间 API 差异用条件编译：#if VERSION_1_3 ... #else ... #endif
    /// </summary>
    public class WorkshopModSubModule : MBSubModuleBase
    {
        #region 常量与静态属性

        /// <summary>Harmony 补丁唯一所有者 ID（反向域名格式，避免与其它 mod 冲突）</summary>
        public const string ModUniqueId = "com.workshopmod.core";

        /// <summary>模组模块名，必须与 SubModule.xml 的 &lt;Id value="WorkshopMod" /&gt; 完全一致</summary>
        public const string ModName = "WorkshopMod";

        /// <summary>模组版本号（与 Packaging\SubModule.xml、部署副本 SubModule.xml 三处必须一致）</summary>
        public const string ModVersion = "1.1.1";

        /// <summary>Harmony 全局实例，供所有补丁类统一使用</summary>
        public static Harmony HarmonyInstance { get; private set; }

        /// <summary>模组主入口单例</summary>
        public static WorkshopModSubModule Instance { get; private set; }

        /// <summary>模组是否已成功完成加载</summary>
        public static bool IsLoaded { get; private set; }

        /// <summary>
        /// 一次性初始化守卫（见类注释：ModuleLoader 会把 OnSubModuleLoad 展开多次）。只放行第一次。
        /// </summary>
        private static bool _oneTimeInitDone;

        /// <summary>进程级"主份"标记键（跨程序集共享 ⇒ 静态字段挡不住两个程序集各来一份）。</summary>
        private const string PrimaryGuardKey = "WorkshopMod.PrimaryInstanceOwner";

        /// <summary>本程序集的主份实例（⚠️ 必须按**实例**判身份：单靠 static bool 挡不住同程序集 new 出的第二个实例）。</summary>
        private static object _primaryOwner;

        /// <summary>本实例是不是主份（回调与卸载一律用它判，不用 static bool）。</summary>
        private bool IsPrimaryHere { get { return ReferenceEquals(_primaryOwner, this); } }

        /// <summary>
        /// 认领主份 —— 先到先得。把**入口实例**存进 AppDomain 当令牌：同一实例重入
        /// （ModuleLoader 把本实例展开多次）仍算主份；另一个程序集来抢 ⇒ 让位。
        /// ⚠️ 兜底必须是 true：AppDomain 万一出问题，宁可两份都跑，也绝不能两份都不干活（mod 全废）。
        /// </summary>
        private bool ClaimPrimary()
        {
            try
            {
                // ⚠️ 认领必须**原子**：锁要用跨程序集共享的对象（各 dll 自己的 static lock 互相不认），
                //    这里锁 AppDomain 域对象本身；否则两个程序集可能同时读到空键、各自认领成功。
                lock (AppDomain.CurrentDomain)
                {
                    object owner = AppDomain.CurrentDomain.GetData(PrimaryGuardKey);
                    if (owner != null) return ReferenceEquals(owner, this);
                    AppDomain.CurrentDomain.SetData(PrimaryGuardKey, this);
                    return true;
                }
            }
            catch { return true; }
        }

        /// <summary>
        /// 已处理过的 GameStarter 引用。
        /// OnGameStart 每次开新战役 / 读档都会调用（必须每次都执行注册），
        /// 但【同一次】会话若被重复调用必须跳过，否则 Behavior / Model 会被注册两遍。
        /// </summary>
        private static object _lastGameStarter;

        /// <summary>【排查用】本进程内 OnSubModuleLoad 被调用了多少次</summary>
        private static int _loadCallCount;

        #endregion

        #region 实例字段

        /// <summary>
        /// UIExtenderEx 实例（承载家族界面「升级工坊」按钮 + 工坊等级显示）。
        /// ⚠️ 注册前**必须**先查 `UIExtender.GetUIExtenderFor(ModName) != null`（幂等自证守卫）——
        ///    `Register` 被拒时不抛异常、只留 `_runtime == null`，随后 `Enable()` 会
        ///    `MessageUtils.Fail ⇒ Trace.Fail ⇒ Debugger.Break` ⇒ **崩游戏**，且 try/catch 拦不住
        ///    （2026-09-18 MeritMod 的实际事故）。
        /// </summary>
        private UIExtender _uiExtender;

        /// <summary>UI 扩展是否已成功注册（决定卸载时要不要 Disable）。</summary>
        private static bool _uiExtenderRegistered;

        #endregion

        #region 核心生命周期

        protected override void OnSubModuleLoad()
        {
            base.OnSubModuleLoad();

            // 【日志出口】本次运行清空重建（幂等；必须在任何一行日志之前）
            WorkshopModLogFile.Init();

            // 【诊断】本份程序集（loader 双加载排查的唯一判据；副份也要打）
            string asmLocation = "?";
            try { asmLocation = GetType().Assembly.Location; } catch { }
            LogInfo("OnSubModuleLoad：本份程序集 = " + asmLocation);

            // ⚠️ 幂等守卫：放最前，且**不碰任何状态**（重入时把 IsLoaded 捋回 false 会让模组永久报废）
            if (_oneTimeInitDone)
            {
                LogInfo("OnSubModuleLoad 被重复调用，跳过一次性初始化（ModuleLoader 多次展开）");
                return;
            }
            _oneTimeInitDone = true;

            // 【进程级】跨程序集"主份"判据 —— 静态字段看不见另一个程序集
            if (!ClaimPrimary())
            {
                // ⚠️ 让位必须留**永远可见**的日志：否则"没跑"与"跑了没用"在日志里同形
                LogWarn("本份不是主份（另一程序集已接管）⇒ 整体让位：不挂补丁、不注册 Behavior/Model/UI｜本份程序集 = " + asmLocation);
                return;
            }
            _primaryOwner = this;

            // 确认是主份之后才写实例状态
            Instance = this;
            IsLoaded = false;

            // CrashDiag 2026-10-13: install global managed-exception hook + ownership verdict.
            //   Position matters: AFTER the idempotent guard (no double install), and as EARLY as possible.
            //   Only captures MANAGED (C#) exceptions; native (C++) crashes have no managed stack (dump only).
            //   Pass null -> auto-resolves to <this dll>/../../logs/ (= Modules\<Mod>\logs\).
            WorkshopModCrashDiag.Install(null);
            WorkshopModNativeCrashGuard.Install(null);

            // ⭐ 2026-10-13 新增：崩溃诊断（全局托管异常钩子 + 归属判定）

            // 【排查用】记录调用次数并留下证据：ModuleLoader / ButterLib 的 wrapper 都可能把实现展开多次
            _loadCallCount++;
            LogInfo(string.Format("OnSubModuleLoad 第 {0} 次调用", _loadCallCount));

            if (_loadCallCount > 1)
            {
                LogInfo("重复调用堆栈:" + Environment.NewLine + new System.Diagnostics.StackTrace(true));
            }
            else
            {
                try { AuditLifecyclePatches(); }
                catch (Exception ex) { LogError("生命周期 patch 审计失败", ex); }
            }

            LogInfo("===== 模组开始加载 =====");

            // 【排查用】最早时机挂上 Trace 转发器（默认不挂，需哨兵文件）
            WorkshopModTraceListener.Install();

            // 1. 数据目录（文档\Mount and Blade II Bannerlord\Configs\WorkshopMod）
            try
            {
                WorkshopModPaths.EnsureAll();
                WorkshopModDebug.Log("启动", string.Format("数据根目录: {0}", WorkshopModPaths.RootDir));
            }
            catch (Exception ex)
            {
                LogError("数据目录初始化失败", ex);
            }

            // 2. Harmony 实例
            //    ⚠️ 铁律：**绝不在模块加载期 patch 引擎热方法 / VM 类型**。
            //       这里**只创建实例**；补丁在 OnGameStart（战役层）或进战斗前（Mission 层）逐个手动挂载，
            //       且受「启用工坊扩展功能」总开关门控。
            //       补丁本身仍逐个手动挂载（铁律：不要用 PatchAll —— 一个目标找不到会让整批挂掉）。
            try
            {
                HarmonyInstance = new Harmony(ModUniqueId);
                LogInfo("Harmony 实例已创建（补丁将在战役开始 / 进战斗前挂载，遵循铁律）");
            }
            catch (Exception ex)
            {
                LogError("Harmony 初始化失败", ex);
            }

            // 3. 同步 MCM 设置到热路径静态缓存
            //    热路径（每次结算 / 每帧）不能查 MCM，统一缓存在 WorkshopModSettings 的静态字段里
            //    （SyncStaticCache 内部自带 try/catch）。
            WorkshopModSettings.SyncStaticCache("模组加载", true);

            // 3.5 【GauntletUI 登记表补登】⚠️ 详细机制见 `WorkshopModTextureProviderRegistry` 类注释，一句话：
            //     本 mod 的 dll 是「一包多版本加载器」**延后** Assembly.LoadFrom 加载的，
            //     而 GauntletUI 的「控件类型 / TextureProvider 类型」登记表**只在模块加载期建一次**
            //     （实测：引擎建表 21.175s，我们的 OnSubModuleLoad 24.565s ⇒ 我们不在表里）。
            //     不在表里 ⇒ `CreateInstance(名字)` 返回 null ⇒ 控件什么都不画；
            //     而那条失败断言在发布版被 `[Conditional]` 编译掉了 ⇒ **零日志**（我们因此绕了好几轮）。
            //     必须在这里补登（任何 Movie 被解析之前）。
            WorkshopModTextureProviderRegistry.Apply();

            // 4. UI 扩展（UIExtenderEx 的 Mixin + PrefabExtension）
            //    承载：家族界面 → 财务 → 工坊 右侧面板的「升级工坊」按钮 + 「工坊等级」显示行。
            //    ⚠️ 两道幂等保险缺一不可：
            //       ① 本方法会被 ModuleLoader 展开多次 ⇒ 已由上面的 _oneTimeInitDone 守卫挡住；
            //       ② `UIExtender.Register` 被拒时【不抛异常】、只留 `_runtime == null`，
            //          随后 `Enable()` ⇒ MessageUtils.Fail ⇒ Trace.Fail ⇒ Debugger.Break ⇒ 崩游戏，
            //          而且 catch 拦不住 ⇒ **必须先 `GetUIExtenderFor` 自证**。
            //    ⚠️ 必须传 Assembly：无参 `Register()` 重载已 `[Obsolete(error: true)]` = 编译错误。
            try
            {
                if (UIExtender.GetUIExtenderFor(ModName) != null)
                {
                    LogInfo("UIExtender 已存在同名实例，跳过重复注册（防止 Enable 失败崩游戏）");
                }
                else
                {
                    _uiExtender = UIExtender.Create(ModName);
                    _uiExtender.Register(Assembly.GetExecutingAssembly());
                    _uiExtender.Enable();
                    _uiExtenderRegistered = true;
                    LogInfo("UI 扩展已注册并启用（家族界面：升级工坊按钮 + 专业商队按钮 + 工坊等级显示）");
                }
            }
            catch (Exception ex)
            {
                // 界面功能不可用，但游戏其余部分不受影响
                LogError("UI 扩展初始化失败（家族界面的升级按钮/等级显示将不可用）", ex);
                _uiExtender = null;
                _uiExtenderRegistered = false;
            }

            IsLoaded = true;
            LogInfo("===== 模组加载流程结束 =====");
        }

        /// <summary>
        /// 进入存档 / 新游戏时触发（每次会话都会调用，所以这里**不能**用"只做一次"的守卫）。
        ///
        /// 【扩展点 A —— 本 mod 的主场】工坊 / 商队属于战役层系统，
        /// CampaignBehavior 与 GameModel 全部在这里注册。
        /// </summary>
        protected override void OnGameStart(Game game, IGameStarter gameStarterObject)
        {
            base.OnGameStart(game, gameStarterObject);

            // 副份让位（OnSubModuleLoad 已打过让位日志）
            if (!IsPrimaryHere) return;

            if (!IsLoaded)
                return;

            // 同一次会话被重复调用时跳过（ModuleLoader 多次展开的连带影响）
            if (ReferenceEquals(_lastGameStarter, gameStarterObject))
            {
                WorkshopModDebug.Log("启动", "OnGameStart 同一次会话重复调用，跳过注册");
                return;
            }
            _lastGameStarter = gameStarterObject;

            try
            {
                // 每次会话开始前同步一次设置：
                //   ① 模块加载期 MCM 还没就绪（此时读不到值）；
                //   ② 玩家手改 ModSettings JSON 后没重启游戏（MCM 实例仍是旧值，但 JSON 已是新值）。
                WorkshopModSettings.SyncStaticCache("OnGameStart 同步", false);

                // ⓪ 【路线 A 已**彻底移除**（2026-09-29 第二十四轮）】
                //    曾经的做法：把自备 PNG 当图集、运行时注册成引擎资源名 `workshopmod_ui_1` 再 Load 分类
                //    （`WorkshopModTextureInjector` + `WorkshopModSpriteCategory`，含那行 `[图标自检]` 探针）。
                //    实机结论：① 图集纹理必须是 **tpac 条目**，模块里的松散 PNG 引擎根本不认（`内部经验记录` §十五）；
                //              ② 强行注入虽然"资源可取 / 分类已登记"，但纹理**没有像素** ⇒ 控件只画出半透明黑块；
                //              ③ 还会在日志里刷一条假的 `Cannot find texture: workshopmod_ui_1`。
                //    ⇒ 路线 A 作废：**两个源文件 + GUI 里的 3 个声明文件（SpriteData / SpriteParts\Config / SpriteSheets）全部删除**。
                //    现在图标的**唯一来源 = 路线 B**：自定义 `TextureProvider` 直接读 mod 自己的 PNG
                //    （`WorkshopModIconTextureProvider.cs` + `WorkshopModTextureProviderRegistry.cs`
                //      + `GUI\SpriteParts\workshopmod_ui\{upgrade_button.png, upgrade_arrow.png}`，见 `内部经验记录` §十七）。

                if (gameStarterObject is CampaignGameStarter campaignStarter)
                {
                    // ⭐【总开关】关闭 ⇒ 不注册任何 Behavior / Model / 补丁（排障用"纯净对照组"）
                    if (!WorkshopModSettings.EnableFeaturesCached)
                    {
                        LogInfo("[总开关] 工坊扩展功能 = 关：本次会话不注册任何 Behavior / Model");
                    }
                    else
                    {
                        // ① CampaignBehavior：工坊等级的**存档同步**（SyncData）+ 升级事务 + 读档校验
                        campaignStarter.AddBehavior(new WorkshopModLevelBehavior());

                        // ①b CampaignBehavior：**专业商队**（自建模型/行为/结算/存档；每玩家工坊限 1 支）
                        campaignStarter.AddBehavior(new WorkshopModCaravanBehavior());

                        // ② GameModel：覆盖原生 WorkshopModel（**杠杆 A**：转换速度倍率，零补丁）
                        //    ⚠️ 用全名是为了不动顶部 using；原生 WorkshopModel 在 ComponentInterfaces 命名空间
                        campaignStarter.AddModel<TaleWorlds.CampaignSystem.ComponentInterfaces.WorkshopModel>(
                            new WorkshopModWorkshopModel());

                        // ③ Harmony 补丁（**杠杆 B**：结算金额倍率）
                        //    原生 ProduceAnOutputToTown 是 private ⇒ 无法用 GameModel 覆盖，只能补丁。
                        //    ⚠️ 铁律：在战役层（此处）挂，**不在模块加载期**；手动挂 + 单独 try/catch，不进 PatchAll。
                        WorkshopModUpgradePatch.Apply(HarmonyInstance);
                        WorkshopModUpgradePatch.ApplyPartySizeLimit(HarmonyInstance);
                        WorkshopModUpgradePatch.ApplyHideInClanParties(HarmonyInstance);
                        WorkshopModUpgradePatch.ApplyCaravanSpeedBonus(HarmonyInstance);
                        WorkshopModUpgradePatch.ApplyCaravanNoWage(HarmonyInstance);
                        WorkshopModUpgradePatch.ApplyTravelOnFootGuard(HarmonyInstance);

                        // ④ Harmony 补丁（**仓库三项可选功能**：混合取料 / 容量随等级 / 修原生超扣）
                        //    全部由 MCM 开关控制、**默认全关**；关掉时补丁原样放行原生（见 WorkshopModWarehousePatch 类注释）。
                        WorkshopModWarehousePatch.Apply(HarmonyInstance);

                        // ⑤ Harmony 补丁（**按等级降低原料消耗 · 出口补件**）
                        //    原生 `GetItemsToProduce` 是 private ⇒ 只能补丁；它只在该生产周期真正要生产时被调用。
                        //    转换速度已还原成原生（见 `WorkshopModWorkshopModel` 类注释）⇒ 原料消耗 = 原生，
                        //    产量在出口按等级补足 ⇒ 玩家可见效果：产得更多、料还是原来那么吃。
                        WorkshopModOutputPatch.Apply(HarmonyInstance);

                        LogInfo("已注册：2 个 CampaignBehavior（工坊等级/专业商队）+ 1 个 WorkshopModel（转换速度·仅量具）+ 结算倍率/专业商队出口接管补丁 + 仓库补丁 + 出口补件补丁 + 工坊商队补丁（规模/隐藏/移速/军费归零）");
                    }
                }

                InformationManager.DisplayMessage(
                    new InformationMessage(
                        string.Format("[{0} v{1}] 工坊扩展已加载", ModName, ModVersion),
                        Colors.Green));

                LogInfo("游戏会话启动，模组已在游戏内生效");
            }
            catch (Exception ex)
            {
                LogError("游戏启动阶段模组初始化失败", ex);
            }
        }

        /// <summary>
        /// 战斗场景注册窗口。
        /// 【扩展点 B】工坊 / 商队扩展**预期用不到**（它们都在战役层），保留以备将来。
        /// 时序：引擎先对本 SubModule 调 OnBeforeMissionBehaviorInitialize，
        /// 再对【此时已注册】的 behavior 统一调 OnBehaviorInitialize；到 OnMissionBehaviorInitialize 才加就太晚了。
        /// </summary>
        public override void OnBeforeMissionBehaviorInitialize(Mission mission)
        {
            base.OnBeforeMissionBehaviorInitialize(mission);

            try
            {
                if (mission == null)
                    return;

                // 目前无需介入战斗：直接返回（保持热路径零开销）。
                // 将来若要加战斗内行为，记得：
                //   ① 先同步设置（WorkshopModSettings.SyncStaticCache）；
                //   ② 受总开关门控；
                //   ③ Mission 层热方法补丁在这一刻挂（不在模块加载期）。
            }
            catch (Exception ex)
            {
                LogError("战斗初始化钩子异常", ex);
            }
        }

        /// <summary>
        /// 保留空实现：注册已前移到 OnBeforeMissionBehaviorInitialize，此处不能再 Add。
        /// </summary>
        public override void OnMissionBehaviorInitialize(Mission mission)
        {
            base.OnMissionBehaviorInitialize(mission);
        }

        /// <summary>
        /// 每帧（游戏主线程）调用。热路径，禁止在此打无门控日志。
        /// </summary>
        protected override void OnApplicationTick(float dt)
        {
            base.OnApplicationTick(dt);
        }

        protected override void OnSubModuleUnloaded()
        {
            base.OnSubModuleUnloaded();

            // ⚠️ 副份不许卸：否则会 UnpatchAll 掉主份的补丁、Disable 掉主份的 UI 扩展
            if (!IsPrimaryHere) return;

            LogInfo("开始卸载模组，清理所有资源");

            // UI 扩展释放：**只 Disable，不 Deregister**（MeritMod 全项目亦无 Deregister 调用）
            if (_uiExtender != null && _uiExtenderRegistered)
            {
                try
                {
                    _uiExtender.Disable();
                    LogInfo("UI 扩展已释放");
                }
                catch (Exception ex)
                {
                    LogError("UI 扩展释放失败", ex);
                }
                finally
                {
                    _uiExtender = null;
                    _uiExtenderRegistered = false;
                }
            }

            if (HarmonyInstance != null)
            {
                try
                {
                    // ⚠️ 将来每个补丁类都要在这里逐个 Remove：它们除了 Unpatch 还负责把各自的
                    //    幂等标志（_applied）重置回 false，否则「卸载后再加载」时 Apply 会被
                    //    幂等守卫直接跳过、补丁不会重新挂上。
                    //     ⚠️ 先逐个 Remove（它们除了 Unpatch 还会把幂等标志 _applied 复位），再 UnpatchAll
                    WorkshopModUpgradePatch.Remove(HarmonyInstance);
                    WorkshopModWarehousePatch.Remove(HarmonyInstance);
                    WorkshopModOutputPatch.Remove(HarmonyInstance);
                    HarmonyInstance.UnpatchAll(ModUniqueId);
                    HarmonyInstance = null;
                    LogInfo("Harmony 补丁已全部卸载");
                }
                catch (Exception ex)
                {
                    LogError("Harmony 补丁卸载失败", ex);
                }
            }

            // 允许下次加载重新做一次性初始化（本进程内若再次加载）
            IsLoaded = false;
            Instance = null;
            _oneTimeInitDone = false;
            _lastGameStarter = null;

            // ⚠️ 清键必须放最后：先清键会让另一份立刻认领并挂补丁，随后我们 Unpatch 就卸到它头上
            _primaryOwner = null;
            try { AppDomain.CurrentDomain.SetData(PrimaryGuardKey, null); } catch { }

            LogInfo("模组已完全卸载，所有资源已清理");
        }

        #endregion

        #region 排查工具（诊断用）

        /// <summary>
        /// 【排查用】把「谁在 patch 模块生命周期」打进运行日志。
        /// 用来确认当前环境下 ModuleLoader / ButterLib.SubModuleWrappers2 / ButterLib.DelayedSubModule
        /// 等基础设施究竟给 MBSubModuleBase 挂了多少层 patch。
        /// </summary>
        private static void AuditLifecyclePatches()
        {
            MethodBase target = AccessTools.Method(typeof(MBSubModuleBase), "OnSubModuleLoad");
            if (target == null)
            {
                LogInfo("[审计] 找不到 MBSubModuleBase.OnSubModuleLoad");
                return;
            }

            Patches info = Harmony.GetPatchInfo(target);
            if (info == null)
            {
                LogInfo("[审计] MBSubModuleBase.OnSubModuleLoad 当前没有任何 patch");
                return;
            }

            LogInfo("[审计] OnSubModuleLoad patch owners: " + string.Join(" | ", info.Owners.ToArray()));
            foreach (Patch p in info.Prefixes)
            {
                LogInfo(string.Format("[审计]   prefix  owner={0} method={1}.{2} priority={3}",
                    p.owner,
                    p.PatchMethod.DeclaringType != null ? p.PatchMethod.DeclaringType.FullName : "(null)",
                    p.PatchMethod.Name,
                    p.priority));
            }
            foreach (Patch p in info.Postfixes)
            {
                LogInfo(string.Format("[审计]   postfix owner={0} method={1}.{2} priority={3}",
                    p.owner,
                    p.PatchMethod.DeclaringType != null ? p.PatchMethod.DeclaringType.FullName : "(null)",
                    p.PatchMethod.Name,
                    p.priority));
            }
        }

        #endregion

        #region 公共日志工具

        /// <summary>
        /// 信息级日志（生命周期 / 存读档 / 自愈等状态级）：**永远输出**，不受调试开关影响。
        /// </summary>
        public static void LogInfo(string message)
        {
            WorkshopModLogFile.WriteInfo(string.Format("[{0} v{1}] {2}", ModName, ModVersion, message));
        }

        /// <summary>
        /// 调试档（受 MCM「开发者选项 → 调试日志总开关」控制）：**只进本 mod 的日志文件**，
        /// **不进游戏运行日志** —— 高频 / 流程细节走这里，rgl_log 才不会被刷屏（2026-10-11 维护者定案）。
        /// </summary>
        public static void LogTrace(string message)
        {
            WorkshopModLogFile.WriteTrace(string.Format("[{0} v{1}] {2}", ModName, ModVersion, message));
        }

        /// <summary>
        /// 警告级：**永远输出**（本文件 + 游戏运行日志）。
        /// 用于降级 / 让位 / 被拦 / 失败路径等"值得注意但不致命"的情况。
        /// </summary>
        public static void LogWarn(string message)
        {
            WorkshopModLogFile.WriteWarn(string.Format("[{0} v{1}] {2}", ModName, ModVersion, message));
        }

        /// <summary>
        /// 错误级日志：**永远输出**，自动打印完整异常链与堆栈。
        /// </summary>
        public static void LogError(string message, Exception ex)
        {
            WorkshopModLogFile.WriteError(string.Format("[{0} v{1}] [错误] {2}: {3}", ModName, ModVersion, message, ex.Message));
            WorkshopModLogFile.WriteError("异常堆栈: " + ex.StackTrace);

            if (ex.InnerException != null)
            {
                WorkshopModLogFile.WriteError("内部异常: " + ex.InnerException.Message);
                WorkshopModLogFile.WriteError("内部异常堆栈: " + ex.InnerException.StackTrace);
            }
        }

        #endregion
    }
}
