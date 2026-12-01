using System;
using System.Runtime.InteropServices;
using PyTools.Core;

namespace PyTools.Native
{
    /// <summary>
    /// 在指定资源管理器窗口内「原地进入」某个目录，走 shell 自己的导航通道（IShellBrowser::BrowseObject），
    /// 不走 IWebBrowser2::Navigate2（2026-11-30 用户反馈地址栏不对齐后新增）。
    ///
    /// 为什么不用 Navigate2：它是「URL 导航」，explorer 会重建视图；BrowseObject 是 explorer 自己进文件夹
    /// 用的同一个接口，理论上不重建视图（地址栏 / 导航窗格 / 历史都保持原生行为）。
    ///
    /// 拿 IShellBrowser 的链路：ShellWindows 枚举出的窗口对象 → QI IServiceProvider
    /// → QueryService(SID_STopLevelBrowser, IID_IShellBrowser)。任一环节失败返回 false，调用方退回 Navigate2。
    /// 线程要求：STA（WPF UI 线程满足）。
    /// </summary>
    internal static class ShellBrowser
    {
        private const uint SBSP_SAMEBROWSER = 0x0001;
        private const uint SBSP_ABSOLUTE = 0x0000;

        private static readonly Guid IidServiceProvider = new Guid("6D5140C1-7436-11CE-8034-00AA006009FA");
        private static readonly Guid SidTopLevelBrowser = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
        private static readonly Guid IidShellBrowser = new Guid("000214E2-0000-0000-C000-000000000046");

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl,
            uint sfgaoIn, out uint psfgaoOut);

        /// <summary>
        /// 让 shellWindow（ShellWindows 集合里那个 IDispatch 对象）原地导航到 path。
        /// 成功返回 true；拿不到 IShellBrowser / 解析 PIDL 失败 / BrowseObject 失败均返回 false。
        /// </summary>
        public static bool TryBrowse(object shellWindow, string path)
        {
            if (shellWindow == null || string.IsNullOrEmpty(path)) return false;

            IntPtr unknown = IntPtr.Zero;
            IntPtr providerPtr = IntPtr.Zero;
            IntPtr browserPtr = IntPtr.Zero;
            IntPtr pidl = IntPtr.Zero;
            try
            {
                var iidProvider = IidServiceProvider;
                unknown = Marshal.GetIUnknownForObject(shellWindow);
                if (unknown == IntPtr.Zero) return false;
                if (Marshal.QueryInterface(unknown, ref iidProvider, out providerPtr) != 0 || providerPtr == IntPtr.Zero)
                    return false;

                var provider = (IServiceProvider)Marshal.GetObjectForIUnknown(providerPtr);
                var service = SidTopLevelBrowser;
                var iidBrowser = IidShellBrowser;
                if (provider.QueryService(ref service, ref iidBrowser, out browserPtr) != 0 || browserPtr == IntPtr.Zero)
                    return false;

                var browser = (IShellBrowser)Marshal.GetObjectForIUnknown(browserPtr);

                uint attributes;
                if (SHParseDisplayName(path, IntPtr.Zero, out pidl, 0, out attributes) != 0 || pidl == IntPtr.Zero)
                    return false;

                return browser.BrowseObject(pidl, SBSP_SAMEBROWSER | SBSP_ABSOLUTE) == 0;
            }
            catch (Exception ex)
            {
                Logger.Debug("browse in place failed: " + path + " — " + ex.Message);
                return false;
            }
            finally
            {
                if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl);
                if (browserPtr != IntPtr.Zero) Marshal.Release(browserPtr);
                if (providerPtr != IntPtr.Zero) Marshal.Release(providerPtr);
                if (unknown != IntPtr.Zero) Marshal.Release(unknown);
            }
        }

        [ComImport]
        [Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IServiceProvider
        {
            [PreserveSig]
            int QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
        }

        /// <summary>
        /// 方法顺序必须与 shell 的 vtable 严格一致：IUnknown（隐式）+ IOleWindow（2 个）+ IShellBrowser（13 个）。
        /// 只用到 BrowseObject，但前面每个槽位都得声明出来，否则调用会跳到错误地址。
        /// </summary>
        [ComImport]
        [Guid("000214E2-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellBrowser
        {
            // ---- IOleWindow ----
            [PreserveSig]
            int GetWindow(out IntPtr phwnd);

            [PreserveSig]
            int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool fEnterMode);

            // ---- IShellBrowser ----
            [PreserveSig]
            int InsertMenusSB(IntPtr hmenuShared, IntPtr lpMenuWidths);

            [PreserveSig]
            int SetMenuSB(IntPtr hmenuShared, IntPtr holemenuRes, IntPtr hwndActiveObject);

            [PreserveSig]
            int RemoveMenusSB(IntPtr hmenuShared);

            [PreserveSig]
            int SetStatusTextSB([MarshalAs(UnmanagedType.LPWStr)] string pszStatusText);

            [PreserveSig]
            int EnableModelessSB([MarshalAs(UnmanagedType.Bool)] bool fEnable);

            [PreserveSig]
            int TranslateAcceleratorSB(IntPtr pmsg, ushort wID);

            [PreserveSig]
            int BrowseObject(IntPtr pidl, uint wFlags);

            [PreserveSig]
            int GetViewStateStream(uint grfMode, out IntPtr ppStrm);

            [PreserveSig]
            int GetControlWindow(uint id, out IntPtr phwnd);

            [PreserveSig]
            int SendControlMsg(uint id, uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr pret);

            [PreserveSig]
            int QueryActiveShellView(out IntPtr ppshv);

            [PreserveSig]
            int OnViewWindowActive(IntPtr pshv);

            [PreserveSig]
            int SetToolbarItems(IntPtr lpButtons, uint nButtons, uint uFlags);
        }
    }
}
