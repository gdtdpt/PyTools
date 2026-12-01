using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using PyTools.Core;

namespace PyTools.Native
{
    /// <summary>
    /// 资源管理器 Shell 互操作（2026-11-30）：读前台窗口当前目录、按 Shell 关联打开条目。
    ///
    /// 全部走 Type.GetTypeFromProgID + 反射动态调用：零 COM 引用、零第三方依赖，符合本工程约定。
    /// 注意 Shell.Application 的 Windows() 是**方法**，按属性取会抛 DISP_E_MEMBERNOTFOUND。
    ///
    /// 线程要求：COM 调用必须在 STA 线程（WPF UI 线程满足）。调用方不要从线程池直接进这里。
    /// </summary>
    internal static class ShellWindows
    {
        private static readonly BindingFlags GetFlags = BindingFlags.GetProperty;
        private static readonly BindingFlags CallFlags = BindingFlags.InvokeMethod;

        /// <summary>取指定资源管理器窗口的当前目录。失败返回 false（调用方据此放行按键）。</summary>
        public static bool TryGetFolderPath(IntPtr hwnd, out string path)
        {
            path = null;
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                var shell = CreateShell();
                if (shell == null) return false;
                return TryGetFolderPath(shell, hwnd, out path);
            }
            catch (Exception ex)
            {
                Logger.Debug("shell windows path failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>同上，复用已创建的 Shell.Application（轮询里避免反复建 COM 对象）。</summary>
        private static bool TryGetFolderPath(object shell, IntPtr hwnd, out string path)
        {
            path = null;
            if (shell == null || hwnd == IntPtr.Zero) return false;
            try
            {
                var windows = Call(shell, "Windows") as IEnumerable;
                if (windows == null) return false;

                foreach (object window in windows)
                {
                    try
                    {
                        long handle = Convert.ToInt64(Get(window, "HWND"));
                        if (new IntPtr(handle) != hwnd) continue;

                        // Document.Folder.Self.Path —— 某些窗口（如「此电脑」）没有 Folder，
                        // 抛异常属正常情况，跳过继续找。
                        object doc = Get(window, "Document");
                        object folder = Get(doc, "Folder");
                        object self = Get(folder, "Self");
                        var value = Get(self, "Path") as string;
                        if (string.IsNullOrEmpty(value)) return false;
                        path = value;
                        return true;
                    }
                    catch
                    {
                        // 单个窗口不支持 Document（IE 残留窗口等）——忽略
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                Logger.Debug("shell windows path failed: " + ex.Message);
                return false;
            }
        }

        private static object CreateShell()
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            return type == null ? null : Activator.CreateInstance(type);
        }

        /// <summary>用 Shell 关联打开文件或目录。目录会在资源管理器里展开，文件交给默认程序。</summary>
        public static bool OpenItem(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true,
                    Verb = "" // 显式清空：避免继承进程自身的 runas 动词
                };
                Process.Start(psi);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error("shell open failed: " + path + " — " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 让指定资源管理器窗口**在当前窗口内跳转**到目标目录（2026-11-30 用户需求，对齐 Listary：
        /// 快搜里选目录不该再开一个新窗口）。窗口已关闭 / 已不是那个资源管理器窗口时返回 false，
        /// 调用方据此退回「新开窗口」。
        ///
        /// 通道优先级：IShellBrowser::BrowseObject（explorer 自己进文件夹用的通道）
        /// → Navigate2（URL 导航，兜底）。
        /// </summary>
        public static bool TryNavigate(IntPtr hwnd, string path)
        {
            return TryNavigateWith(hwnd, path, null);
        }

        /// <summary>
        /// 按指定策略导航（strategy 为空 = 自动）。诊断用取值：nav2 / browse，
        /// 用于对比不同通道下地址栏与导航窗格的表现（探针截图判定）。
        /// </summary>
        public static bool TryNavigateWith(IntPtr hwnd, string path, string strategy)
        {
            if (hwnd == IntPtr.Zero || string.IsNullOrEmpty(path)) return false;

            try
            {
                var type = Type.GetTypeFromProgID("Shell.Application");
                if (type == null) return false;
                object shell = Activator.CreateInstance(type);

                var windows = Call(shell, "Windows") as IEnumerable;
                if (windows == null) return false;

                foreach (object window in windows)
                {
                    try
                    {
                        long handle = Convert.ToInt64(Get(window, "HWND"));
                        if (new IntPtr(handle) != hwnd) continue;

                        if (string.IsNullOrEmpty(strategy))
                        {
                            // 自动：优先 IShellBrowser::BrowseObject（explorer 自己进文件夹用的通道，
                            // 不重建视图），拿不到再退回 Navigate2（URL 导航，会重建视图）。
                            if (ShellBrowser.TryBrowse(window, path))
                            {
                                Logger.Debug("shell browse in place: " + path);
                                return true;
                            }
                            Call(window, "Navigate2", path);
                            return true;
                        }

                        switch (strategy)
                        {
                            case "nav2":
                                Call(window, "Navigate2", path);
                                return true;
                            case "browse":
                                return ShellBrowser.TryBrowse(window, path);
                            default:
                                return false;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug("shell navigate failed: " + ex.Message);
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                Logger.Debug("shell navigate failed: " + ex.Message);
                return false;
            }
        }

        // ---- 打开并抢前台（2026-12-01 用户反馈「打开的文件资源浏览器出现在底下」）----

        /// <summary>资源管理器顶层窗口类名：Win10 的文件夹窗是 CabinetWClass，老式/独立窗口为 ExploreWClass。</summary>
        private static readonly string[] ExplorerClasses = { "CabinetWClass", "ExploreWClass" };

        /// <summary>轮询找窗口的上限与间隔：explorer 建窗一般 100~400ms 完成。</summary>
        private const int FrontTimeoutMs = 1500;
        private const int FrontPollMs = 80;
        /// <summary>等这么久还没有新窗口，就改判「复用了已开窗口」按路径匹配（/select 常见）。</summary>
        private const int ReuseGuessMs = 400;
        /// <summary>兜底置顶保持时长：够撑到窗口真的浮上来，又不至于被用户看见长时间钉在最上。</summary>
        private const int TopmostBumpMs = 80;
        /// <summary>抢到前台后隔多久复核（见 Holds 注释）。</summary>
        private const int ForegroundRecheckMs = 150;

        /// <summary>
        /// 在资源管理器打开目录（select=true 时选中给定文件）并**尽力把该窗口带到前台**。
        /// 返回 false = 启动失败；找不到窗口只落日志（行为回退到「窗口在底下」，不比原来差）。
        ///
        /// 为什么需要这一步：explorer.exe 是转发型进程——我们 CreateProcess 出来的 explorer.exe
        /// 把请求甩给已在运行的 shell 后立刻退出，真正建窗的那个老进程没有继承本进程的前台授权
        /// （AllowSetForegroundWindow 只对直接子进程有效），它调 SetForegroundWindow 会被系统静默
        /// 拒绝，新窗口只能落在 Z 序底部。双击资源管理器里的文件夹不受影响，因为那时 explorer 自己
        /// 就是前台进程。
        ///
        /// 调用方要求：必须在本进程的呼出壳**真正隐藏之后**再调（见 App.HideSummon 的 afterHide），
        /// 否则 Topmost 的壳还会压在新窗口上面。
        /// </summary>
        public static bool OpenExplorer(string target, bool select)
        {
            if (string.IsNullOrEmpty(target)) return false;
            if (target.IndexOf('"') >= 0) return false; // 路径里不可能有引号：防参数被拼坏

            var before = EnumExplorerWindows();
            var folder = select ? DirectoryOf(target) : target;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = select ? "/select,\"" + target + "\"" : "\"" + target + "\"",
                    UseShellExecute = true
                };
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                Logger.Error("explorer open failed: " + target + " — " + ex.Message);
                return false;
            }

            // 轮询放后台线程：Foreground.Force 内部有 Sleep，不能卡 UI。
            // 必须 STA——「复用已有窗口」的判定要用 Shell.Application 读窗口路径。
            var thread = new Thread(() => BringToFront(before, folder));
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return true;
        }

        /// <summary>轮询找到本次打开的窗口 → 恢复（若最小化）→ 抢前台；抢不到再补一拍 Topmost。</summary>
        private static void BringToFront(List<IntPtr> before, string folder)
        {
            object shell = null;
            try { shell = CreateShell(); }
            catch (Exception ex) { Logger.Debug("explorer front: shell app failed — " + ex.Message); }

            var watch = Stopwatch.StartNew();
            IntPtr hwnd = IntPtr.Zero;
            while (watch.ElapsedMilliseconds < FrontTimeoutMs)
            {
                Thread.Sleep(FrontPollMs);
                hwnd = FirstNewExplorerWindow(before);
                if (hwnd == IntPtr.Zero && watch.ElapsedMilliseconds >= ReuseGuessMs)
                    hwnd = ExplorerWindowFor(shell, folder); // 复用了已开窗口：按路径认领
                if (hwnd != IntPtr.Zero) break;
            }

            if (hwnd == IntPtr.Zero)
            {
                Logger.Debug("explorer front: no window for " + folder + " (" + watch.ElapsedMilliseconds + "ms)");
                return;
            }

            if (NativeMethods.IsIconic(hwnd)) NativeMethods.ShowWindow(hwnd, NativeMethods.SwRestore);
            if (Foreground.Force(hwnd) && Holds(hwnd))
            {
                Logger.Info("explorer front: " + folder + " (" + watch.ElapsedMilliseconds + "ms)");
                return;
            }

            // 兜底：一拍 Topmost 再取消（跨进程版 ForceFrontOnce）——Topmost 的 Z 序不受前台授权限制
            NativeMethods.SetWindowPos(hwnd, NativeMethods.HwndTopmost, 0, 0, 0, 0,
                NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate);
            Thread.Sleep(TopmostBumpMs);
            var forced = Foreground.Force(hwnd);
            NativeMethods.SetWindowPos(hwnd, NativeMethods.HwndNotTopmost, 0, 0, 0, 0,
                NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate);
            Logger.Info("explorer front(topmost): " + folder + " ok=" + forced +
                        " (" + watch.ElapsedMilliseconds + "ms)");
        }

        /// <summary>
        /// 复核前台是否**仍然**是它。Force 内部走 AttachThreadInput，探针实测成功那一瞬之后
        /// （~300ms 处）前台会退回本进程的隐藏窗（解挂时输入队列回滚），所以隔一拍再确认一次，
        /// 跑掉了补一次 Force——否则用户看到的是「explorer 闪一下又没了」。
        /// </summary>
        private static bool Holds(IntPtr hwnd)
        {
            Thread.Sleep(ForegroundRecheckMs);
            if (NativeMethods.GetForegroundWindow() == hwnd) return true;
            Logger.Debug("explorer front: foreground moved away after force, retrying");
            return Foreground.Force(hwnd);
        }

        /// <summary>当前所有资源管理器顶层窗口（快照用；顺序无关）。</summary>
        private static List<IntPtr> EnumExplorerWindows()
        {
            var list = new List<IntPtr>();
            NativeMethods.EnumWindows(delegate(IntPtr hwnd, IntPtr lparam)
            {
                var cls = ClassOf(hwnd);
                foreach (var name in ExplorerClasses)
                {
                    if (!string.Equals(cls, name, StringComparison.Ordinal)) continue;
                    list.Add(hwnd);
                    break;
                }
                return true; // 继续枚举
            }, IntPtr.Zero);
            return list;
        }

        private static IntPtr FirstNewExplorerWindow(List<IntPtr> before)
        {
            foreach (var hwnd in EnumExplorerWindows())
                if (!before.Contains(hwnd)) return hwnd;
            return IntPtr.Zero;
        }

        /// <summary>按「窗口当前目录 == 目标目录」认领已存在的窗口（/select 复用了已开窗口时）。</summary>
        private static IntPtr ExplorerWindowFor(object shell, string folder)
        {
            if (shell == null || string.IsNullOrEmpty(folder)) return IntPtr.Zero;
            foreach (var hwnd in EnumExplorerWindows())
            {
                string current;
                if (TryGetFolderPath(shell, hwnd, out current) && SamePath(current, folder)) return hwnd;
            }
            return IntPtr.Zero;
        }

        private static bool SamePath(string left, string right)
        {
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
            return string.Equals(left.TrimEnd('\\'), right.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }

        private static string ClassOf(IntPtr hwnd)
        {
            var sb = new StringBuilder(64);
            NativeMethods.GetClassName(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string DirectoryOf(string path)
        {
            try { return Path.GetDirectoryName(path) ?? ""; }
            catch { return ""; }
        }

        private static object Get(object obj, string name)
        {
            return obj.GetType().InvokeMember(name, GetFlags, null, obj, null);
        }

        private static object Call(object obj, string name)
        {
            return obj.GetType().InvokeMember(name, CallFlags, null, obj, null);
        }

        private static object Call(object obj, string name, params object[] args)
        {
            return obj.GetType().InvokeMember(name, CallFlags, null, obj, args);
        }
    }
}
