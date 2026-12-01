using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using PyTools.Core;
using PyTools.Native;
using PyTools.Views;

namespace PyTools.Windows
{
    /// <summary>
    /// 资源管理器「当前目录快搜」独立窗口（2026-11-30）。
    ///
    /// 与主呼出窗的区别：不共享呼出壳、不记忆位置——它永远贴着鼠标所在屏的工作区右下角，
    /// 高度随结果列表增长而「向上」长（底边锚定），这样列表变长时窗口不会往屏幕下方溢出。
    /// 全部坐标用 DIP（与 WPF 的 Left/Top/Width/Height 同口径），工作区通过 ScreenLayout 按屏换算。
    ///
    /// 生命周期（2026-11-30 用户反馈后定稿）——三种情况都必须收起：
    /// ① 资源管理器失焦（前台不再是本窗口，来源窗口自然也失去了焦点）；
    /// ② 本窗口失焦（点了别处）；
    /// ③ 焦点在输入框/列表时按 Esc。
    /// ①② 靠「Deactivated 事件 + 前台看门狗」双保险：本窗口是被钩子从后台弹出的，
    /// 若没真正拿到前台，Deactivated 根本不触发，只有轮询前台窗口才判得出来。
    /// </summary>
    public partial class FolderSearchWindow : SummonWindowBase
    {
        /// <summary>窗口距工作区右/下边缘的留白（DIP）。</summary>
        private const double EdgeMargin = 16;
        private const double PreferredWidth = 640;
        private const double MinWindowWidth = 320;
        /// <summary>首次落位用的高度估算（头部 + 阴影边距）；真实高度随后由 AnchorToBottom 修正。</summary>
        private const double EstimatedHeight = 160;
        /// <summary>刚显示的这段时间内的失焦事件忽略掉（焦点转移竞态的假失焦）。</summary>
        private const int DeactivatedGraceMs = 300;
        /// <summary>前台轮询间隔：失焦判定的兜底，越小越跟手，200ms 足够且不浪费。</summary>
        private const int WatchdogIntervalMs = 200;

        private double _bottomAnchor;   // 底边锚点（DIP）：窗口底边固定钉在这里
        private Rect _work;             // 当前工作区（DIP）
        private int _shownAt;
        private IntPtr _hwnd;           // 本窗口句柄（前台比对 / 抢前台用）
        private IntPtr _sourceExplorer; // 触发本次快搜的资源管理器窗口（选目录时在它里面跳转，IntPtr.Zero = 没有来源）
        private readonly DispatcherTimer _watchdog;

        public FolderSearchView View { get { return PART_View; } }

        public FolderSearchWindow()
        {
            InitializeComponent();
            Deactivated += OnDeactivatedWhileShowing;
            EscapePressed += Hide;
            SizeChanged += delegate { AnchorToBottom(); };
            PART_View.ItemActivated += OnItemActivated;
            PART_View.DismissRequested += Hide;
            SourceInitialized += delegate { _hwnd = new WindowInteropHelper(this).Handle; };

            _watchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(WatchdogIntervalMs) };
            _watchdog.Tick += delegate { if (!OwnsForeground()) Hide(); };
        }

