using System.Xml;
using Bannerlord.UIExtenderEx.Attributes;
using Bannerlord.UIExtenderEx.Prefabs2;

namespace WorkshopMod
{
    /// <summary>
    /// 【UI · 1/2】往原生工坊面板里插一个**「升级工坊」图标按钮**。
    ///
    /// 【目标】原生 Prefab `ClanIncomeWorkshop`（文件 `SandBox\GUI\Prefabs\Clan\Finance\ClanIncomeWorkshop.xml`），
    ///   锚点是其中 `Id="ManageWorkshopButton"` 的那个 50×50 图标按钮（`:15`）。
    ///   `InsertType.Append` 的语义 = `node.ParentNode.InsertAfter(新节点, node)`
    ///   （反编译 `PrefabComponent.cs:539` 核实）⇒ 插在「管理工坊」**后面**，与它并排。
    ///
    /// 【样式 1:1】复刻原生按钮的写法（尺寸 50×50 / `DoNotPassEventsToChildren` / `UpdateChildrenStates` /
    ///   `GamepadNavigationIndex`），图标走 **mod 自建 Brush** `WorkshopMod.Income.UpgradeIcon`
    ///   （定义在 `Packaging\GUI\Brushes\WorkshopMod.xml`：结构 1:1 复刻原生
    ///   `SPClan.Income.ManageWorkshopIcon` 的四态，只把 Sprite 换成 `PartyScreen\upgrade_icon`，
    ///   并加 `ImageFit` 让竖长图在 50×50 内居中适配、不拉伸）。
    ///
    ///   ⚠️⚠️ **不要在 ButtonWidget 上直接写 `Sprite` 属性**（2026-09-28 实机踩到）：
    ///     给原生 Brush 叠一个 `Sprite` 会产生**两个症状** ——
    ///       ① **图标根本没换**（按钮仍显示原生「改变工坊生产」图标）；
    ///       ② **首次打开面板时按钮空白，鼠标移上去才显示**（把 Brush 的 Default 层搅乱了）。
    ///     ⇒ 正确做法与原生一致：**图标写在 Brush 的 Layer 里**，控件只引用 Brush 名。
    ///     ⚠️ `GUI\Brushes\*.xml` 由游戏自动扫描，**不需要在 SubModule.xml 里声明**
    ///        （先例：MeritMod 的 `GUI\Brushes\MapBar.Merit.xml`，其 SubModule.xml 无任何 GUI 声明）。
    ///
    /// 【⚠️ 跨版本风险】我们只能看到 **v1.4.8** 的原生 Prefab。v1.3.15 上若该按钮或它的 Id 不同，
    ///   本扩展会**静默不生效**（`PrefabComponent.cs:271-274` 只 `DisplayUserError`，不崩游戏）。
    ///   ⇒ 验收时必须真进游戏看「升级按钮有没有出现」，不能只看编译通过。
    /// </summary>
    [PrefabExtension("ClanIncomeWorkshop", "descendant::ButtonWidget[@Id='ManageWorkshopButton']")]
    internal sealed class WorkshopModUpgradeButtonExtension : PrefabExtensionInsertPatch
    {
        /// <summary>追加为兄弟节点（插在「管理工坊」按钮之后）</summary>
        public override InsertType Type { get { return InsertType.Append; } }

        public override int Index { get { return 0; } }

        [PrefabExtensionXmlDocument]
        public XmlDocument Content
        {
            get
            {
                XmlDocument doc = new XmlDocument();
                doc.LoadXml(UpgradeButtonXml);
                return doc;
            }
        }

