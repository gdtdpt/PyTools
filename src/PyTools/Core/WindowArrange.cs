using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using PyTools.Native;

namespace PyTools.Core
{
    /// <summary>
    /// 窗口排布 P0（2026-12-01）：只作用于「呼出壳之前的焦点窗口」，五个动作
    /// 左半 / 右半 / 最大化 / 居中 / 恢复。入口走 `win␣` / `窗口␣` 别名清单态（同 fav/wf 纪律）。
    ///
    /// 关键口径（设计稿逐项定稿，勿漂移）：
    /// - 最大化 = 工作区整幅 SetWindowPos，**不用 SW_MAXIMIZE**——系统最大化态会让恢复语义失效；
    /// - 恢复 = 每窗口**一层**快照：首次排布动作前存当前几何，之后不再覆盖；恢复 = 取快照还回去、
    ///   同时把当前几何存回快照（两态互换，连按两次恢复在两状态间切换）；会话内存、不落盘；
    /// - 落位一律物理像素：DWM 真实边界（避开 GetWindowRect 的不可见阴影边）+ 目标屏工作区；
    ///   SetWindowPos 的坐标是「含不可见边」的窗口矩形，落位前按 DWM 边框差反向补偿；
    /// - 最小化/系统最大化的窗口先 SW_RESTORE 再排布；
    /// - 提权窗口（UIPI 拒绝 SetWindowPos）与全屏独占窗口在 Precheck 拦下，壳不藏、直接 toast。
    /// </summary>
    public static class WindowArrange
    {
        /// <summary>专属状态别名（别名 + 空格进入；整串则主搜索出入口行）。</summary>
        public static readonly string[] ModeAliases = { "win", "窗口" };

        public const string BrowseId = "win-browse";  // 主搜索入口行（整串就是别名时出现）
        public const string IdLeft = "win-left";
        public const string IdRight = "win-right";
        public const string IdMax = "win-max";
        public const string IdCenter = "win-center";
        public const string IdRestore = "win-restore";

        public static bool IsEntryQuery(string query)
        {
            return ModeAlias.IsExact(query ?? "", ModeAliases);
        }

        /// <summary>是否五个排布动作之一的 CommandId（信息行 / 入口行不算）。</summary>
        public static bool IsArrangeAction(string commandId)
        {
            return commandId == IdLeft || commandId == IdRight || commandId == IdMax
                || commandId == IdCenter || commandId == IdRestore;
        }

        public static bool TryMatchModeAlias(string text, out string filter)
        {
            return ModeAlias.TryMatch(text ?? "", ModeAliases, out filter);
        }

        // ---- 快照栈（每窗口一层，会话内存）----

        private static readonly object Gate = new object();
        private static readonly Dictionary<long, NativeMethods.NativeRect> Snapshots = new Dictionary<long, NativeMethods.NativeRect>();

        public static bool HasSnapshot(IntPtr hwnd)
        {
            lock (Gate) { return Snapshots.ContainsKey(hwnd.ToInt64()); }
        }

        /// <summary>首次排布动作前调用；已有快照不覆盖（P0 一层语义：恢复回「最初动手前」的位置）。</summary>
        internal static void StoreSnapshot(IntPtr hwnd, NativeMethods.NativeRect frame)
        {
            lock (Gate)
            {
                Snapshots[hwnd.ToInt64()] = frame;
            }
        }

        /// <summary>恢复动作用：取快照、把当前几何存回（互换两态）。无快照返回 false。</summary>
        internal static bool TrySwapSnapshot(IntPtr hwnd, NativeMethods.NativeRect currentFrame, out NativeMethods.NativeRect previous)
        {
            lock (Gate)
            {
                var key = hwnd.ToInt64();
                if (!Snapshots.TryGetValue(key, out previous)) return false;
                Snapshots[key] = currentFrame;
                return true;
            }
        }

