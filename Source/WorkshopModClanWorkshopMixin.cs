using System;
using System.Collections.Generic;
using Bannerlord.UIExtenderEx.Attributes;
using Bannerlord.UIExtenderEx.ViewModels;
using TaleWorlds.CampaignSystem.Settlements.Workshops;
using TaleWorlds.CampaignSystem.ViewModelCollection.ClanManagement.ClanFinance;
using TaleWorlds.Core.ViewModelCollection.Information;
using TaleWorlds.Library;
using TaleWorlds.Localization;

namespace WorkshopMod
{
    /// <summary>
    /// 家族界面「财务 → 工坊」右侧详情面板的 **Mixin**：给原生 VM `ClanFinanceWorkshopItemVM` 加我们的属性与命令。
    ///
    /// 【原生对象（v1.4.8 实机已核）】
    ///   · 面板 Prefab：`SandBox\GUI\Prefabs\Clan\Finance\ClanIncomeWorkshop.xml`
    ///     （由 `ClanIncome.xml:189` 的 `<ClanIncomeWorkshop />` 引用，外层 DataSource 是 `{CurrentSelectedIncome}`）
    ///   · VM：`ClanFinanceWorkshopItemVM`，其 `public Workshop Workshop { get; private set; }`（`:77`）
    ///
    /// 【机制（反编译 UIExtenderEx 已核）】
    ///   · `[ViewModelMixin]` 按**精确类型**匹配（`ViewModelComponent.cs:129-130`）⇒ 泛型参数必须正好是这个 VM；
    ///   · 框架用 `Activator.CreateInstance(mixinType, instance)` 造实例 ⇒ **必须有 (T) 公有构造**；
    ///   · 带 `[DataSourceProperty]` 的属性会被挂到该 VM 实例上 ⇒ Prefab 里直接写 `@属性名`；
    ///   · 带 `[DataSourceMethod]` 的方法 ⇒ Prefab 里 `Command.Click="方法名"`；
    ///   · ⚠️ **没有 `CanExecuteXxx` 机制**（全项目实证）⇒ 可用性用 bool 属性绑 `IsEnabled`；
    ///   · ⚠️ **数据变了不会自动通知** ⇒ 升级完必须手动 `OnPropertyChanged("属性名")`，名字逐字符一致。
    ///
    /// 【安全】所有属性/命令都 try/catch 兜底，任何异常只留日志、返回安全默认值 —— 绝不让 UI 异常冒泡（会崩界面）。
    /// </summary>
    [ViewModelMixin]
    public class WorkshopModClanWorkshopMixin : BaseViewModelMixin<ClanFinanceWorkshopItemVM>
    {
        public WorkshopModClanWorkshopMixin(ClanFinanceWorkshopItemVM vm) : base(vm)
        {
            RegisterInstance(this);
            // 【2026-09-29 清理】这里原本有一行 `WorkshopModSpriteCategory.EnsureOwnCategoryLoaded();`
            // —— 那是【路线 A（自建 sprite 分类 / 图集 / 运行时贴图注入）】的残留。
            // 路线 A 已**定案弃用**（反编译实证：图集纹理必须是 tpac 条目，松散 PNG 引擎不认；
            // 强行注入后按钮渲染成"半透明黑块"= 注入的纹理没有像素）。
            // ⇒ 现在图标唯一来源 = 【路线 B】自定义 TextureProvider（`WorkshopModIconTextureProvider.cs`），
            //   它按**类名**自动注册、直接读 mod 自己的 PNG，**完全不碰 sprite 分类**，
            //   所以这里不需要"确保分类已加载"；留着只会每次开面板刷一条
            //   `Cannot find texture: workshopmod_ui_1` 的假报错。
        }

        /// <summary>拿到当前面板正在展示的工坊（取不到返回 null，调用方必须判空）。</summary>
        private Workshop CurrentWorkshop
        {
            get
            {
                try
                {
                    if (ViewModel == null) return null;
                    return ViewModel.Workshop;
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 取当前工坊失败", ex);
                    return null;
                }
            }
        }

