using System;
using System.Runtime.InteropServices;
using System.Text;
using PyTools.Core;

namespace PyTools.Native
{
    /// <summary>
    /// 资源管理器「当前目录快搜」触发键捕获（2026-11-30）。
    ///
    /// 用 WH_KEYBOARD_LL 低层钩子而不是 RegisterHotKey：裸 <c>/</c> 注册成全局热键会抢走所有程序里的斜杠，
    /// 低层钩子能按「前台窗口 + 焦点控件」精确裁剪，只吞资源管理器文件列表里的那一下，其余一律放行。
    ///
    /// 约束：回调里只做判断，绝不碰 IO / COM。低层钩子回调超时会被系统直接摘掉（表现为全局键盘失灵），
    /// 读路径、枚举目录这类活必须由订阅者异步处理。
    /// </summary>
    internal sealed class ExplorerSlashHook : IDisposable
    {
        private const int WhKeyboardLl = 13;
        private const int WmKeyDown = 0x0100;

        /// <summary>VK_OEM_2：'/' 与 '?' 共用的物理键（按 vkCode 判断，不受中文输入法状态影响）。</summary>
        private const uint VkOem2 = 0xBF;

        private const int VkShift = 0x10;
        private const int VkControl = 0x11;
        private const int VkMenu = 0x12;   // Alt
        private const int VkLWin = 0x5B;
        private const int VkRWin = 0x5C;

        /// <summary>资源管理器主窗口类名。</summary>
        internal const string ExplorerWindowClass = "CabinetWClass";

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdLlHookStruct
        {
            public uint VkCode;
            public uint ScanCode;
            public uint Flags;
            public uint Time;
            public UIntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            public int cbSize;
            public int flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public NativeMethods.NativeRect rcCaret;
        }

        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);

        [DllImport("user32.dll")]
        private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo lpgui);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        // 委托必须存字段：钩子是非托管侧持有的函数指针，委托被 GC 回收后回调即崩进程
        private HookProc _proc;
        private IntPtr _hook = IntPtr.Zero;

        /// <summary>命中「资源管理器 + 裸 /」时触发。在钩子回调线程（= 安装线程）内同步调用，订阅者必须立即返回。</summary>
        public event Action Triggered;

        public bool Installed { get { return _hook != IntPtr.Zero; } }

        public bool Install()
        {
            if (_hook != IntPtr.Zero) return true;
            _proc = Callback; // 先落字段再挂钩，避免中途被回收
            _hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(null), 0);
            if (_hook == IntPtr.Zero)
            {
                Logger.Error("explorer slash hook install failed, win32=" + Marshal.GetLastWin32Error());
                _proc = null;
                return false;
            }
            Logger.Info("explorer slash hook installed");
            return true;
        }

        public void Dispose()
        {
            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
                Logger.Info("explorer slash hook removed");
            }
            _proc = null;
        }

        private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && wParam == new IntPtr(WmKeyDown))
            {
                var kb = (KbdLlHookStruct)Marshal.PtrToStructure(lParam, typeof(KbdLlHookStruct));
                if (kb.VkCode == VkOem2)
                {
                    IntPtr fg = NativeMethods.GetForegroundWindow();
                    string fgClass = ClassOf(fg);
                    string focusClass = FocusClassOf(fg);
                    if (ShouldTrigger(kb.VkCode,
                            Down(VkControl), Down(VkMenu), Down(VkLWin) || Down(VkRWin), Down(VkShift),
                            fgClass, focusClass))
                    {
                        var handler = Triggered;
                        if (handler != null)
                        {
                            try { handler(); }
                            catch (Exception ex) { Logger.Error("explorer slash handler failed: " + ex.Message); }
                        }
                        return new IntPtr(1); // 吞键：不让 / 落到资源管理器的「键入查找」
                    }
                }
            }
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        private static bool Down(int vk)
        {
            return (GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        private static string ClassOf(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return "";
            var sb = new StringBuilder(64);
            GetClassName(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        /// <summary>前台线程当前焦点控件的类名；取不到返回空串。</summary>
        private static string FocusClassOf(IntPtr fg)
        {
            uint tid = GetWindowThreadProcessId(fg, IntPtr.Zero);
            if (tid == 0) return "";
            var info = new GuiThreadInfo();
            info.cbSize = Marshal.SizeOf(typeof(GuiThreadInfo));
            if (!GetGUIThreadInfo(tid, ref info) || info.hwndFocus == IntPtr.Zero) return "";
            return ClassOf(info.hwndFocus);
        }

        /// <summary>
        /// 纯函数：这一次按键是否应当被本功能接管（供自测，与 Callback 判定同口径）。
        /// 条件——物理 / 键、无 Ctrl/Alt/Win/Shift（Shift+/ 是 '?'，放行）、前台为资源管理器、
        /// 焦点不在地址栏/搜索框（否则用户是在输路径，不能抢）。
        /// </summary>
        internal static bool ShouldTrigger(uint vkCode, bool ctrl, bool alt, bool win, bool shift,
            string foregroundClass, string focusClass)
        {
            if (vkCode != VkOem2) return false;
            if (ctrl || alt || win || shift) return false;
            if (!string.Equals(foregroundClass, ExplorerWindowClass, StringComparison.Ordinal)) return false;
            return !IsTextInputClass(focusClass);
        }

        /// <summary>纯函数：控件类名是否文本输入（地址栏、搜索框，以及它们的 ComboBox 外壳）。</summary>
        internal static bool IsTextInputClass(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return false;
            if (cls == "Edit" || cls == "ComboBox" || cls == "ComboBoxEx32") return true;
            // RichEdit20W / RICHEDIT50W 等
            return cls.IndexOf("Edit", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