        /// <summary>
        /// 升级按钮：**外层 ButtonWidget 必须带 Brush（让状态机跑起来），图标由内层 BrushWidget 的 Sprite 覆盖**。
        ///
        /// ⚠️⚠️ **根因（2026-09-28 四轮实机定位）**：PrefabExtension 运行时插入的控件，
        ///   **`Default` 状态不会自动被设置**（停在空状态），而 Gauntlet 的 Brush **只按"当前状态"渲染 Style**；
        ///   状态是由**控件属性变化**驱动的，所以症状是：
        ///     · 刚插入、未动鼠标 → 状态为空 → **空白**（Layer 即使默认可见也不画）；
        ///     · 鼠标 hover        → 状态设为 `Hovered` → 显示；
        ///     · `IsEnabled` 变 false（例如升到满级置灰） → 状态设为 `Disabled` → **常态显示**。
        ///   ⇒ **点火钥匙就是"外层控件必须自己有 Brush"**：没有 Brush 的 `ButtonWidget` 不会跑状态机，
        ///     它的子控件自然也拿不到状态（`UpdateChildrenStates="true"` 传的是**它自己的**状态）。
        ///     ⇒ 因此：**外层 `ButtonWidget` 给一个原生 Brush**（状态机跑起来），
        ///       内层 `BrushWidget` 再用 `Sprite` 把图标覆盖成维护者选定的升级图标。
        ///
        /// ⭐⭐ **正解（2026-09-28 五轮定位的终点）：直接用原生为"升级图标"定义好的 Brush。**
        ///   原生 `Modules\SandBox\GUI\Brushes\PartyScreen.xml:288` 就有：
        ///     ```xml
        ///     <Brush Name="Party.TroopTuple.UpgradeIcon.Background">
        ///       <Layers><BrushLayer Name="Default" Sprite="PartyScreen\upgrade_icon" /></Layers>
        ///       <Styles><Style Name="Default"><BrushLayer Name="Default" /></Style></Styles>
        ///     </Brush>
        ///     ```
        ///   它就是"部队升级"按钮上那个图标（Sprite 正是维护者要的 `PartyScreen\upgrade_icon`）。
        ///   ⇒ **换个 Brush 名就行了**：不用自建 Brush、不用 Sprite 覆盖、不用抠图。
        ///   ⭐ 而且它的 `Default` 样式里**没有 `IsHidden`**（Layer 默认可见）⇒ 连状态机都不依赖。
        ///
        /// ⚠️ **前五轮为什么全失败（务必记住）**：
        ///   · 自建 Brush（新名字）→ 画不出来（即便配了四态 Style + 默认可见 Layer）；
        ///   · `Sprite` **字面量** → 覆盖不过 Brush 自带图标；
        ///   · `Sprite` **绑定**（`@属性`）→ 同样覆盖不掉；
        ///   · `ImageWidget` + 自建 Brush → 画不出来。
        ///   ⇒ **本项目结论：mod 想换图标，就用「原生已存在的、里面是目标 Sprite 的 Brush」，别试图新建或覆盖。**
        ///      （原生 `Brushes\*.xml` 里能搜到一堆现成的图标 Brush，按用途挑一个即可。）
        ///
        /// 现在用的是原生 Brush，所以**不需要内层子控件**，也不需要 `Sprite` 属性。
        /// </summary>
        /// ===================================================================================
        /// !! 2026-09-28 第六轮修正：上面"用 Party.TroopTuple.UpgradeIcon.Background 就行"是错的 !!
        /// ===================================================================================
        /// 【维护者实机现象】换成那个 Brush 后：**图标没了 + 点不动**。
        ///
        /// 【真正的病根（两个症状一个原因）】
        ///   `WorkshopModUpgradeEnabled` 绑的是 `CanUpgradeForUi`；它返回 false 时
        ///   （功能关 / 非玩家工坊 / **已满级** / **玩家金币不足**），`ButtonWidget` 进 `Disabled` 状态。
        ///   而 `Party.TroopTuple.UpgradeIcon.Background` **只有 `Default` 一个 Style，没有 `Disabled`**
        ///   ==> Gauntlet 按"当前状态"找 Style，找不到就什么都不画；控件没被画出来，维护者自然也点不到。
        ///
        ///   反证（为什么原来那个 Brush 反而"能看见"）：
        ///   `SPClan.Income.ManageWorkshopIcon` 四态齐全（Default / Hovered / Pressed / Disabled 0.6）
        ///   ==> 满级置灰时进 `Disabled` 态，**依旧常态可见**，所以维护者之前一直看得到图标。
        ///   （也说明当时那个工坊很可能已经是 Lv.5 —— 置灰是**正确行为**，不是没生效。）
        ///
        /// 【换 Brush 不是随便挑的，判据有两条】
        ///   1) **必须四态齐全**（Default / Hovered / Pressed / Disabled）——
        ///      只要缺 `Disabled`，一旦按钮被置灰就会整块消失、还点不到；
        ///   2) 里面是维护者要的"升级"图案。
        ///   同时**排除了图集嫌疑**：`Clan\change_workshop_production_icon`、
        ///   `PartyScreen\upgrade_icon`、`PartyScreen\troop_upgrade_button_default`
        ///   三个 Sprite 在 `SandBox\GUI\SandBoxSpriteData.xml` 里的 `SheetID` **都是 1**（同一张图集）
        ///   ==> 能画 Clan 的图就一定能画 PartyScreen 的图，跨界面不存在"图集没加载"问题。
        ///
        /// 【本轮采用】原生 `Modules\SandBox\GUI\Brushes\PartyScreen.xml:382` 的 `Party.UpgradeSlot.Button`
        ///     ```xml
        ///     <Brush Name="Party.UpgradeSlot.Button">
        ///       <Layers>
        ///         <BrushLayer Name="Default" Sprite="PartyScreen\troop_upgrade_button_default" ... />
        ///         <BrushLayer Name="Overlay" Sprite="BlankWhiteSquare_9" Color="#FCD658FF" AlphaFactor="0.25" ... />
        ///       </Layers>
        ///       <Styles>  Default(0.9) / Hovered(1.2) / Pressed(troop_upgrade_button_pressed) / Disabled(0.6)  </Styles>
        ///       <SoundProperties><EventSound EventName="Click" Audio="party/upgrade" /></SoundProperties>
        ///     </Brush>
        ///     ```
        ///   它就是部队界面**士兵升级按钮**本体的图案（还自带原生升级音效），四态齐全、且是原生为
        ///   `ButtonWidget`/`PartyUpgradeButtonWidget` 设计的按钮 Brush ==> 完全符合上面两条判据。
        ///   （原生用法参考 `SandBox\GUI\Prefabs\Party\PartyTroopManagerPopup\PartyTroopUpgradeItem.xml:109`。）
        ///
        /// 【尺寸】原生那个按钮的 Sprite 是 **83 x 66**（`troop_upgrade_button_default`），
        ///   原生弹窗里的配对尺寸是 `SuggestedWidth="64" SuggestedHeight="50"` ==> 本项目照抄 64x50，
        ///   避免把 83x66 的图案硬塞进 50x50 拉变形。
        ///
        /// 【教训归档】见 `内部经验记录` 第六节：**运行时插入的控件，Brush 必须"四态齐全"**，
        ///   否则一旦 `IsEnabled=false`，控件会**完全消失且点不到**（零报错，极易误判成"补丁没挂上"）。
        /// ===================================================================================
        /// !! 2026-09-28 第八轮（维护者截图："这次有些质感了，不过升级符号呢？"）!!
        /// ===================================================================================
        /// 【为什么只有底板、没有箭头】`Party.UpgradeSlot.Button` **只是那块「底板」的 Brush** ——
        ///   原生在部队界面里它里面装的是**士兵头像 + Hint**，**箭头根本不在它里面**：
        ///     `PartyTroopTuple.xml:226`  `<PartyUpgradeButtonWidget ... DefaultBrush="Party.UpgradeSlot.Button">`
        ///         └─ 里面只有 `HintWidget` + `ImageIdentifierWidget`（头像）+ 高亮层
        ///     `PartyTroopTuple.xml:297-299` 箭头是**另一个控件**：
        ///         `<Widget DoNotAcceptEvents="true" SuggestedWidth="45" SuggestedHeight="37"
        ///                 Sprite="PartyScreen\upgrade_icon" />`
        ///   ==> 所以要"底板 + 箭头"两层：外层 `ButtonWidget` 用原生 Brush 画底板（= 维护者说的"质感"），
        ///       内层再放一个 **裸 `Widget` + `Sprite`** 画箭头（这正是原生自己的拼法）。
        ///
        /// 【裸 `Widget` + `Sprite` 在这里为什么能成】反编译 `TaleWorlds.GauntletUI.BaseTypes.Widget`
        ///   （`Widget.cs:1125`）：`Sprite` 就是一个普通属性（`private Sprite _sprite;`）
        ///   ==> **不经过 Brush、不经过状态机** ==> 不会踩"状态名匹配不上就整块不画"那个坑（§六 / §七），
        ///     而且 `Disabled`（满级置灰）时箭头照样在 —— 正好是我们想要的。
        ///   （同类旁证：同一个面板里的分隔线 `ClanIncomeWorkshop.xml:47` 就是这么画的，一直可见。）
        ///
        /// ⚠️ **上面这两段是历史方案（路线 A：借原生 `PartyScreen\*` 图 + 补加载 Sprite 分类）—— 已作废（2026-09-29 第二十四轮）**：
        ///   现行做法是**自备图**（`GUI\SpriteParts\workshopmod_ui\*.png`）经自定义 `TextureProvider`
        ///   直接喂给原生 `TextureWidget` 的 `TextureProviderName`，**完全不依赖任何 Sprite 分类**，
        ///   也不再需要"补加载 `ui_partyscreen`"那类动作（机制与踩坑全链见 `内部经验记录` §十七）。
        /// ===================================================================================
        /// ===================================================================================
        /// !! 2026-09-28 第九轮（维护者：「加一个和管理工坊一样的悬浮提示为升级工坊就好了」）!!
        /// ===================================================================================
        /// 【结构】外层 `Widget`（**永不禁用**，只负责 hover + 提示）里放两样：
        ///   ① `ButtonWidget`（底板 Brush + 箭头，会被 `IsEnabled` 置灰）
        ///   ② `HintWidget`（悬浮提示）
        ///
        /// 【为什么提示不直接挂在按钮里（反编译实核）】
        ///   · `HintWidget`（`TaleWorlds.MountAndBlade.GauntletUI.Widgets.HintWidget`）订阅的是
        ///     **直接父控件的 `EventFire`**：父控件一抛 `HoverBegin`，它就转发成自己的
        ///     ==> 提示"跟"的是**父控件**的 hover（`DoNotPassEventsToChildren` 不影响它）；
        ///   · 而 `EventManager.CollectEnableWidgetsAt` 第 885 行是 `if (!widget.IsEnabled || !widget.IsVisible) return;`
        ///     ==> **被禁用的控件收不到 hover**，它上面的提示**永远弹不出来**。
        ///   · ⚠️ 本项目按钮在"满级 / 金币不足"时会被 `WorkshopModUpgradeEnabled` 置灰（= 禁用）
        ///     ==> 所以提示必须挂到**永不禁用的外层容器**上，否则维护者那座 Lv.5 工坊永远看不到提示。
        ///
        /// 【不会抢走点击（EventManager.cs:764-778 实核）】
        ///   点击派发按「子控件优先」取**第一个 `PreviewEvent` 返回 true** 的控件；
        ///   `HintWidget` 把 `OnPreviewMousePressed/Released/Scroll/Drag*` **全部显式 `return false`**
        ///   ==> 提示控件永远吞不掉点击；`ButtonWidget` 在收集顺序里排在容器之前 ==> 点击照样落在按钮上。
        ///
        /// 【命令为什么这么写】`Command.HoverBegin="ExecuteBeginHint"` 执行的**不是 VM 的方法**，
        ///   而是 **HintWidget 的 `DataSource`（=`HintViewModel`）自己的方法**：
        ///     `HintViewModel.ExecuteBeginHint() => MBInformationManager.ShowHint(HintText.ToString())`
        ///     `HintViewModel.ExecuteEndHint()   => MBInformationManager.HideInformations()`
        ///   ==> 照抄原生即可（同一面板里 4 个提示共用这两个命令名也不冲突）。
        /// ===================================================================================
        /// ===================================================================================
        /// !! 2026-09-28 第十轮（图源选 C）：图标搬进 mod 自备，不再依赖 SandBox 的图集 !!
        /// ===================================================================================
        /// 【为什么要搬】原来借的是 SandBox 的 Brush + 图集（图打包在 `gauntlet_ui.tpac` 里），
        ///   上游一旦改名/挪图，按钮就残（表现是**图标不显示**，不崩游戏）。搬进来即与游戏资源解耦。
        ///   从 tpac 直接抠图**已实测不可行**（包内 PNG 魔数 0 命中、DDS 魔数 0 命中 ⇒ payload 压缩过），
        ///   详见 `内部方案文档\方案_图标自备（脱离游戏资源）.md` §二。
        ///
        /// 【图从哪来】**mod 自绘的占位图**（维护者选的图源 C；随时可换，换图不用重编）：
        ///     `Packaging\GUI\SpriteParts\WorkshopMod\upgrade_button.png`（64×50 底板）
        ///     `Packaging\GUI\SpriteParts\WorkshopMod\upgrade_arrow.png` （45×37 箭头）
        ///   ⚠️ 引擎会把 `GUI\SpriteParts\<分类>\<名字>.png` **自动登记**成 Sprite `<分类>\<名字>`（零 XML）。
        ///      实证 = AnimusForge：10 个分类目录 / 约 46 张 PNG / **零 XML**，Prefab 里直接
        ///      `Sprite="af_courier\af_courier_scroll"`，而该分类在任何 XML 都没声明过（`内部经验记录` §十一）。
        ///
        /// 【四态从哪来】自己的 Brush `WorkshopMod.UpgradeButton`
        ///     （`Packaging\GUI\Brushes\WorkshopMod.xml`，照抄原生 `SPClan.Income.ManageWorkshopIcon` 的四态：
        ///      Default / Hovered ×1.25 / Pressed ×0.8 / Disabled ×0.6，另补 Selected 兜底）。
        ///   ⚠️ 缺 `Disabled` 的 Brush 一置灰就"整块不渲染且点不到"（§七）；状态名落到不存在的样式上也会不画（§六）。
        ///   ⚠️ 自建 Brush 名**可行**（AnimusForge 新建了 `AFCourierLetter.*` / `AnimusForge.EntityLink.*` 等全新名字）。
        ///
        /// 【箭头为什么还是"裸 Widget + Sprite"】`Widget.Sprite` 是普通属性、不走 Brush 与状态机
        ///   （`Widget.cs:1125`）⇒ 置灰时箭头照样在；而且这条是原生自己在用的写法（`PartyTroopTuple.xml:297-299`）。
        /// ===================================================================================
        private const string UpgradeButtonXml = @"
<ListPanel WidthSizePolicy=""CoverChildren""
           HeightSizePolicy=""CoverChildren""
           HorizontalAlignment=""Center""
           MarginLeft=""10""
           StackLayout.LayoutMethod=""HorizontalLeftToRight"">
  <Children>
   <Widget WidthSizePolicy=""Fixed""
           HeightSizePolicy=""Fixed""
           SuggestedWidth=""64""
           SuggestedHeight=""50"">
    <Children>
    <ButtonWidget Id=""WorkshopModUpgradeButton""
                  DoNotPassEventsToChildren=""true""
                  UpdateChildrenStates=""true""
                  WidthSizePolicy=""StretchToParent""
                  HeightSizePolicy=""StretchToParent""
                  Brush=""WorkshopMod.UpgradeButton""
                  Command.Click=""ExecuteWorkshopModUpgrade""
                  IsEnabled=""@WorkshopModUpgradeEnabled""
                  GamepadNavigationIndex=""1"">
      <Children>
        <!-- ===== 图标 = 【一张图 + 一个控件】（2026-09-29 第二十八轮改） =====
             【为什么从两层改成一张图】实测到的诡异现象：
               · `TextureWidget`（底板，64×50）的 provider 明明被调用（日志里出现就绪字样、也生成了绿色诊断纹理），
                 但维护者屏幕上那一格**始终看不到它的图**；
               · 而同一个按钮里的另一个 `TextureWidget`（箭头，24×20）**一直正常显示**。
               ⇒ 不再跟这个引擎层谜团死磕：把**底板 + 箭头预先合成进 `upgrade_full.png`（64×50）**，
                 整个按钮只留**一个确定能显示的控件**（原来那个箭头控件的位置与写法）。
               ⚠️ 真因查清后可以再拆回两层（`内部交接记录` 第二十八轮有登记）。
             【provider 名字怎么给】用 `@绑定`（本项目已验证可用：等级行 / 仓库行都是绑定）。 -->
        <TextureWidget DoNotAcceptEvents=""true""
                       WidthSizePolicy=""StretchToParent""
                       HeightSizePolicy=""StretchToParent""
                       Brush=""WorkshopMod.UpgradeButton""
                       TextureProviderName=""@WorkshopModIconButtonProviderName"" />