        /// <summary>清掉指定窗口的快照（自测清理用；窗口关闭后的残留记录无害，不用追）。</summary>
        public static void ClearSnapshot(IntPtr hwnd)
        {
            lock (Gate) { Snapshots.Remove(hwnd.ToInt64()); }
        }

        // ---- 行构建 ----

        /// <summary>
        /// 排布清单行表：五个动作行，全部可执行（2026-12-01 验收反馈：信息行取消，
        /// 目标窗口说明挪到搜索框 placeholder——清单里每一行都是实动作）。
        /// 过滤按「动作标题 + 英文别名」包含匹配（2026-12-01 验收反馈：left/right/max/center/restore
        /// 等系统贴靠肌肉记忆词可直接过滤）；恢复行无快照、居中行窗口已铺满时灰置（Disabled，行仍在但点不动）。
        /// </summary>
        public static List<AppEntry> BuildRows(IntPtr target, string filter)
        {
            var rows = new List<AppEntry>();
            var text = (filter ?? "").Trim();
            AddAction(rows, target, IdLeft, "左半屏", "贴靠当前屏幕工作区左半（left）", "Icon.WinLeft", false, text, "left");
            AddAction(rows, target, IdRight, "右半屏", "贴靠当前屏幕工作区右半（right）", "Icon.WinRight", false, text, "right");
            AddAction(rows, target, IdMax, "最大化", "铺满工作区（保留任务栏，可用「恢复」还原）· max", "Icon.WinMax",
                false, text, "max");
            // 居中在窗口已铺满工作区（含排布后的最大化）时是空操作——灰置而不是点了没反应（2026-12-01 验收反馈）
            AddAction(rows, target, IdCenter, "居中", "保持尺寸，移到工作区中央（center）", "Icon.WinCenter",
                FillsWorkArea(target), text, "center");
            AddAction(rows, target, IdRestore, "恢复上次位置", "回到排布前的位置（restore）", "Icon.WinRestore",
                !HasSnapshot(target), text, "restore");
            return rows;
        }

        /// <summary>
        /// 搜索框 placeholder 文案（信息行的去向，2026-12-01）：「排布当前窗口：应用名 — 窗口标题」。
        /// 仅空过滤时可见（覆盖式 placeholder 打字即隐藏）；超长标题截断。
        /// </summary>
        public static string InfoLine(IntPtr target)
        {
            var subject = TargetSubject(target, TargetTitle(target));
            if (subject.Length > 40) subject = subject.Substring(0, 40) + "…";
            return "排布当前窗口：" + subject;
        }

        /// <summary>信息行主题：应用名在前、窗口标题在后（2026-12-01 验收反馈）。</summary>
        private static string TargetSubject(IntPtr target, string title)
        {
            var app = TargetAppName(target);
            title = (title ?? "").Trim();
            if (app.Length == 0) return title.Length > 0 ? title : "(未知)";
            if (title.Length == 0 || string.Equals(app, title, StringComparison.OrdinalIgnoreCase)) return app;
            return app + " — " + title;
        }