        /// <summary>装载目录并显示在右下角。已显示时直接刷新目录并重新贴位。
        /// sourceExplorer：触发快搜的资源管理器窗口句柄，选目录时在它内部跳转（IntPtr.Zero = 无来源，退回新开窗口）。</summary>
        public void ShowForDirectory(string dir, bool pinyinEnabled, IntPtr sourceExplorer)
        {
            _sourceExplorer = sourceExplorer;
            View.Load(dir, pinyinEnabled);

            var work = ScreenLayout.WorkAreaDip(ScreenLayout.CursorScreen());
            if (work.IsEmpty)
                work = new Rect(0, 0, SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);
            _work = work;

            Width = Math.Min(PreferredWidth, Math.Max(MinWindowWidth, work.Width - EdgeMargin * 2));
            MaxHeight = Math.Max(240, work.Height - EdgeMargin * 2);
            _bottomAnchor = work.Bottom - EdgeMargin;

            // 先按估算高度落位：避免 Show 的第一帧出现在屏幕左上再跳过来
            var spot = ScreenLayout.BottomRightInWork(work, Width, EstimatedHeight, EdgeMargin);
            Left = spot.Item1;
            Top = spot.Item2;

            Opacity = 1;
            if (!IsVisible) Show();
            _shownAt = Environment.TickCount;

            AnchorToBottom();   // 按真实高度把底边钉回去
            // 真正把前台抢过来：钩子回调里本进程不在前台，裸 Activate() 会被系统拒绝，
            // 窗口可见但键盘事件仍留在资源管理器 —— Esc / 输入全失效（用户实测反馈）。
            if (Native.Foreground.Force(_hwnd)) Activate();
            View.FocusSearch();
            // 焦点转移存在竞态：下一拍再要一次焦点，确保直接可打字
            Dispatcher.BeginInvoke(new Action(delegate { View.FocusSearch(); }),
                System.Windows.Threading.DispatcherPriority.Input);

            _watchdog.Start();
            Logger.Info("folder search shown: " + dir);
        }

        /// <summary>底边锚定：高度变化时只改 Top，保证底边停在 _bottomAnchor，窗口向上生长。</summary>
        private void AnchorToBottom()
        {
            if (_work.IsEmpty || _bottomAnchor <= 0) return;
            var height = ActualHeight;
            if (height <= 0) return;
            var top = _bottomAnchor - height;
            if (top < _work.Top) top = _work.Top;
            if (Math.Abs(Top - top) > 0.5) Top = top;
        }

        /// <summary>前台是否仍是本窗口（刚显示的宽限期内的结果不算数）。</summary>
        private bool OwnsForeground()
        {
            if (!IsVisible) { _watchdog.Stop(); return true; }
            if (_hwnd == IntPtr.Zero) return true;
            if (Environment.TickCount - _shownAt < DeactivatedGraceMs) return true;
            if (NativeMethods.GetForegroundWindow() == _hwnd) return true;
            Logger.Debug("folder search dismiss: foreground moved away");
            return false;
        }

        private void OnDeactivatedWhileShowing(object sender, EventArgs e)
        {
            if (Environment.TickCount - _shownAt < DeactivatedGraceMs) return;
            Hide();
        }

        /// <summary>
        /// 回车打开选中项（2026-11-30 对齐 Listary）：**目录**优先在触发本次快搜的那个资源管理器窗口里
        /// 原地跳转（不新开窗口）；来源窗口已关 / 已不是资源管理器 / 导航失败时退回新开窗口。
        /// Ctrl+Enter（forceNewWindow）跳过原地跳转，始终新开窗口——想并排看两个目录时的出口。
        /// 文件始终交给默认关联程序。
        /// </summary>
        private void OnItemActivated(string path, bool forceNewWindow)
        {
            var isDirectory = false;
            try { isDirectory = !string.IsNullOrEmpty(path) && System.IO.Directory.Exists(path); } catch { }

            Hide();
            // 先收起再看门：本窗口收起后资源管理器回到前台，此时的导航对用户就是「窗口内容变了」
            if (!forceNewWindow && isDirectory && _sourceExplorer != IntPtr.Zero
                && ShellWindows.TryNavigate(_sourceExplorer, path))
            {
                Logger.Info("folder search navigate in place: " + path);
                return;
            }
            if (forceNewWindow) Logger.Info("folder search open in new window: " + path);
            // 目录走 OpenExplorer（新窗口 + 抢前台）；文件仍交默认关联程序
            if (isDirectory) ShellWindows.OpenExplorer(path, false);
            else ShellWindows.OpenItem(path);
        }
    }
}