        <!-- ===== 【2026-09-29 第二十九轮】提示要在【两层】各挂一个，才能覆盖「可升级 / 已满级」两种状态 =====
             【维护者报的现象】可升级时**没有**提示、满级时**反而有**。
             【机制（反编译 + 实机一致）】`HintWidget` 订阅的是**它直接父控件**的 `EventFire` ⇒ 谁被 hover 到、
               谁那一层挂的提示才会弹：
                 · 按钮【启用】时 → 鼠标命中的是**按钮**本身 ⇒ hover 落在按钮这一层 ⇒ 外层容器那份**不触发**；
                 · 按钮【禁用】（满级）时 → 禁用控件收不到 hover（`EventManager.AnyWidgetsAt` 要求 `IsEnabled`）
                   ⇒ 命中**落到外层容器** ⇒ 外层那份**触发** ⇒ 于是满级反而有提示。
             【正解】照原生 `ManageWorkshopButton` 的写法（`ClanIncomeWorkshop.xml:15-17`：`HintWidget` 就挂在
               `ButtonWidget` 里面），**两层各挂一份**、共用同一个 `{WorkshopModUpgradeHint}`：
                 · 可升级 → 按钮这份触发；
                 · 已满级 → 命中落到外层 → 外层那份触发。
               （两份不会同时弹：同一时刻只有一层能被命中；即使同时触发，弹的也是同一段文字。）
             ⚠️ 注意 `DoNotPassEventsToChildren=true` **不影响**这份提示：`HintWidget` 靠的是**父控件的 EventFire 转发**，
               不是靠自己被命中（原生同样带 `DoNotPassEventsToChildren=true` + 按钮内 HintWidget）。 -->
        <HintWidget DataSource=""{WorkshopModUpgradeHint}""
                    WidthSizePolicy=""CoverChildren""
                    HeightSizePolicy=""CoverChildren""
                    Command.HoverBegin=""ExecuteBeginHint""
                    Command.HoverEnd=""ExecuteEndHint"" />
      </Children>
    </ButtonWidget>
    <!-- 外层容器的那一份：按钮被禁用（已满级 / 金币不足）时命中落到这里，由它来弹提示 -->
    <HintWidget DataSource=""{WorkshopModUpgradeHint}""
                WidthSizePolicy=""CoverChildren""
                HeightSizePolicy=""CoverChildren""
                Command.HoverBegin=""ExecuteBeginHint""
                Command.HoverEnd=""ExecuteEndHint"" />
    </Children>
   </Widget>
   <Widget WidthSizePolicy=""Fixed""
           HeightSizePolicy=""Fixed""
           SuggestedWidth=""64""
           SuggestedHeight=""50""
           MarginLeft=""6"">
    <Children>
    <ButtonWidget Id=""WorkshopModCaravanButton""
                  DoNotPassEventsToChildren=""true""
                  UpdateChildrenStates=""true""
                  WidthSizePolicy=""StretchToParent""
                  HeightSizePolicy=""StretchToParent""
                  Brush=""WorkshopMod.UpgradeButton""
                  Command.Click=""ExecuteWorkshopModCaravan""
                  IsEnabled=""@WorkshopModCaravanEnabled""
                  GamepadNavigationIndex=""2"">
      <Children>
        <TextureWidget DoNotAcceptEvents=""true""
                       WidthSizePolicy=""StretchToParent""
                       HeightSizePolicy=""StretchToParent""
                       Brush=""WorkshopMod.UpgradeButton""
                       TextureProviderName=""@WorkshopModCaravanButtonProviderName"" />
        <HintWidget DataSource=""{WorkshopModCaravanHint}""
                    WidthSizePolicy=""CoverChildren""
                    HeightSizePolicy=""CoverChildren""
                    Command.HoverBegin=""ExecuteBeginHint""
                    Command.HoverEnd=""ExecuteEndHint"" />
      </Children>
    </ButtonWidget>
    <HintWidget DataSource=""{WorkshopModCaravanHint}""
                WidthSizePolicy=""CoverChildren""
                HeightSizePolicy=""CoverChildren""
                Command.HoverBegin=""ExecuteBeginHint""
                Command.HoverEnd=""ExecuteEndHint"" />
    </Children>
   </Widget>
   <Widget WidthSizePolicy=""Fixed""
           HeightSizePolicy=""Fixed""
           SuggestedWidth=""64""
           SuggestedHeight=""50""
           MarginLeft=""6"">
    <Children>
    <ButtonWidget Id=""WorkshopModMercenaryButton""
                  DoNotPassEventsToChildren=""true""
                  UpdateChildrenStates=""true""
                  WidthSizePolicy=""StretchToParent""
                  HeightSizePolicy=""StretchToParent""
                  Brush=""WorkshopMod.UpgradeButton""
                  Command.Click=""ExecuteWorkshopModOpenMercenaries""
                  IsEnabled=""@WorkshopModMercenaryEnabled""
                  GamepadNavigationIndex=""3"">
      <Children>
        <TextureWidget DoNotAcceptEvents=""true""
                       WidthSizePolicy=""StretchToParent""
                       HeightSizePolicy=""StretchToParent""
                       Brush=""WorkshopMod.UpgradeButton""
                       TextureProviderName=""@WorkshopModMercenaryButtonProviderName"" />
        <HintWidget DataSource=""{WorkshopModMercenaryHint}""
                    WidthSizePolicy=""CoverChildren""
                    HeightSizePolicy=""CoverChildren""
                    Command.HoverBegin=""ExecuteBeginHint""
                    Command.HoverEnd=""ExecuteEndHint"" />
      </Children>
    </ButtonWidget>
    <HintWidget DataSource=""{WorkshopModMercenaryHint}""
                WidthSizePolicy=""CoverChildren""
                HeightSizePolicy=""CoverChildren""
                Command.HoverBegin=""ExecuteBeginHint""
                Command.HoverEnd=""ExecuteEndHint"" />
    </Children>
   </Widget>
  </Children>
</ListPanel>";
    }

