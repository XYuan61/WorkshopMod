using System;
using System.IO;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.GauntletUI;
using TaleWorlds.Library;
using TaleWorlds.TwoDimension;
using IOPath = System.IO.Path;

namespace WorkshopMod
{
    /// <summary>
    /// 【图标·路线 B】自定义 **TextureProvider** —— 让控件直接吃我们 mod 自己的 PNG。
    ///
    /// ==================== 为什么这是"自备图"的正路 ====================
    /// 路线 A（把 PNG 当图集、注册成引擎资源名）只是"硬凑"；而引擎本来就有一套**给控件喂非资产图片**的机制：
    ///   `TextureWidget.OnRender`（`TextureWidget.cs:181`）每帧向它的 provider 要纹理：
    ///     `Texture = TextureProvider.GetTextureForRender(twoDimensionContext);`
    ///   而 provider 是靠**类名**自动注册的（反编译 `TextureProviderFactory.RefreshProviderTypes()` 全文）：
    ///     ```csharp
    ///     foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
    ///       foreach (Type t in asm.GetTypesSafe())
    ///         if (typeof(TextureProvider).IsAssignableFrom(t) && !t.IsAbstract)
    ///             _textureProvidertypes.Add(t.Name, t);      // ← 直接按【类型名】登记
    ///     ```
    ///   ⇒ **mod 只要写一个 `TextureProvider` 子类（公有、无参构造），Prefab 里写
    ///     `TextureProviderName="类名"` 就能用** —— 不需要 sprite 声明、不需要图集、不需要 tpac ✓✓✓
    ///   （原生就是这么显示**联网图片**的：`OnlineImageTextureProvider` ✓）
    ///
    /// 【纹理怎么来】复刻原生 `OnlineImageTextureProvider.cs:90` 的做法：
    ///   `Texture.CreateTextureFromPath(new PlatformFilePath(new PlatformDirectoryPath(Application, 模块内相对目录), 文件名))`
    ///   失败再兜底 `CreateFromMemory(File.ReadAllBytes(...))` / `LoadTextureFromPath(...)`；每步都留日志。
    ///   拿到后 `SetTextureAsAlwaysValid()`（防止场景切换被判为"可释放"）并包成 TwoDimension 的 `Texture` ✓。
    ///
    /// 【状态（悬停/置灰）怎么办】`TextureWidget.OnRender` 会读**控件自己 Brush** 的当前状态层来取
    ///   `AlphaFactor / ColorFactor` ⇒ 所以我们给这两个控件也挂上自备 Brush `WorkshopMod.UpgradeButton`
    ///   （四态齐全）⇒ **图来自 provider，明暗来自 Brush** ✓✓
    ///
    /// ⚠️ 两个具体 provider 必须是 **public + 无参构造**（`Activator.CreateInstance` 要用），
    ///    且**类名就是 Prefab 里 `TextureProviderName` 的值**。
    /// </summary>
    public abstract class WorkshopModIconTextureProviderBase : TextureProvider
    {
        private static readonly string FolderRelative = "Modules/WorkshopMod/GUI/SpriteParts/workshopmod_ui";

        private TaleWorlds.Engine.Texture _engineTexture;
        private TaleWorlds.TwoDimension.Texture _wrapped;
        private bool _failed;

        private int _lastLoggedW = -1;
        private int _lastLoggedH = -1;

        /// <summary>
        /// 【量具】控件**实际被排版成多大** —— 反编译实核：`TextureWidget.UpdateTextureWidget()`（`TextureWidget.cs:131-139`）
        /// 在自己尺寸变化时会调用 `TextureProvider.SetTargetSize(宽, 高)`。
        /// ⇒ 这里打一行日志就能确定"画出来的到底是不是 32×27"，不用靠肉眼猜。
        /// 【为什么要它】2026-09-29 维护者反馈"箭头大小改了却没变"：
        ///   可能是 ① prefab 的 `SuggestedWidth/Height` 没生效；② 画出来的根本不是我们的控件；
        ///   ③ 尺寸变了但差距太小看不出。这条日志一次就能把三者分开。
        /// 【性能】只在尺寸**变化**时打（判定在拼串之前），稳态每帧零成本。
        /// </summary>
        public override void SetTargetSize(int width, int height)
        {
            try
            {
                if (width != _lastLoggedW || height != _lastLoggedH)
                {
                    _lastLoggedW = width;
                    _lastLoggedH = height;
                    WorkshopModSubModule.LogInfo(string.Format(
                        "[图标B] {0} 控件实际尺寸 = {1}x{2}（纹理原生 {3}）", Tag, width, height, Describe(_engineTexture)));
                }
            }
            catch
            {
                // 量具绝不允许影响渲染
            }
            base.SetTargetSize(width, height);
        }

