using System;
using System.Collections.Generic;
using System.Threading;
using PyTools.Core;

namespace PyTools.Native
{
    /// <summary>
    /// 前台窗口 capture/restore。
    /// v1 痛点根治：无 helper 进程、无 1s 超时静默放弃；恢复后采样验证 + 3 级升档重试，全程落日志。
    /// </summary>
    public static class Foreground
    {
        // 采样口径（2026-12-03 修「cron 多次开关后主界面卡住一段时间」）：
        // 这段代码跑在 UI 线程上（CompleteHide 收尾），旧参数 5 采样 × 100ms × 3 次 = 最坏阻塞 1.5 秒。
        // SetForegroundWindow 是同步 API，通常调用返回时前台已经切好，第一拍就能验证通过；
        // 只有恢复失败时才会把 1.5 秒全睡完——而失败与否取决于焦点竞争，正是「不易复现」的来源。
        // 改：采样更短更密（3×30ms），并给整条重试链一个总预算，超预算立刻收手交日志。
        private const int VerifySamples = 3;      // 每次尝试后采样次数
        private const int VerifyIntervalMs = 30;
        private const int MaxAttempts = 3;
        private const int TotalBudgetMs = 300;    // 重试链总预算：超过就不再睡，宁可在日志里记一次失败

        public sealed class RestoreReport
        {
            public IntPtr Target;
            public bool Restored;
            public int Attempts;
            public List<string> Log = new List<string>();
        }

        /// <summary>记录呼出前的前台窗口。进程内同步调用，零开销。</summary>
        public static IntPtr Capture()
        {
            return NativeMethods.GetForegroundWindow();
        }

        public static RestoreReport Restore(IntPtr target)
        {
            var report = new RestoreReport { Target = target, Restored = target == IntPtr.Zero };
            if (target == IntPtr.Zero)
            {
                report.Log.Add("target=0（呼出前无前台窗口），跳过恢复");
                return report;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                report.Attempts = attempt;
                var set = TrySetForeground(target, attempt);
                var verified = VerifyForeground(target, sw);
                report.Log.Add("attempt=" + attempt + " set=" + set + " verified=" + verified);
                if (verified)
                {
                    report.Restored = true;
                    break;
                }
                if (sw.ElapsedMilliseconds > TotalBudgetMs)
                {
                    report.Log.Add("超出总预算 " + TotalBudgetMs + "ms，停止重试");
                    break;
                }
            }
            sw.Stop();
            foreach (var line in report.Log) Logger.Debug("foreground restore: " + line);
            Logger.Info("foreground restore target=0x" + target.ToString("X") +
                        " restored=" + report.Restored + " attempts=" + report.Attempts +
                        " elapsed=" + sw.ElapsedMilliseconds + "ms");
            // 这段是 UI 线程上的同步等待：耗时超过一帧预算就记 Warn（无需 --debug 也能落盘），
            // 下次有人说「呼出没反应」时，这条能直接判定是不是前台恢复把它拖住了。
            if (sw.ElapsedMilliseconds > 120)
                Logger.Warn("foreground restore 阻塞 UI 线程 " + sw.ElapsedMilliseconds + "ms restored=" + report.Restored);
            return report;
        }

        private static bool TrySetForeground(IntPtr target, int attempt)
        {
            var targetThread = NativeMethods.GetWindowThreadProcessId(target, IntPtr.Zero);
            var currentThread = NativeMethods.GetCurrentThreadId();
            var attached = false;
            try
            {
                if (targetThread != 0 && targetThread != currentThread)
                    attached = NativeMethods.AttachThreadInput(currentThread, targetThread, true);

                // 第 2 级起补一次 ALT 键事件，绕过前台锁
                if (attempt >= 2)
                {
                    NativeMethods.keybd_event(NativeMethods.VkMenu, 0, 0, UIntPtr.Zero);
                    NativeMethods.keybd_event(NativeMethods.VkMenu, 0, 2 /* KEYEVENTF_KEYUP */, UIntPtr.Zero);
                }

                return NativeMethods.SetForegroundWindow(target);
            }
            finally
            {
                if (attached) NativeMethods.AttachThreadInput(currentThread, targetThread, false);
            }
        }

        /// <summary>采样验证，带总预算：预算用尽就带着「本次没验上」返回，绝不把 UI 线程睡死。</summary>
        private static bool VerifyForeground(IntPtr target, System.Diagnostics.Stopwatch budget)
        {
            for (var i = 0; i < VerifySamples; i++)
            {
                if (NativeMethods.GetForegroundWindow() == target) return true;
                if (budget != null && budget.ElapsedMilliseconds > TotalBudgetMs) return false;
                Thread.Sleep(VerifyIntervalMs);
            }
            return false;
        }

        /// <summary>
        /// 把指定窗口抢到前台（两步：attach 输入队列 → 补一次 ALT 键事件绕过前台锁）。
        /// 用在「从低层钩子回调里弹出独立窗」这种场景：本进程不在前台，光调 WPF 的 Activate()
        /// 会被系统静默拒绝，窗口虽然可见但键盘事件仍然流向前台程序（快速搜索窗曾因此按 Esc / 失焦都不收）。
        /// 与 <see cref="Restore"/> 的区别：验证采样更短（20ms×3），可以在 UI 线程同步调用。
        /// </summary>
        public static bool Force(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                if (!TrySetForeground(hwnd, attempt)) continue;
                for (var i = 0; i < 3; i++)
                {
                    if (NativeMethods.GetForegroundWindow() == hwnd) return true;
                    Thread.Sleep(20);
                }
            }
            Logger.Debug("foreground force failed target=0x" + hwnd.ToString("X"));
            return false;
        }
    }
}