    /// <summary>
    /// 【UI · 3/3】往原生「仓库容量」行**下面**再插一行「实际仓库容量」。
    ///
    /// 【为什么另插一行而不是改原生那行】原生 `WarehouseCapacityValue` 是在 VM 的 `RefreshValues()`
    ///   （`ClanFinanceWorkshopItemVM:415-419`）里按**模型全局值**算好存起来的字符串 ⇒ 改模型也改不动它；
    ///   所以另插一行，并且只在 MCM「仓库容量随工坊等级」开启、且该定居点确实有等级加成时才显示
    ///   （`IsVisible="@WorkshopModWarehouseCapacityVisible"`）⇒ 关闭时界面与原版一模一样。
    ///
    /// 【锚点】原生那一行（`ClanIncomeWorkshop.xml:93-99`）：
    ///   ```xml
    ///   <ListPanel WidthSizePolicy="StretchToParent" ...>
    ///     <Children>
    ///       <TextWidget ... Text="@WarehouseCapacityText" />
    ///       <TextWidget ... Text="@WarehouseCapacityValue" />   ← 用它作 xpath 判据
    ///     </Children>
    ///   </ListPanel>
    ///   ```
    ///   ⇒ `descendant::ListPanel[Children/TextWidget[@Text='@WarehouseCapacityValue']]`
    ///      （⚠️ 又一次必须算上 `&lt;Children&gt;` 那一层，见 `内部经验记录` §四）
    ///
    /// 【样式 1:1】与原生同级：外层 `ListPanel` + 左标签 `Clan.Stat.Name.Text` + 右数值 `Clan.Stat.Value.Text`。
    /// </summary>
    [PrefabExtension("ClanIncomeWorkshop", "descendant::ListPanel[Children/TextWidget[@Text='@WarehouseCapacityValue']]")]
    internal sealed class WorkshopModWarehouseCapacityRowExtension : PrefabExtensionInsertPatch
    {
        /// <summary>追加为兄弟节点（插在原生「仓库容量」行之后）</summary>
        public override InsertType Type { get { return InsertType.Append; } }