        /// <summary>
        /// 【图标】按钮整图的 provider 类名（Prefab 里绑 `@WorkshopModIconButtonProviderName`）。
        /// 2026-09-29 第二十八轮起，按钮图标改成**一张合成图**（底板 + 箭头预先合进 `upgrade_full.png` 64×50），
        /// 由**单个** `TextureWidget` 承载 —— 因为实测到"底板控件那条路径"画的图在屏幕上始终看不见，
        /// 而"箭头控件"那条路径一直正常（明细见 `内部经验记录` §十七 与 `内部交接记录` 第二十八轮）。
        /// 用**绑定**而不是字面量：绑定是本项目已被验证可用的写法（等级行 / 仓库行都是绑定）。
        /// </summary>
        [DataSourceProperty]
        public string WorkshopModIconButtonProviderName
        {
            get { return "WorkshopModIconButtonProvider"; }
        }

        /// <summary>
        /// 【等级区 · 第 1 行】等级值（Prefab 里绑 `@WorkshopModLevelValueText`）。例：`Lv.3`
        ///
        /// ⚠️ 2026-10-07 维护者实测「一行写不下」⇒ 增益拆成下面 3 个属性、面板改成 **4 行**
        ///   （原来是 `Lv.5（产量 ×1.75 · 收益 ×2.40 · 耗料 −43%）`，满级时超出面板宽度被截断）。
        /// </summary>
        [DataSourceProperty]
        public string WorkshopModLevelValueText
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    if (w == null) return "—";
                    return WorkshopModLevelTable.GetLevelText(WorkshopModLevelStore.GetLevel(w));
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 生成等级文本失败", ex);
                    return "—";
                }
            }
        }

        /// <summary>【等级区 · 第 2 行】产量加成（Prefab 里绑 `@WorkshopModOutputBonusText`）。例：`×1.75`</summary>
        [DataSourceProperty]
        public string WorkshopModOutputBonusText
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    if (w == null) return "—";
                    return WorkshopModLevelTable.GetOutputBonusText(WorkshopModLevelStore.GetLevel(w));
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 生成产量加成文本失败", ex);
                    return "—";
                }
            }
        }

        /// <summary>【等级区 · 第 3 行】收益加成（Prefab 里绑 `@WorkshopModIncomeBonusText`）。例：`×2.40`</summary>
        [DataSourceProperty]
        public string WorkshopModIncomeBonusText
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    if (w == null) return "—";
                    return WorkshopModLevelTable.GetIncomeBonusText(WorkshopModLevelStore.GetLevel(w));
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 生成收益加成文本失败", ex);
                    return "—";
                }
            }
        }

        /// <summary>【等级区 · 第 4 行】原料消耗（Prefab 里绑 `@WorkshopModConsumptionReductionText`）。例：`−43%`</summary>
        [DataSourceProperty]
        public string WorkshopModConsumptionReductionText
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    if (w == null) return "—";
                    return WorkshopModLevelTable.GetConsumptionReductionText(WorkshopModLevelStore.GetLevel(w));
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 生成原料消耗文本失败", ex);
                    return "—";
                }
            }
        }

        /// <summary>
        /// 【仓库容量行】是否显示（Prefab 里绑 `IsVisible="@WorkshopModWarehouseCapacityVisible"`）。
        /// 条件：MCM「仓库容量随工坊等级」开 **且**该定居点确实吃到了等级加成（等级 &gt; 1）。
        /// 说明：原生「仓库容量」行读的是**模型全局值**（6000）⇒ 开了功能后它仍显示旧值，
        ///   所以我们**另加一行**显示"实际容量"，而不是去改原生那行（它是 VM 构造时算好存起来的字符串）。
        /// </summary>
        [DataSourceProperty]
        public bool WorkshopModWarehouseCapacityVisible
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    if (w == null || w.Settlement == null) return false;
                    int level;
                    int capacity = WorkshopModWarehousePatch.GetScaledCapacity(null, w.Settlement, out level);
                    return capacity > 0;
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 查询仓库容量可见性失败", ex);
                    return false;
                }
            }
        }

        /// <summary>【仓库容量行】文本：例如 `42000（2 间）`（第三十二轮口径：玩家自己的工坊各算一份、相加）。</summary>
        [DataSourceProperty]
        public string WorkshopModWarehouseCapacityText
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    if (w == null || w.Settlement == null) return "—";
                    int counted;
                    int capacity = WorkshopModWarehousePatch.GetScaledCapacity(null, w.Settlement, out counted);
                    if (capacity <= 0) return "—";
                    return string.Format("{0}（{1} 间）", capacity, counted);
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 生成仓库容量文本失败", ex);
                    return "—";
                }
            }
        }

        /// <summary>
        /// 【图标】升级按钮的图标 sprite 名（Prefab 里用 `Sprite="@WorkshopModUpgradeIconSprite"` **绑定**）。
        ///
        /// ⚠️⚠️ **必须用「绑定」，不能在 XML 里写字面量**（2026-09-28 四轮实机定位）：
        ///   写 `Sprite="PartyScreen\upgrade_icon"`（字面量）时**覆盖不过外层 Brush 自带的图标**
        ///   （字面量在 XML 解析阶段就设定好了，随后被 Brush 的 Style 覆盖回去）。
        ///   原生自己在用的形式就是**绑定**：`ClanIncomeWorkshop.xml:27` 的
        ///   `<BrushWidget Brush="Encyclopedia.SubPage.Settlement.Image" Sprite="@ImageName" />`。
        ///   另：`PartyScreen\upgrade_icon` 这个 sprite **真实存在**（已核实
        ///   `SandBox\GUI\SandBoxSpriteData.xml:11557`：`Width=45 Height=37 SheetX=3850 SheetY=348`，
        ///   是图集 `ui_partyscreen` 的切片）。
        ///
        /// ⛔⛔ **订正（2026-09-28 · 维护者指正 + MeritMod 血证）：下面曾写的「将来换自备 PNG」是【失败路线】，不要再走。**
        ///   MeritMod `内部经验记录` §6.31 原文：**`GUI\Sprites\` 下的 PNG 引擎不会自动登记成 sprite** ——
        ///   精灵必须登记进引擎的精灵表才会被 `ResourceDepot` 认到（它那次三次查找**全 miss**）；
        ///   当时的"兜底"是手动 `OpenGLTexture.FromFile` 造 Sprite，日志自己就写着
        ///   `手动Sprite注册成功 …（可能渲染为黑色）` ⇒ 维护者看到的是**一个黑块**。
        ///   ⚠️ 最坑的是**失败得很"好看"**：代码全程 `sp != null`、日志只有一句不起眼的提示。
        ///   ⇒ **「能取到 sprite」只是必要条件，「引擎登记过」才是充分条件。**
        ///   **正解 = 只用「引擎已登记」的 Sprite**（优先从原生 Brush 的 Layer 里取）。
        ///   本项目**现行做法（2026-09-29 定案）**：干脆不走 Sprite 路线 —— 用自定义 `TextureProvider`
        ///   把 mod 自己的 PNG 直接喂给原生 `TextureWidget`（见 `内部经验记录` §十七，实机已成功）。
        ///   （曾经试过的 `LoadSpriteCategory("ui_partyscreen")` 与自建图集注入都已删除。）
        ///
        /// ⚠️ **本属性当前没有任何 Prefab 在用**（升级按钮走原生 Brush，不需要 `Sprite` 绑定）。
        ///   保留它只为记录"这条路试过、以及为什么不行"；将来若真要自制图标，
        ///   **必须先解决"精灵登记"这一关**（MeritMod 走到手建 `SpriteCategory` 仍未走通）。
        /// </summary>
        [DataSourceProperty]
        public string WorkshopModUpgradeIconSprite
        {
            get { return "PartyScreen\\upgrade_icon"; }
        }

        /// <summary>
        /// 【悬浮提示】升级按钮的 hint（Prefab 里 `DataSource="{WorkshopModUpgradeHint}"`）。
        ///
        /// 【机制（反编译实核 v1.4）】
        ///   · `HintWidget` 订阅的是**直接父控件的 `EventFire`**：父控件抛 `HoverBegin`，
        ///     它就转发成自己的 ⇒ 提示"跟"的是**父控件**的 hover（`DoNotPassEventsToChildren` 不影响它）；
        ///   · `Command.HoverBegin="ExecuteBeginHint"` 执行的**不是本 VM 的方法**，
        ///     而是 **HintWidget 的 `DataSource`（= `HintViewModel`）自己的方法**：
        ///     `ExecuteBeginHint() => MBInformationManager.ShowHint(HintText.ToString())`、
        ///     `ExecuteEndHint() => MBInformationManager.HideInformations()`；
        ///   · ⚠️ `EventManager.CollectEnableWidgetsAt` 第 885 行 `if (!widget.IsEnabled …) return;`
        ///     ⇒ **被禁用的控件收不到 hover**、提示也弹不出来 ⇒ 本项目把 `HintWidget` 挂在
        ///     **永不禁用的外层容器**上（不是挂在会被置灰的按钮里），这样满级置灰时提示照样能弹。
        ///
        /// 【文本】以「升级工坊」开头（对齐原生「管理工坊」），后面接 `CanUpgradeForUi` 的判据文本
        ///   （**判据唯一出口**）：可升级时 = 下一级的花费与效果；不可升级时 = 原因（满级 / 金币不足…）。
        ///   ⚠️ 用 `—` 分隔而不用括号，避免与判据文本自带的括号套娃。
        /// </summary>
        [DataSourceProperty]
        public HintViewModel WorkshopModUpgradeHint
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    string text = "升级工坊";
                    if (w != null)
                    {
                        string detail;
                        WorkshopModLevelBehavior.CanUpgradeForUi(w, out detail);
                        if (!string.IsNullOrEmpty(detail))
                        {
                            text = "升级工坊 — " + detail;
                        }
                    }
                    return new HintViewModel(new TextObject(text));
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 生成升级提示失败", ex);
                    return new HintViewModel(new TextObject("升级工坊"));
                }
            }
        }

        /// <summary>
        /// 升级按钮是否可点（Prefab 里绑 `IsEnabled="@WorkshopModUpgradeEnabled"`）。
        /// 判据全部委托给 `WorkshopModLevelBehavior.CanUpgradeForUi`（**判据唯一出口**）。
        /// </summary>
        [DataSourceProperty]
        public bool WorkshopModUpgradeEnabled
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    if (w == null) return false;
                    string reason;
                    return WorkshopModLevelBehavior.CanUpgradeForUi(w, out reason);
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 查询升级可用性失败", ex);
                    return false;
                }
            }
        }

        /// <summary>【专业商队】按钮图标 provider 类名（Prefab 里绑 @WorkshopModCaravanButtonProviderName）。</summary>
        [DataSourceProperty]
        public string WorkshopModCaravanButtonProviderName
        {
            get { return "WorkshopModCaravanButtonProvider"; }
        }

        /// <summary>【工坊商队】按钮是否可点（未组建→可组建；Lv.1/2→可升级；满级/钱不够→不可）。</summary>
        [DataSourceProperty]
        public bool WorkshopModCaravanEnabled
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    if (w == null) return false;
                    return WorkshopModCaravanBehavior.IsCaravanButtonEnabled(w);
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 查询商队可用性失败", ex);
                    return false;
                }
            }
        }

        /// <summary>【工坊商队】悬浮提示（组建/升级/满级/重建中/费用）。</summary>
        [DataSourceProperty]
        public HintViewModel WorkshopModCaravanHint
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    string text = w != null ? WorkshopModCaravanBehavior.GetCaravanButtonHint(w) : "工坊商队";
                    return new HintViewModel(new TextObject(text ?? "工坊商队"));
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 生成商队提示失败", ex);
                    return new HintViewModel(new TextObject("工坊商队"));
                }
            }
        }

        /// <summary>【工坊护卫数量】面板显示：当前等级/人数/兵种数量。</summary>
        [DataSourceProperty]
        public string WorkshopModCaravanSummaryText
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    return w != null ? WorkshopModCaravanBehavior.GetSummaryText(w) : "工坊护卫：未组建";
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 生成工坊护卫数量失败", ex);
                    return "工坊护卫：?";
                }
            }
        }

        /// <summary>【雇佣兵配置】按钮图标 provider 类名。</summary>
        [DataSourceProperty]
        public string WorkshopModMercenaryButtonProviderName
        {
            get { return "WorkshopModMercenaryButtonProvider"; }
        }

        /// <summary>【雇佣兵配置】按钮是否可点（已有工坊商队才能配置）。</summary>
        [DataSourceProperty]
        public bool WorkshopModMercenaryEnabled
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    if (w == null) return false;
                    if (!WorkshopModSettings.EnableFeaturesCached) return false;
                    if (!WorkshopModLevelBehavior.IsPlayerWorkshop(w)) return false;
                    return WorkshopModCaravanBehavior.HasCaravanRecord(w);
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 查询雇佣兵配置可用性失败", ex);
                    return false;
                }
            }
        }

        /// <summary>【雇佣兵配置】悬浮提示。</summary>
        [DataSourceProperty]
        public HintViewModel WorkshopModMercenaryHint
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    string text = "雇佣兵配置";
                    if (w == null) text += " — 没有选中工坊";
                    else if (!WorkshopModLevelBehavior.IsPlayerWorkshop(w)) text += " — 这不是你的工坊";
                    else if (!WorkshopModCaravanBehavior.HasCaravanRecord(w)) text += " — 请先组建工坊商队";
                    else text += " — 选择工坊护卫/雇佣兵兵种与占比（Lv.1 可用 T3，Lv.2 解锁 T4，Lv.3 解锁 T5）";
                    return new HintViewModel(new TextObject(text));
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 生成雇佣兵提示失败", ex);
                    return new HintViewModel(new TextObject("雇佣兵配置"));
                }
            }
        }


        /// <summary>【原料补给】滑块行是否显示：功能总闸开 + 当前是玩家自己的工坊。</summary>
        [DataSourceProperty]
        public bool WorkshopModMaterialVisible
        {
            get
            {
                try
                {
                    if (!WorkshopModSettings.EnableFeaturesCached) return false;
                    Workshop w = CurrentWorkshop;
                    return w != null && WorkshopModLevelBehavior.IsPlayerWorkshop(w);
                }
                catch { return false; }
            }
        }

        /// <summary>【原料补给】滑块值：原料储备比例 0..50（5% 步进；0 = 关闭；上限 MaxMaterialRatio=50%）。</summary>
        [DataSourceProperty]
        public int WorkshopModMaterialPercent
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    if (w == null) return 0;
                    int maxPct = (int)Math.Round(WorkshopModCaravanBehavior.MaxMaterialRatio * 100f);
                    int pct = (int)Math.Round(WorkshopModCaravanBehavior.GetMaterialRatio(w) * 100f);
                    if (pct < 0) pct = 0;
                    if (pct > maxPct) pct = maxPct;
                    return pct;
                }
                catch { return 0; }
            }
            set
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    if (w == null) return;
                    int maxPct = (int)Math.Round(WorkshopModCaravanBehavior.MaxMaterialRatio * 100f);
                    int pct = value;
                    if (pct < 0) pct = 0;
                    if (pct > maxPct) pct = maxPct;
                    pct = ((pct + 2) / 5) * 5;
                    if (pct > maxPct) pct = maxPct;
                    float ratio = (float)pct / 100f;
                    if (Math.Abs(WorkshopModCaravanBehavior.GetMaterialRatio(w) - ratio) > 0.0001f)
                    {
                        WorkshopModCaravanBehavior.SetMaterialRatio(w, ratio);
                        OnPropertyChanged("WorkshopModMaterialRatioText");
                        OnPropertyChanged("WorkshopModMaterialHint");
                        if (pct != value) OnPropertyChanged("WorkshopModMaterialPercent");
                    }
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 设置原料储备比例失败", ex);
                }
            }
        }

        /// <summary>【原料补给】滑块右侧读数（例 25%；0 = 0%（关））。</summary>
        [DataSourceProperty]
        public string WorkshopModMaterialRatioText
        {
            get
            {
                try
                {
                    Workshop w = CurrentWorkshop;
                    if (w == null) return "0%（关）";
                    int maxPct = (int)Math.Round(WorkshopModCaravanBehavior.MaxMaterialRatio * 100f);
                    int pct = (int)Math.Round(WorkshopModCaravanBehavior.GetMaterialRatio(w) * 100f);
                    if (pct <= 0) return "0%（关）";
                    if (pct > maxPct) pct = maxPct;
                    return string.Format("{0}%", pct);
                }
                catch { return "0%（关）"; }
            }
        }

        /// <summary>【原料补给】滑块提示：说明目标重量口径、前置开关与当前目标。</summary>
        [DataSourceProperty]
        public HintViewModel WorkshopModMaterialHint
        {
            get
            {
                try
                {
                    return new HintViewModel(new TextObject("原料储备比例：商队会去其它城镇买回本工坊要用的原料并放进仓库，存到本工坊仓库容量的这个比例就停止采购（0% = 关闭）。需先开启「从仓库获取原材料」。"));
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("Mixin 生成原料补给提示失败", ex);
                    return new HintViewModel(new TextObject("原料储备比例"));
                }
            }
        }

        /// <summary>【工坊商队】按钮命令：未组建→组建 Lv.1；已组建且未满级→升级（扣第纳尔，立即补满）；满级→提示。</summary>
        [DataSourceMethod]
        public void ExecuteWorkshopModCaravan()
        {
            try
            {
                Workshop w = CurrentWorkshop;
                if (w == null)
                {
                    InformationManager.DisplayMessage(new InformationMessage("[工坊商队] 没有选中工坊", Colors.Yellow));
                    return;
                }
                string reason = null;
                bool ok;
                if (!WorkshopModCaravanBehavior.HasCaravanRecord(w))
                    ok = WorkshopModCaravanBehavior.TryCreateCaravan(w, out reason);
                else if (WorkshopModCaravanBehavior.GetCaravanLevel(w) < WorkshopModCaravanBehavior.MaxLevel)
                    ok = WorkshopModCaravanBehavior.TryUpgradeCaravan(w, out reason);
                else
                {
                    ok = false;
                    reason = "工坊商队已满级 Lv.3（100 人）";
                }
                if (!ok && !string.IsNullOrEmpty(reason))
                {
                    InformationManager.DisplayMessage(new InformationMessage("[工坊商队] " + reason, Colors.Yellow));
                }
                NotifyCaravanChanged();
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("执行工坊商队操作失败", ex);
            }
        }

        /// <summary>【雇佣兵配置】按钮命令：打开工坊护卫/雇佣兵兵种与占比配置面板。</summary>
        [DataSourceMethod]
        public void ExecuteWorkshopModOpenMercenaries()
        {
            try
            {
                Workshop w = CurrentWorkshop;
                if (w == null)
                {
                    InformationManager.DisplayMessage(new InformationMessage("[工坊商队] 没有选中工坊", Colors.Yellow));
                    return;
                }
                if (!WorkshopModCaravanBehavior.HasCaravanRecord(w))
                {
                    InformationManager.DisplayMessage(new InformationMessage("[工坊商队] 请先组建工坊商队，再配置雇佣兵", Colors.Yellow));
                    return;
                }
                WorkshopModCaravanConfigPanelManager.Open(w);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("打开雇佣兵配置面板失败", ex);
            }
        }

        // ---- 打开中的工坊面板实例（配置面板保存后通知数量/按钮刷新） ----
        private static readonly List<WeakReference<WorkshopModClanWorkshopMixin>> _openInstances =
            new List<WeakReference<WorkshopModClanWorkshopMixin>>();

        private static void RegisterInstance(WorkshopModClanWorkshopMixin inst)
        {
            try
            {
                lock (_openInstances)
                {
                    for (int i = _openInstances.Count - 1; i >= 0; i--)
                    {
                        WorkshopModClanWorkshopMixin x;
                        if (!_openInstances[i].TryGetTarget(out x) || x == null) _openInstances.RemoveAt(i);
                    }
                    _openInstances.Add(new WeakReference<WorkshopModClanWorkshopMixin>(inst));
                }
            }
            catch { }
        }

        public static void NotifyCaravanChanged()
        {
            try
            {
                lock (_openInstances)
                {
                    for (int i = _openInstances.Count - 1; i >= 0; i--)
                    {
                        WorkshopModClanWorkshopMixin x;
                        if (!_openInstances[i].TryGetTarget(out x) || x == null) { _openInstances.RemoveAt(i); continue; }
                        x.RefreshCaravanArea();
                    }
                }
            }
            catch { }
        }

        private void RefreshCaravanArea()
        {
            try
            {
                OnPropertyChanged("WorkshopModCaravanEnabled");
                OnPropertyChanged("WorkshopModCaravanHint");
                OnPropertyChanged("WorkshopModCaravanSummaryText");
                OnPropertyChanged("WorkshopModMercenaryEnabled");
                OnPropertyChanged("WorkshopModMercenaryHint");
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("Mixin 刷新商队区失败", ex);
            }
        }

        /// <summary>
        /// 【等级区刷新 —— **唯一出口**】等级一变就要重刷的属性名。
        ///
        /// ⭐ 口径（维护者 2026-10-07 定）：**等级是唯一源头** —— 面板上每一格
        ///   （等级 / 产量加成 / 收益加成 / 原料消耗，以及按等级算的仓库容量行、按钮可用性与悬浮提示）
        ///   都是**按当前等级现算**的 ⇒ 所以"等级一变 ⇒ 全部一起刷"。
        /// ⚠️⚠️ 2026-10-07 维护者实测：改成 4 行时**新增了 3 个加成属性却没加进这里**
        ///   ⇒ 点升级**只有等级数字变、三个加成不变**，必须关掉面板重开才更新。
        ///   ⇒ 以后**凡"显示等级/按等级算"的新属性，都必须加进这个数组**（名字与属性名逐字符一致）。
        /// </summary>
        private static readonly string[] LevelAreaPropertyNames =
        {
            "WorkshopModLevelValueText",
            "WorkshopModOutputBonusText",
            "WorkshopModIncomeBonusText",
            "WorkshopModConsumptionReductionText",
            "WorkshopModUpgradeEnabled",
            "WorkshopModUpgradeHint",
            "WorkshopModWarehouseCapacityVisible",
            "WorkshopModWarehouseCapacityText",
            "WorkshopModMaterialRatioText",
            "WorkshopModMaterialHint",
        };

        /// <summary>等级变化后重刷等级区的所有显示（名单 = `LevelAreaPropertyNames`）。异常只留日志，绝不冒泡。</summary>
        private void RefreshLevelArea()
        {
            try
            {
                for (int i = 0; i < LevelAreaPropertyNames.Length; i++)
                {
                    OnPropertyChanged(LevelAreaPropertyNames[i]);
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("Mixin 刷新等级区失败", ex);
            }
        }

        /// <summary>
        /// 升级按钮的命令（Prefab 里 `Command.Click="ExecuteWorkshopModUpgrade"`）。
        /// 失败时把中文原因用局内消息告诉玩家（局内消息 = `InformationManager.DisplayMessage`，绝不自建 UI 控件）。
        /// </summary>
        [DataSourceMethod]
        public void ExecuteWorkshopModUpgrade()
        {
            try
            {
                Workshop w = CurrentWorkshop;
                if (w == null)
                {
                    InformationManager.DisplayMessage(new InformationMessage(
                        "[工坊升级] 没有选中工坊", Colors.Yellow));
                    return;
                }

                string reason;
                bool ok = WorkshopModLevelBehavior.TryUpgrade(w, out reason);

                if (!ok && !string.IsNullOrEmpty(reason))
                {
                    InformationManager.DisplayMessage(new InformationMessage(
                        "[工坊升级] " + reason, Colors.Yellow));
                }

                // ⚠️ 数据变了必须手动刷通知（**唯一出口 `RefreshLevelArea`**）
                //    —— 2026-10-07 维护者实测踩到：改成 4 行时新增了 3 个加成属性，却没加进刷新列表
                //       ⇒ 点升级**只有等级数字变、三个加成不变**，必须关掉面板重开才更新。
                //    ⇒ 现在要刷的属性名集中在一个数组里，**加属性就必须加进去**（防再漏）。
                RefreshLevelArea();
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("执行工坊升级失败", ex);
                try
                {
                    InformationManager.DisplayMessage(new InformationMessage(
                        "[工坊升级] 内部错误，详见运行日志", Colors.Red));
                }
                catch { /* 提示失败也不能再抛 */ }
            }
        }
    }
}
