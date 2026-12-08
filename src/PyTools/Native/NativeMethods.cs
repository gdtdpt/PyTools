using System;
using System.Runtime.InteropServices;
using System.Text;

namespace PyTools.Native
{
    internal static class NativeMethods
    {
        public const uint ModAlt = 0x0001;
        public const uint ModControl = 0x0002;
        public const uint ModShift = 0x0004;
        public const uint ModWin = 0x0008;
        public const uint WmHotkey = 0x0312;
        public const byte VkMenu = 0x12;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);

        /// <summary>同上，但按 out 取回 PID（窗口排布的提权检测用；原 IntPtr 重载留给既有调用方）。</summary>
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        /// <summary>窗口是否处于系统最大化态（排布前先还原，否则 SetWindowPos 落位会被最大化几何顶回）。</summary>
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AttachConsole(uint dwProcessId);

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        public const uint AttachParentProcess = 0xFFFFFFFF;

        // ---- 剪贴板监听（M3）----

        public const int WmClipboardUpdate = 0x031D;
        public const int ErrorHotkeyAlreadyRegistered = 1409;
        public const uint ModNoRepeat = 0x4000;

        /// <summary>剪贴板内容变化时向窗口投递 WM_CLIPBOARDUPDATE。窗口须为顶层窗口。</summary>
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AddClipboardFormatListener(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

        public static void TryAttachConsole()
        {
            try { AttachConsole(AttachParentProcess); }
            catch { /* 自测输出尽力而为 */ }
        }

        // ---- 多屏定位（2026-11-09 呼出窗跟随鼠标）----

        [StructLayout(LayoutKind.Sequential)]
        public struct NativePoint { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

        /// <summary>MONITORINFOEX：比 MONITORINFO 多一个显示器设备名（"\\.\DISPLAY1"）。
        /// 设备名是「每屏独立位置记忆」的身份来源（2026-11-13）：只按工作区几何记忆会在
        /// 两块屏工作区宽度不同的机器上互相污染（小屏被搬到偏右）。</summary>
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MonitorInfo
        {
            public int CbSize;
            public NativeRect RcMonitor;
            public NativeRect RcWork;
            public uint DwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string SzDevice; // CCHDEVICENAME
        }

        public const uint MonitorDefaultToNearest = 2;
        public const int SmCxVirtualScreen = 76;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetCursorPos(out NativePoint lpPoint);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        /// <summary>取 MONITORINFOEX（含设备名）。CharSet 必须与结构体的 ByValTStr 一致（Unicode）。</summary>
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        // ---- 物理像素落位（2026-11-10 混合 DPI 定位）----

        public const uint SwpNoSize = 0x0001;
        public const uint SwpNoMove = 0x0002;
        public const uint SwpNoZOrder = 0x0004;
        public const uint SwpNoActivate = 0x0010;
        public const int MdtEffectiveDpi = 0;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

        /// <summary>建空区域用来临时把窗口「裁没了」（呼出时挡掉 DWM 缓存的旧画面，见 App.ParkRegion）。</summary>
        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

        /// <summary>hrgn 传 IntPtr.Zero = 恢复整窗区域。返回值 0 表示失败。</summary>
        [DllImport("user32.dll", SetLastError = true)]
        public static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteObject(IntPtr hObject);

        /// <summary>逐屏有效 DPI。Win8.1+（shcore）；调用方需自行兜底旧系统。</summary>
        [DllImport("shcore.dll")]
        public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        // ---- 顶层窗口枚举 / Z 序（2026-12-01 打开资源管理器后抢前台）----

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        public static readonly IntPtr HwndTopmost = new IntPtr(-1);
        public static readonly IntPtr HwndNotTopmost = new IntPtr(-2);
        public const int SwRestore = 9;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        // ---- 窗口排布（2026-12-01 P0：呼出前焦点窗口的五个排布动作）----

        /// <summary>窗口是否可见（WS_VISIBLE；cloaked 但未隐藏的 UWP 仍会返回 true，需配合 DWMWA_CLOAKED）。</summary>
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        /// <summary>句柄是否仍指向一个存活窗口（排布执行前复查：呼出期间目标可能已被关掉）。</summary>
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        /// <summary>GWL_EXSTYLE 读取：WS_EX_TOOLWINDOW（0x80）过滤用。</summary>
        public const int GWLEXStyle = -20;
        public const uint WSEXToolWindow = 0x00000080;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        // dwmapi：真实边界（避开 GetWindowRect 的不可见阴影边）与 cloak 状态
        public const int DwmwaExtendedFrameBounds = 9;
        public const int DwmwaCloaked = 14;

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out NativeRect pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int pvAttribute, int cbAttribute);

        // 提权检测（UIPI 预检，2026-12-01）：OpenProcess 用 QUERY_LIMITED 对提权进程也放行，
        // 拿 token 查 TokenElevation——被 UIPI 拒绝的排布提前拦下，壳不用藏起来再失败。
        public const uint ProcessQueryLimitedInformation = 0x1000;
        public const int TokenElevation = 20;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        // 进程可执行名（窗口排布信息行：先亮应用再亮窗口标题，2026-12-01）。
        // QUERY_LIMITED 对提权进程也放行，名字读得到（提权检测同款权限面）。
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, out uint tokenInformation, uint tokenInformationLength, out uint returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);
    }
}