        public override int Index { get { return 0; } }

        [PrefabExtensionXmlDocument]
        public XmlDocument Content
        {
            get
            {
                XmlDocument doc = new XmlDocument();
                doc.LoadXml(WarehouseCapacityRowXml);
                return doc;
            }
        }

        /// <summary>
        /// 文本值绑定 Mixin 的 `WorkshopModWarehouseCapacityText`；
        /// `IsVisible` 绑定 `WorkshopModWarehouseCapacityVisible`（MCM 关 / 无等级加成 ⇒ 整行不显示）。
        /// </summary>
        private const string WarehouseCapacityRowXml = @"
<ListPanel WidthSizePolicy=""StretchToParent""
           HeightSizePolicy=""CoverChildren""
           MarginTop=""8""
           MarginBottom=""8""
           IsVisible=""@WorkshopModWarehouseCapacityVisible"">
  <Children>
    <TextWidget WidthSizePolicy=""StretchToParent""
                HeightSizePolicy=""CoverChildren""
                Brush=""Clan.Stat.Name.Text""
                VerticalAlignment=""Center""
                Text=""实际仓库容量"" />
    <TextWidget WidthSizePolicy=""StretchToParent""
                HeightSizePolicy=""CoverChildren""
                Brush=""Clan.Stat.Value.Text""
                VerticalAlignment=""Center""
                Brush.TextHorizontalAlignment=""Center""
                Text=""@WorkshopModWarehouseCapacityText"" />
  </Children>
</ListPanel>";
    }