        /// <summary>要加载的 PNG 文件名（相对 `GUI\SpriteParts\workshopmod_ui\`）。</summary>
        protected abstract string FileName { get; }

        /// <summary>日志里用的名字。</summary>
        protected abstract string Tag { get; }

        protected override TaleWorlds.TwoDimension.Texture OnGetTextureForRender(TwoDimensionContext twoDimensionContext, string name)
        {
            try
            {
                if (_failed) return null;          // 已经失败过：不再刷日志、不再重试
                if (_wrapped != null) return _wrapped;

                TaleWorlds.Engine.Texture tex = null;

                // ① 首选：原生 OnlineImageTextureProvider 同款（从"游戏根 + 相对目录 + 文件名"建纹理）
                try
                {
                    PlatformFilePath path = new PlatformFilePath(
                        new PlatformDirectoryPath(PlatformFileType.Application, FolderRelative), FileName);
                    tex = TaleWorlds.Engine.Texture.CreateTextureFromPath(path);
                    WorkshopModSubModule.LogInfo("[图标B] " + Tag + " CreateTextureFromPath => " + Describe(tex));
                }
                catch (Exception ex)
                {
                    WorkshopModSubModule.LogError("[图标B] " + Tag + " CreateTextureFromPath 失败", ex);
                }

                // ② 兜底：把 PNG 字节直接交给引擎
                if (tex == null)
                {
                    try
                    {
                        string abs = IOPath.Combine(GetModuleRoot(), "GUI", "SpriteParts", "workshopmod_ui", FileName);
                        if (File.Exists(abs))
                        {
                            byte[] bytes = File.ReadAllBytes(abs);
                            tex = TaleWorlds.Engine.Texture.CreateFromMemory(bytes);
                            WorkshopModSubModule.LogInfo(string.Format(
                                "[图标B] {0} CreateFromMemory({1} 字节) => {2}", Tag, bytes.Length, Describe(tex)));
                        }
                        else
                        {
                            WorkshopModSubModule.LogError("[图标B] " + Tag + " 找不到文件：" + abs, null);
                        }
                    }
                    catch (Exception ex)
                    {
                        WorkshopModSubModule.LogError("[图标B] " + Tag + " CreateFromMemory 失败", ex);
                    }
                }

                // ③ 兜底：按"文件夹 + 文件名"载
                if (tex == null)
                {
                    try
                    {
                        tex = TaleWorlds.Engine.Texture.LoadTextureFromPath(FileName, FolderRelative);
                        WorkshopModSubModule.LogInfo("[图标B] " + Tag + " LoadTextureFromPath => " + Describe(tex));
                    }
                    catch (Exception ex)
                    {
                        WorkshopModSubModule.LogError("[图标B] " + Tag + " LoadTextureFromPath 失败", ex);
                    }
                }

                if (tex == null)
                {
                    _failed = true;
                    WorkshopModSubModule.LogError("[图标B] " + Tag + " 三种载图方式全失败（这个图标不会显示）", null);
                    return null;
                }

                // 【多图标同帧创建必踩】CreateFromMemory 出来的引擎纹理默认同名/无名，
                // 必须像原生 OnlineImageTextureProvider（val.Name = "online_image_"+guid）那样给唯一名字；
                // 否则 Three TextureWidget 在同一面板里会共用同一份材质/纹理，三个按钮全显示最后加载的那张图。
                try
                {
                    tex.Name = "workshopmod_ui_" + FileName;
                    WorkshopModSubModule.LogInfo("[图标B] " + Tag + " 纹理命名 => " + tex.Name);
                }
                catch (Exception exN)
                {
                    WorkshopModSubModule.LogError("[图标B] " + Tag + " 纹理命名失败", exN);
                }

                try { tex.SetTextureAsAlwaysValid(); } catch { /* 尽力而为 */ }

                _engineTexture = tex;
                _wrapped = new TaleWorlds.TwoDimension.Texture(new EngineTexture(tex));
                WorkshopModSubModule.LogInfo("[图标B] " + Tag + " 就绪：" + Describe(tex));
                return _wrapped;
            }
            catch (Exception ex)
            {
                _failed = true;
                WorkshopModSubModule.LogError("[图标B] " + Tag + " OnGetTextureForRender 异常", ex);
                return null;
            }
        }

