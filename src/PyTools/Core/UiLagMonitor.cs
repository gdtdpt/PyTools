using System;
using System.Diagnostics;
using System.Windows.Threading;

namespace PyTools.Core
{
    /// <summary>
    /// 主线程卡顿探针（2026-12-03）：用户反馈「cron 多次开关后主界面会卡住一段时间」，
    /// 且不易复现——这种问题没有时间戳就只能靠猜，所以常驻一个低开销采样：
    /// 每 400ms 打一拍，实际间隔明显超时（&gt;800ms）就把停顿毫秒、GC 三代计数、
    /// 工作集写进日志，事后能看出「卡了多久 / 是不是刚 GC / 内存是否在涨」。
    ///
    /// 只在 UI 线程跑、单实例、不停表；开销 = 每 400ms 一次 Stopwatch 读数。
    /// </summary>
    internal static class UiLagMonitor
    {
        private static DispatcherTimer _timer;
        private static long _last;

        public static void Start()
        {
            if (_timer != null) return;
            _last = Stopwatch.GetTimestamp();
            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
            _timer.Tick += delegate { Sample(); };
            _timer.Start();
        }

        private static void Sample()
        {
            var now = Stopwatch.GetTimestamp();
            var ms = (now - _last) * 1000.0 / Stopwatch.Frequency;
            _last = now;
            if (ms < 800) return; // 正常抖动（布局 / 动画帧 / DPI 重排）不打日志
            long wsMb = 0;
            try { wsMb = Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024); }
            catch { }
            // Warn 级：Logger.Debug 只在 --debug 下写盘，而用户是在正常使用中遇到卡顿，
            // 必须无条件落地才能事后取证（只在真卡 >800ms 时才写，量很小）。
            Logger.Warn("ui lag " + ms.ToString("F0") + "ms gc="
                + GC.CollectionCount(0) + "/" + GC.CollectionCount(1) + "/" + GC.CollectionCount(2)
                + " ws=" + wsMb + "MB");
        }
    }
}