    /// <summary>
    /// 【UI · 2/2】往原生工坊面板里插**等级区**（2 行 × 2 列，XML 见下面的 `LevelRowXml`）。
    ///
    /// 【锚点 —— 2026-10-07 维护者指正后改】`descendant::ListPanel[@DataSource='{ItemProperties}']`
    ///   这是原生**「状态 / 日薪」那一块**所在的列表，来龙去脉：
    ///     · VM 侧：原生把 Status / Daily Wage 作为 `SelectableItemPropertyVM` 塞进 `ItemProperties`
    ///       （`ClanFinanceWorkshopItemVM.cs:474-481`）；
    ///     · Prefab 侧：原生 `ClanIncomeWorkshop.xml:34` 那个 ListPanel 用 `ItemTemplate` → `StatItem`
    ///       渲染它们（`Management\StatItem.xml`：一行 = 图标 + 名 + 冒号 + 值，高 40）。
    ///   ⇒ `InsertType.Append` = 插在**「状态 / 日薪」之后**（同一块区域内）。
    ///   ⚠️ 原先锚的是标题行（`ListPanel[Children/ButtonWidget[@Id='ManageWorkshopButton']]`）⇒ 我们的块
    ///     跑到**面板最顶上跟标题挤在一起**（维护者原话："位置不对，为什么不放到原生日薪和状态一起？"）。
    ///
    ///   ⚠️⚠️ **XPath 必须带 `Children/` 那一层**（2026-09-28 实机踩到）：Gauntlet 的子控件都包在
    ///     `<Children>` 里 ⇒ `ListPanel[ButtonWidget[...]]`（直接子）**匹配不到任何节点**，游戏只留一行
    ///     `UIExtenderEx: Failed to apply extension … node at … not found.`（不崩、界面什么都不出现）。
    ///     **本项目所有 Prefab XPath 都要把 `<Children>` 一层算进去。**
    ///   ⚠️ 也刻意**不用 `.//`**：MeritMod 有反面教训（`ClanPartiesRecallButtonPrefabExtension.cs:9-13`）——
    ///     `.//` 会同时命中多层祖先 ⇒ 选中节点不确定。
    ///   ⚠️ 锚点里的 `{ItemProperties}` **照原样写**（`@DataSource` 的属性值就是这对花括号，XPath 里是普通字符）。
    ///
    /// 【样式 1:1】2026-10-07 起是 **2 行 × 2 列**（等级 + 三个增益）：
    ///   外层纵向容器 = 原生 `:51`（`VerticalTopToBottom`）；横向行 = 原生 `:102`（`HorizontalLeftToRight`）；
    ///   每格 = 原生 `:91-95`（左 `Clan.Stat.Name.Text` + 右 `Clan.Stat.Value.Text`）。
    ///   ⚠️ 外层带 `MarginLeft="50"`，与原生「状态 / 日薪」那个列表**左对齐**（`:34` 同样是 50）。
    ///   ⚠️ 演进：1 行长串（满级超出面板宽度被截断）→ 4 行 → **2×2**（维护者 2026-10-07 定）。
    /// </summary>
    [PrefabExtension("ClanIncomeWorkshop", "descendant::ListPanel[@DataSource='{ItemProperties}']")]
    internal sealed class WorkshopModLevelRowExtension : PrefabExtensionInsertPatch
    {
        /// <summary>追加为兄弟节点（插在标题行之后）</summary>
        public override InsertType Type { get { return InsertType.Append; } }

        public override int Index { get { return 0; } }