        private static string Describe(TaleWorlds.Engine.Texture tex)
        {
            if (tex == null) return "null";
            try { return tex.Width + "x" + tex.Height; }
            catch { return "非 null（尺寸读取失败）"; }
        }

        private static string GetModuleRoot()
        {
            try
            {
                string asmPath = typeof(WorkshopModIconTextureProviderBase).Assembly.Location;
                if (string.IsNullOrEmpty(asmPath)) return null;
                string dir = IOPath.GetDirectoryName(asmPath);
                if (string.IsNullOrEmpty(dir)) return null;
                return IOPath.GetFullPath(IOPath.Combine(dir, "..", ".."));
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 【按钮整图】`upgrade_full.png` = **底板 + 箭头合成到一张 64×50 里**（2026-09-29 第二十八轮改）。
    ///
    /// 【为什么改成"一张图一个控件"】前几轮实测到一个诡异现象：
    ///   `TextureWidget`（底板）的 provider 明明被调用（日志有"就绪"、有绿色诊断纹理生成），
    ///   但维护者屏幕上那一格里**始终看不到它的图**；而同一按钮里另一个 `TextureWidget`（箭头）却一直正常显示。
    ///   ⇒ 与其继续追这个引擎层谜团，不如**只留一个确定能显示的控件**，把底板与箭头预先合成进同一张 PNG。
    ///   （真因查清后可以再拆回两层，见 `内部交接记录` 第二十八轮的待办。）
    /// Prefab 里写 `TextureProviderName="WorkshopModIconButtonProvider"`（经 Mixin 的 @绑定传入）。
    /// </summary>
    public class WorkshopModIconButtonProvider : WorkshopModIconTextureProviderBase
    {
        public WorkshopModIconButtonProvider() { }

        protected override string FileName { get { return "upgrade_full.png"; } }
        protected override string Tag { get { return "整图"; } }
    }

    /// <summary>【专业商队按钮整图】caravan_full.png（64×50，自备 PNG，由 TextureProvider 直接喂给 TextureWidget）。</summary>
    public class WorkshopModCaravanButtonProvider : WorkshopModIconTextureProviderBase
    {
        public WorkshopModCaravanButtonProvider() { }

        protected override string FileName { get { return "caravan_full.png"; } }
        protected override string Tag { get { return "商队整图"; } }
    }

    /// <summary>【雇佣兵配置按钮整图】mercenary_full.png（64×50）。</summary>
    public class WorkshopModMercenaryButtonProvider : WorkshopModIconTextureProviderBase
    {
        public WorkshopModMercenaryButtonProvider() { }

        protected override string FileName { get { return "mercenary_full.png"; } }
        protected override string Tag { get { return "雇佣兵整图"; } }
    }

    /// <summary>【工坊护卫配置面板底图】panel_bg.png（1280×800 矢量风）。</summary>
    public class WorkshopModCaravanPanelBackgroundProvider : WorkshopModIconTextureProviderBase
    {
        public WorkshopModCaravanPanelBackgroundProvider() { }
        protected override string FileName { get { return "panel_bg.png"; } }
        protected override string Tag { get { return "配置面板底图"; } }
    }

    public class WorkshopModCaravanIconInfantryProvider : WorkshopModIconTextureProviderBase
    {
        public WorkshopModCaravanIconInfantryProvider() { }
        protected override string FileName { get { return "icon_infantry.png"; } }
        protected override string Tag { get { return "步战图标"; } }
    }

    public class WorkshopModCaravanIconCrossbowProvider : WorkshopModIconTextureProviderBase
    {
        public WorkshopModCaravanIconCrossbowProvider() { }
        protected override string FileName { get { return "icon_crossbow.png"; } }
        protected override string Tag { get { return "弩手图标"; } }
    }

    public class WorkshopModCaravanIconCavalryProvider : WorkshopModIconTextureProviderBase
    {
        public WorkshopModCaravanIconCavalryProvider() { }
        protected override string FileName { get { return "icon_cavalry.png"; } }
        protected override string Tag { get { return "骑手图标"; } }
    }

    public class WorkshopModCaravanIconHorseArcherProvider : WorkshopModIconTextureProviderBase
    {
        public WorkshopModCaravanIconHorseArcherProvider() { }
        protected override string FileName { get { return "icon_horsearcher.png"; } }
        protected override string Tag { get { return "骑射图标"; } }
    }
}
