using System.Diagnostics;

namespace WorkshopMod.Core
{
    /// <summary>
    /// 把 .NET 的 Trace 输出转发到游戏运行日志。
    ///
    /// 【为什么需要它（跨项目教训，来自 MountMod / MeritMod 的 2026-09-18 排查）】
    ///   Bannerlord.ModuleLoader 的 LoaderHelper、ButterLib 的若干子系统都用
    ///   `Trace.TraceError/TraceInformation/Trace.Fail` 报错，而这些默认只写 OutputDebugString，
    ///   **不落 rgl_log** ⇒ loader 明明失败了，游戏日志里却一片安静，排查时完全看不见。
    ///   本 listener 把 Trace 的每条输出转成一路 WorkshopModSubModule.LogInfo，
    ///   于是「No implementations found.」「No compatible implementations were found!」
    ///   「Implementation xxx is missing or has an invalid GameVersion」这类关键信息就能在
    ///   `rgl_log_<pid>.txt` 里直接搜到。
    ///
    /// 【重要】这里覆盖了 <see cref="TraceListener.Fail"/> 且**刻意不调用 base** ——
    ///   基类实现会走 DefaultTraceListener 的断言对话框 / Debugger.Break。
    ///   代价是**会吞掉原版与其它 mod 的断言**：原版在异常状态下会通过 `Trace.Fail` 中断/回退某些流程，
    ///   断言被吞 ⇒ 流程照常继续 ⇒ 状态停在错误结果上（MountMod 实测：原版偶发的「人物模型折叠」变成常驻）。
    ///   ⇒ 因此**默认不挂**，只在需要看 loader / ButterLib 报错时用哨兵文件临时开启。
    /// </summary>
    public sealed class WorkshopModTraceListener : TraceListener
    {
        private const string Tag = "[Trace]";

        /// <summary>是否已挂上（幂等，避免重复添加）</summary>
        public static bool Installed { get; private set; }

        /// <summary>哨兵文件名（放在数据根目录；文件存在才挂 listener）。</summary>
        private const string SentinelFileName = "_trace_listener.txt";

        /// <summary>
        /// 挂载 listener。**默认不挂** —— 只有数据根目录存在哨兵文件时才挂。
        /// </summary>
        public static void Install()
        {
            if (Installed)
                return;
            Installed = true;

            try
            {
                string sentinel = System.IO.Path.Combine(WorkshopModPaths.RootDir, SentinelFileName);
                if (!System.IO.File.Exists(sentinel))
                {
                    WorkshopModSubModule.LogInfo(Tag + " 已跳过 Trace 监听器（默认关闭；需要排障时在 "
                        + sentinel + " 放一个文件即可开启）");
                    return;
                }

                Trace.Listeners.Add(new WorkshopModTraceListener());
                WorkshopModSubModule.LogInfo(Tag + " Trace 监听器已挂载（检测到哨兵文件）");
            }
            catch (System.Exception ex)
            {
                WorkshopModSubModule.LogError("挂载 Trace 监听器失败", ex);
            }
        }

        public override void Write(string message)
        {
            Emit(message);
        }

        public override void WriteLine(string message)
        {
            Emit(message);
        }

        public override void Fail(string message)
        {
            WorkshopModSubModule.LogInfo(Tag + "[Fail] " + (message ?? "(null)"));
        }

        public override void Fail(string message, string detailMessage)
        {
            WorkshopModSubModule.LogInfo(Tag + "[Fail] " + (message ?? "(null)") + " | " + (detailMessage ?? "(null)"));
        }

        private static void Emit(string message)
        {
            if (string.IsNullOrEmpty(message))
                return;

            try
            {
                WorkshopModSubModule.LogInfo(Tag + " " + message.Trim());
            }
            catch
            {
                // 日志本身绝不能影响主流程
            }
        }
    }
}