        [PrefabExtensionXmlDocument]
        public XmlDocument Content
        {
            get
            {
                XmlDocument doc = new XmlDocument();
                doc.LoadXml(LevelRowXml);
                return doc;
            }
        }

        /// <summary>
        /// **4 行**：等级 + 三个增益（产量 / 收益 / 原料消耗），每行都是「名 + 值」结构。
        ///
        /// 【样式 1:1 复刻原生】
        ///   · 外层纵向容器 = 原生 `ClanIncomeWorkshop.xml:51`（`WarehouseOptions`）的写法：
        ///     `StackLayout.LayoutMethod="VerticalTopToBottom"`；
        ///   · 每个横向行 = 原生 `:102`（Inputs）的写法：`StackLayout.LayoutMethod="HorizontalLeftToRight"`；
        ///   · 每格 = 原生 `:91-95`（Warehouse Capacity）的写法：
        ///     左标签 `Clan.Stat.Name.Text`（Fixed）+ 右值 `Clan.Stat.Value.Text`（StretchToParent、居中）；
        ///   · 行自身带 `MarginTop="8" MarginBottom="8"`（原生每一行都是这样）。
        ///
        /// ⚠️ 演进：1 行长串（满级超出宽度被截断）→ 4 行 → **2 行 × 2 列**（维护者 2026-10-07 定）。
        /// ⚠️ 标签宽取 88（不是原生单行时的 150）：2 列各占一半宽，150 会把值的空间挤掉；
        ///   四个标签都是 4 个汉字（≈64px），88 够用。
        /// ⚠️ 文本值绑 Mixin 的 4 个属性（原生属性与 Mixin 属性在绑定里同权，直接写名字）。
        /// ⚠️ 玩家可见文本：纯中文，不带 Markdown 记号（骑砍 UI 不解析 Markdown）。
        /// ⚠️⚠️ **升级后要刷新**：这 4 个属性都在 `WorkshopModClanWorkshopMixin.RefreshLevelArea()` 的
        ///   刷新名单里（**等级是源头 —— 等级一变全刷**；以后加新属性必须同步加进那个数组）。
        /// </summary>
        private const string LevelRowXml = @"
<ListPanel WidthSizePolicy=""StretchToParent"" HeightSizePolicy=""CoverChildren"" MarginLeft=""50"" StackLayout.LayoutMethod=""VerticalTopToBottom"">
  <Children>
    <ListPanel WidthSizePolicy=""StretchToParent"" HeightSizePolicy=""CoverChildren"" MarginTop=""8"" MarginBottom=""8"" StackLayout.LayoutMethod=""HorizontalLeftToRight"">
      <Children>
        <ListPanel WidthSizePolicy=""StretchToParent"" HeightSizePolicy=""CoverChildren"" StackLayout.LayoutMethod=""HorizontalLeftToRight"">
          <Children>
            <TextWidget WidthSizePolicy=""Fixed"" HeightSizePolicy=""CoverChildren"" SuggestedWidth=""88"" VerticalAlignment=""Center"" Brush=""Clan.Stat.Name.Text"" Text=""工坊等级"" />
            <TextWidget WidthSizePolicy=""StretchToParent"" HeightSizePolicy=""CoverChildren"" VerticalAlignment=""Center"" Brush=""Clan.Stat.Value.Text"" Brush.TextHorizontalAlignment=""Center"" Text=""@WorkshopModLevelValueText"" />
          </Children>
        </ListPanel>
        <ListPanel WidthSizePolicy=""StretchToParent"" HeightSizePolicy=""CoverChildren"" StackLayout.LayoutMethod=""HorizontalLeftToRight"">
          <Children>
            <TextWidget WidthSizePolicy=""Fixed"" HeightSizePolicy=""CoverChildren"" SuggestedWidth=""88"" VerticalAlignment=""Center"" Brush=""Clan.Stat.Name.Text"" Text=""产量加成"" />
            <TextWidget WidthSizePolicy=""StretchToParent"" HeightSizePolicy=""CoverChildren"" VerticalAlignment=""Center"" Brush=""Clan.Stat.Value.Text"" Brush.TextHorizontalAlignment=""Center"" Text=""@WorkshopModOutputBonusText"" />
          </Children>
        </ListPanel>
      </Children>
    </ListPanel>
    <ListPanel WidthSizePolicy=""StretchToParent"" HeightSizePolicy=""CoverChildren"" MarginTop=""8"" MarginBottom=""8"" StackLayout.LayoutMethod=""HorizontalLeftToRight"">
      <Children>
        <ListPanel WidthSizePolicy=""StretchToParent"" HeightSizePolicy=""CoverChildren"" StackLayout.LayoutMethod=""HorizontalLeftToRight"">
          <Children>
            <TextWidget WidthSizePolicy=""Fixed"" HeightSizePolicy=""CoverChildren"" SuggestedWidth=""88"" VerticalAlignment=""Center"" Brush=""Clan.Stat.Name.Text"" Text=""收益加成"" />
            <TextWidget WidthSizePolicy=""StretchToParent"" HeightSizePolicy=""CoverChildren"" VerticalAlignment=""Center"" Brush=""Clan.Stat.Value.Text"" Brush.TextHorizontalAlignment=""Center"" Text=""@WorkshopModIncomeBonusText"" />
          </Children>
        </ListPanel>
        <ListPanel WidthSizePolicy=""StretchToParent"" HeightSizePolicy=""CoverChildren"" StackLayout.LayoutMethod=""HorizontalLeftToRight"">
          <Children>
            <TextWidget WidthSizePolicy=""Fixed"" HeightSizePolicy=""CoverChildren"" SuggestedWidth=""88"" VerticalAlignment=""Center"" Brush=""Clan.Stat.Name.Text"" Text=""原料消耗"" />
            <TextWidget WidthSizePolicy=""StretchToParent"" HeightSizePolicy=""CoverChildren"" VerticalAlignment=""Center"" Brush=""Clan.Stat.Value.Text"" Brush.TextHorizontalAlignment=""Center"" Text=""@WorkshopModConsumptionReductionText"" />
          </Children>
        </ListPanel>
      </Children>
    </ListPanel>
    <TextWidget WidthSizePolicy=""StretchToParent""
                HeightSizePolicy=""CoverChildren""
                MarginTop=""8""
                MarginBottom=""8""
                Brush=""Clan.Stat.Value.Text""
                Brush.TextHorizontalAlignment=""Left""
                Text=""@WorkshopModCaravanSummaryText"" />
  </Children>
</ListPanel>";
    }