        /// <summary>目标窗口所属进程的可执行名（去路径去 .exe）；读不到返回空串。</summary>
        public static string TargetAppName(IntPtr hwnd)
        {
            if (!NativeMethods.IsWindow(hwnd)) return "";
            uint pid;
            NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0) return "";
            var proc = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, pid);
            if (proc == IntPtr.Zero) return "";
            try
            {
                var sb = new StringBuilder(512);
                int len = sb.Capacity;
                if (!NativeMethods.QueryFullProcessImageName(proc, 0, sb, ref len) || len == 0) return "";
                var full = sb.ToString(0, len);
                var name = full.Substring(full.LastIndexOf('\\') + 1);
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
                return name;
            }
            finally { NativeMethods.CloseHandle(proc); }
        }

        private static void AddAction(List<AppEntry> rows, IntPtr target, string id, string title,
            string subtitle, string iconKey, bool disabled, string filter, params string[] aliases)
        {
            if (filter.Length > 0 && !Matches(title, aliases, filter)) return;
            var row = Row(id, title, subtitle, "", iconKey);
            row.Disabled = disabled;
            rows.Add(row);
        }

        /// <summary>动作匹配：中文标题或任一英文别名包含过滤词（不区分大小写）。</summary>
        private static bool Matches(string title, string[] aliases, string filter)
        {
            if (title.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            foreach (var alias in aliases)
                if (alias.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static AppEntry Row(string id, string name, string targetPath, string arg, string iconKey)
        {
            return new AppEntry
            {
                Name = name,
                TargetPath = targetPath,
                IsCommand = true,
                CommandId = id,
                CommandArg = arg,
                IconKey = iconKey
            };
        }

        /// <summary>主搜索入口行（整串就是别名时）：排布当前窗口。</summary>
        public static AppEntry BuildEntryRow()
        {
            return Row(BrowseId, "排布当前窗口", "左半 / 右半 / 最大化 / 居中 / 恢复", "", "Icon.WinMax");
        }

        // ---- 目标窗口信息 ----

        /// <summary>
        /// 排布目标解析（2026-12-01 验收反馈）：呼出前前台就是 PyTools 自己的窗口时
        /// （焦点恢复残留等），回退到 Z 序上最近的一个非 PyTools 窗口——排布不该作用到自己头上。
        /// 回退找不到候选时原样返回（信息行亮「(未知)」，动作按窗口已关闭口径拦截）。
        /// </summary>
        public static IntPtr ResolveTarget(IntPtr foreground)
        {
            if (NativeMethods.IsWindow(foreground) && !IsOwnWindow(foreground)) return foreground;
            var candidate = MostRecentForeignWindow();
            return candidate != IntPtr.Zero ? candidate : foreground;
        }

        private static bool IsOwnWindow(IntPtr hwnd)
        {
            uint pid;
            NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
            return pid == OwnPid;
        }

        private static uint OwnPid
        {
            get { return (uint)System.Diagnostics.Process.GetCurrentProcess().Id; }
        }

        /// <summary>Z 序自顶向下找最近的非本进程窗口：可见、未 cloak、非工具窗、有标题。</summary>
        private static IntPtr MostRecentForeignWindow()
        {
            IntPtr found = IntPtr.Zero;
            NativeMethods.EnumWindows(delegate(IntPtr hwnd, IntPtr lparam)
            {
                if (found != IntPtr.Zero) return true;
                if (!NativeMethods.IsWindowVisible(hwnd)) return true;
                if (IsOwnWindow(hwnd)) return true;
                if ((NativeMethods.GetWindowLong(hwnd, NativeMethods.GWLEXStyle) & NativeMethods.WSEXToolWindow) != 0) return true;
                int cloaked;
                if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DwmwaCloaked, out cloaked, 4) == 0 && cloaked != 0) return true;
                var sb = new StringBuilder(64);
                NativeMethods.GetWindowText(hwnd, sb, 64);
                if (sb.ToString().Trim().Length == 0) return true;
                found = hwnd;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        /// <summary>目标窗口标题（呼出前焦点窗口）。窗口已关闭返回空串（信息行显示「(已关闭)」）。</summary>
        public static string TargetTitle(IntPtr hwnd)
        {
            if (!NativeMethods.IsWindow(hwnd)) return "";
            var sb = new StringBuilder(256);
            NativeMethods.GetWindowText(hwnd, sb, 256);
            return sb.ToString().Trim();
        }

        // ---- 执行前检查（壳还开着，失败能 toast 留在原地）----

        /// <summary>返回 null = 可执行；非空 = 拒绝原因（toast 文案）。</summary>
        public static string Precheck(string actionId, IntPtr hwnd)
        {
            if (!NativeMethods.IsWindow(hwnd)) return "目标窗口已关闭";
            if (IsElevatedWindow(hwnd)) return "窗口以管理员权限运行，无法排布";
            if (actionId == IdRestore && !HasSnapshot(hwnd)) return "没有可恢复的记录";
            NativeMethods.NativeRect frame;
            if (!TryFrameBounds(hwnd, out frame)) return "无法读取窗口几何";
            var mon = MonitorOf(hwnd);
            if (CoversMonitor(frame, mon)) return "全屏窗口暂不支持排布";
            return null;
        }

        // ---- 执行（壳隐藏后调用；失败落日志——toast 已不可见）----

        /// <summary>返回 null = 成功；非空 = 失败原因（进日志）。</summary>
        public static string Execute(string actionId, IntPtr hwnd)
        {
            try
            {
                if (!NativeMethods.IsWindow(hwnd)) return "目标窗口已关闭";

                // 最小化 / 系统最大化：先还原成普通态再动几何（否则落位会被顶回）
                if (NativeMethods.IsIconic(hwnd)) NativeMethods.ShowWindow(hwnd, NativeMethods.SwRestore);
                else if (NativeMethods.IsZoomed(hwnd)) NativeMethods.ShowWindow(hwnd, NativeMethods.SwRestore);

                NativeMethods.NativeRect frame;
                if (!TryFrameBounds(hwnd, out frame)) return "无法读取窗口几何";
                var mon = MonitorOf(hwnd);
                if (CoversMonitor(frame, mon)) return "全屏窗口暂不支持排布";

                NativeMethods.NativeRect winRect;
                if (!NativeMethods.GetWindowRect(hwnd, out winRect)) return "无法读取窗口矩形";
                // DWM 可见边界 → 含不可见边的窗口矩形的偏移（SetWindowPos 坐标系是后者）
                var offL = frame.Left - winRect.Left;
                var offT = frame.Top - winRect.Top;
                var offR = winRect.Right - frame.Right;
                var offB = winRect.Bottom - frame.Bottom;

                NativeMethods.NativeRect target;
                if (actionId == IdRestore)
                {
                    if (!TrySwapSnapshot(hwnd, frame, out target)) return "没有可恢复的记录";
                }
                else
                {
                    // 首次排布动作前存快照；已有快照不覆盖（P0 一层：恢复回「最初动手前」）
                    if (!HasSnapshot(hwnd)) StoreSnapshot(hwnd, frame);
                    if (actionId == IdLeft) target = Half(mon.RcWork, false);
                    else if (actionId == IdRight) target = Half(mon.RcWork, true);
                    else if (actionId == IdMax) target = mon.RcWork;
                    else if (actionId == IdCenter)
                    {
                        // 居中：可见尺寸不变，中心点对齐工作区中心（不走通用 Down 路径）
                        var w = frame.Right - frame.Left;
                        var h = frame.Bottom - frame.Top;
                        var x = mon.RcWork.Left + (mon.RcWork.Right - mon.RcWork.Left - w) / 2;
                        var y = mon.RcWork.Top + (mon.RcWork.Bottom - mon.RcWork.Top - h) / 2;
                        var okC = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero,
                            x - offL, y - offT, w + offL + offR, h + offT + offB,
                            NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
                        Logger.Info("win arrange center hwnd=0x" + hwnd.ToString("X") + " ok=" + okC);
                        return okC ? null : "SetWindowPos 被拒绝（可能为提权窗口）";
                    }
                    else return "未知动作：" + actionId;
                }

                // 通用落位：可见目标矩形 → 反向补偿不可见边
                var w2 = target.Right - target.Left;
                var h2 = target.Bottom - target.Top;
                var ok2 = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero,
                    target.Left - offL, target.Top - offT, w2 + offL + offR, h2 + offT + offB,
                    NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
                Logger.Info("win arrange " + actionId + " hwnd=0x" + hwnd.ToString("X") + " ok=" + ok2);
                return ok2 ? null : "SetWindowPos 被拒绝（可能为提权窗口）";
            }
            catch (Exception ex)
            {
                return "排布异常：" + ex.Message;
            }
        }

        /// <summary>目标窗口进程是否提权（UIPI 预检）。打不开进程按提权处理（保守：宁可拦下）。</summary>
        private static bool IsElevatedWindow(IntPtr hwnd)
        {
            uint pid;
            NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0) return true;
            var proc = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, pid);
            if (proc == IntPtr.Zero) return true;
            var elevated = true;
            try
            {
                IntPtr token;
                if (NativeMethods.OpenProcessToken(proc, 0x0008 /* TOKEN_QUERY */, out token))
                {
                    try
                    {
                        uint info, retLen;
                        if (NativeMethods.GetTokenInformation(token, NativeMethods.TokenElevation,
                            out info, 4, out retLen))
                            elevated = info != 0;
                    }
                    finally { NativeMethods.CloseHandle(token); }
                }
            }
            finally { NativeMethods.CloseHandle(proc); }
            return elevated;
        }

        private static bool TryFrameBounds(IntPtr hwnd, out NativeMethods.NativeRect frame)
        {
            if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DwmwaExtendedFrameBounds,
                out frame, Marshal.SizeOf(typeof(NativeMethods.NativeRect))) == 0) return true;
            return NativeMethods.GetWindowRect(hwnd, out frame); // DWM 缺席兜底（理论到不了）
        }

        private static NativeMethods.MonitorInfo MonitorOf(IntPtr hwnd)
        {
            var hmon = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);
            var mi = new NativeMethods.MonitorInfo();
            mi.CbSize = Marshal.SizeOf(typeof(NativeMethods.MonitorInfo));
            NativeMethods.GetMonitorInfo(hmon, ref mi);
            return mi;
        }

        /// <summary>窗口可见边界是否盖满整块显示器（全屏独占/无边框全屏判定，用整屏而非工作区）。</summary>
        private static bool CoversMonitor(NativeMethods.NativeRect frame, NativeMethods.MonitorInfo mon)
        {
            return frame.Left <= mon.RcMonitor.Left && frame.Top <= mon.RcMonitor.Top &&
                   frame.Right >= mon.RcMonitor.Right && frame.Bottom >= mon.RcMonitor.Bottom;
        }

        /// <summary>
        /// 窗口是否已铺满所在屏工作区（系统最大化，或我们排布后的「最大化」态）。
        /// 此时「居中」是空操作——行灰置（2026-12-01 验收反馈）。窗口读不到按可居中处理。
        /// </summary>
        private static bool FillsWorkArea(IntPtr hwnd)
        {
            if (!NativeMethods.IsWindow(hwnd)) return false;
            if (NativeMethods.IsZoomed(hwnd)) return true;
            NativeMethods.NativeRect frame;
            if (!TryFrameBounds(hwnd, out frame)) return false;
            var mon = MonitorOf(hwnd);
            const int tol = 8; // 物理像素容差：贴满即视为铺满
            return Math.Abs(frame.Left - mon.RcWork.Left) <= tol && Math.Abs(frame.Top - mon.RcWork.Top) <= tol &&
                   Math.Abs(frame.Right - mon.RcWork.Right) <= tol && Math.Abs(frame.Bottom - mon.RcWork.Bottom) <= tol;
        }

        /// <summary>工作区半幅。right=false 左半（宽取整除），right=true 右半（余数归右半，不留缝）。</summary>
        private static NativeMethods.NativeRect Half(NativeMethods.NativeRect work, bool right)
        {
            var halfW = (work.Right - work.Left) / 2;
            if (right)
                return new NativeMethods.NativeRect { Left = work.Left + halfW, Top = work.Top, Right = work.Right, Bottom = work.Bottom };
            return new NativeMethods.NativeRect { Left = work.Left, Top = work.Top, Right = work.Left + halfW, Bottom = work.Bottom };
        }
    }
}