    /// <summary>
    /// 【UI · 1.1.1 原料补给】在原生「Store Output Percentage」（仓库产出比例）行下面插一行「原料储备比例」滑块。
    /// 锚点：原生 ClanIncomeWorkshop.xml WarehouseOptions 里的 StoreOutputPercentage ListPanel
    ///   （Children/TextWidget[@Text='@StoreOutputPercentageText']）；Append = 插在它之后。
    /// 滑块绑 Mixin 的 WorkshopModMaterialPercent（0..100，5% 步进，0=关闭）；显隐绑 WorkshopModMaterialVisible。
    /// </summary>
    [PrefabExtension("ClanIncomeWorkshop", "descendant::ListPanel[Children/TextWidget[@Text='@StoreOutputPercentageText']]")]
    internal sealed class WorkshopModMaterialRatioRowExtension : PrefabExtensionInsertPatch
    {
        public override InsertType Type { get { return InsertType.Append; } }

        public override int Index { get { return 0; } }

        [PrefabExtensionXmlDocument]
        public XmlDocument Content
        {
            get
            {
                XmlDocument doc = new XmlDocument();
                doc.LoadXml(MaterialRatioRowXml);
                return doc;
            }
        }

        private const string MaterialRatioRowXml = @"
<ListPanel WidthSizePolicy=""StretchToParent""
           HeightSizePolicy=""CoverChildren""
           MarginTop=""8""
           MarginBottom=""8""
           StackLayout.LayoutMethod=""HorizontalLeftToRight""
           IsVisible=""@WorkshopModMaterialVisible"">
  <Children>
    <TextWidget WidthSizePolicy=""Fixed""
                HeightSizePolicy=""CoverChildren""
                SuggestedWidth=""150""
                VerticalAlignment=""Center""
                Brush=""Clan.Stat.Name.Text""
                Text=""原料储备比例"">
      <Children>
        <HintWidget DataSource=""{WorkshopModMaterialHint}"" WidthSizePolicy=""StretchToParent"" HeightSizePolicy=""CoverChildren"" Command.HoverBegin=""ExecuteBeginHint"" Command.HoverEnd=""ExecuteEndHint"" IsEnabled=""false"" />
      </Children>
    </TextWidget>
    <SliderWidget WidthSizePolicy=""Fixed""
                  HeightSizePolicy=""Fixed""
                  SuggestedWidth=""168""
                  SuggestedHeight=""32""
                  VerticalAlignment=""Center""
                  Filler=""Filler""
                  Handle=""SliderHandle""
                  MinValueInt=""0""
                  MaxValueInt=""50""
                  IsDiscrete=""true""
                  DiscreteIncrementInterval=""5""
                  ValueInt=""@WorkshopModMaterialPercent""
                  UpdateValueOnRelease=""true""
                  DoNotUpdateHandleSize=""true"">
      <Children>
        <Widget WidthSizePolicy=""Fixed"" HeightSizePolicy=""Fixed"" SuggestedWidth=""186"" SuggestedHeight=""30"" HorizontalAlignment=""Center"" VerticalAlignment=""Center"" Sprite=""SPGeneral\SPOptions\standart_slider_canvas"" IsEnabled=""false"" />
        <Widget Id=""Filler"" WidthSizePolicy=""Fixed"" HeightSizePolicy=""Fixed"" SuggestedWidth=""168"" SuggestedHeight=""26"" VerticalAlignment=""Center"" Sprite=""SPGeneral\SPOptions\standart_slider_fill"" ClipContents=""true"">
          <Children>
            <Widget WidthSizePolicy=""Fixed"" HeightSizePolicy=""Fixed"" SuggestedWidth=""168"" SuggestedHeight=""26"" HorizontalAlignment=""Left"" VerticalAlignment=""Center"" Sprite=""SPGeneral\SPOptions\standart_slider_fill"" />
          </Children>
        </Widget>
        <Widget WidthSizePolicy=""Fixed"" HeightSizePolicy=""Fixed"" SuggestedWidth=""198"" SuggestedHeight=""50"" HorizontalAlignment=""Center"" VerticalAlignment=""Center"" Sprite=""SPGeneral\SPOptions\standart_slider_frame"" IsEnabled=""false"" />
        <ImageWidget Id=""SliderHandle"" WidthSizePolicy=""Fixed"" HeightSizePolicy=""Fixed"" SuggestedWidth=""12"" SuggestedHeight=""30"" HorizontalAlignment=""Left"" VerticalAlignment=""Center"" Brush=""SPOptions.Slider.Handle"" DoNotAcceptEvents=""true"" />
      </Children>
    </SliderWidget>
    <TextWidget WidthSizePolicy=""StretchToParent""
                HeightSizePolicy=""CoverChildren""
                VerticalAlignment=""Center""
                Brush=""Clan.Stat.Value.Text""
                Brush.TextHorizontalAlignment=""Center""
                Text=""@WorkshopModMaterialRatioText"" />
  </Children>
</ListPanel>";
    }

}
