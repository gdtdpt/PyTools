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
        /// <summary>首次落位用的高度估算（头部 + 阴影边距）；真实高度在首次显示后由 `CaptureChromeHeight` 量准。</summary>
        private const double EstimatedHeight = 160;
        /// <summary>刚显示的这段时间内的失焦事件忽略掉（焦点转移竞态的假失焦）。</summary>
        private const int DeactivatedGraceMs = 300;
        /// <summary>前台轮询间隔：失焦判定的兜底，越小越跟手，200ms 足够且不浪费。</summary>
        private const int WatchdogIntervalMs = 200;
        /// <summary>
        /// 呼出时「把窗口裁成空」到「恢复窗口区域」之间的固定时长。不能更短：
        /// WPF 的渲染事件（`Rendering` / `ContentRendered`）都比实际提交到 DWM **早 40~60ms**，
        /// 按事件恢复实测仍会露出旧画面（主搜索壳第十五轮逐帧取证，这里同口径复用）。
        /// </summary>
        private const int RevealDelayMs = 80;

        private double _bottomAnchor;   // 底边锚点（DIP）：窗口底边固定钉在这里
        private Rect _work;             // 当前工作区（DIP）
        private int _shownAt;
        private IntPtr _hwnd;           // 本窗口句柄（前台比对 / 抢前台用）
        private IntPtr _sourceExplorer; // 触发本次快搜的资源管理器窗口（选目录时在它里面跳转，IntPtr.Zero = 没有来源）
        private bool _hiding;           // 正在淡出：watchdog / Deactivated / Esc 可能同时打进来，必须幂等
        private int _hideToken;         // 淡出代号：期间又被呼出时，收尾回调作废
        private double _chromeDip = -1; // 除结果区之外的窗口高（Margin + 边框 + 头部），首次显示时量一次
        private bool _parkedRegion;     // 窗口区域已被裁成空（遮挡 DWM 缓存的上一轮表面）
        private bool _hadHidden;        // 至少隐藏过一次 → DWM 里留下了上一次的表面，呼出时必须遮
        private readonly DispatcherTimer _watchdog;

        public FolderSearchView View { get { return PART_View; } }

        public FolderSearchWindow()
        {
            InitializeComponent();
            Deactivated += OnDeactivatedWhileShowing;
            EscapePressed += OnDismiss;
            PART_View.ItemActivated += OnItemActivated;
            PART_View.DismissRequested += OnDismiss;
            SourceInitialized += delegate { _hwnd = new WindowInteropHelper(this).Handle; };

            _watchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(WatchdogIntervalMs) };
            _watchdog.Tick += delegate { if (!OwnsForeground()) OnDismiss(); };

            // 诊断：输入框是否真的钉住了（只在 --debug 下挂，平时零开销）
            if (Logger.DebugEnabled) PART_View.LayoutUpdated += OnTraceHeaderOffset;
        }

        private double _traceLastOffset;    // 上一次记录的头部偏移
        private bool _traceSeeded;

        /// <summary>
        /// 每次布局后记录「头部底边相对窗口底边的偏移」，只在变化超过 0.3 DIP 时落一行。
        /// 这是判断「输入框是否随列表变化弹跳」的硬证据（不是看截图猜）。
        /// 2026-12-08 第 21 轮起窗口尺寸恒定，正常的窗口内偏移恒为 −1.0（根 Border 下边框）。
        /// </summary>
        private void OnTraceHeaderOffset(object sender, EventArgs e)
        {
            if (!IsVisible || _chromeDip <= 0) return;
            var offset = PART_View.HeaderBottomOffset();
            if (!_traceSeeded || Math.Abs(offset - _traceLastOffset) > 0.3)
            {
                _traceSeeded = true;
                _traceLastOffset = offset;
                Logger.Debug(string.Format("fs header offset={0:0.0} body={1:0.0} win={2:0.0}",
                    offset, PART_View.BodyHeight, Height));
            }
        }

        /// <summary>装载目录并显示在右下角。已显示时直接刷新目录并重新贴位。
        /// sourceExplorer：触发快搜的资源管理器窗口句柄，选目录时在它内部跳转（IntPtr.Zero = 无来源，退回新开窗口）。</summary>
        public void ShowForDirectory(string dir, bool pinyinEnabled, IntPtr sourceExplorer)
        {
            _sourceExplorer = sourceExplorer;

            var work = ScreenLayout.WorkAreaDip(ScreenLayout.CursorScreen());
            if (work.IsEmpty)
                work = new Rect(0, 0, SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);
            _work = work;

            Width = Math.Min(PreferredWidth, Math.Max(MinWindowWidth, work.Width - EdgeMargin * 2));
            MaxHeight = Math.Max(240, work.Height - EdgeMargin * 2);
            _bottomAnchor = work.Bottom - EdgeMargin;

            // 先按估算高度落位：避免 Show 的第一帧出现在屏幕左上再跳过来。
            // 已经显示时（弹窗还亮着又按了一次 `/`）不要重设位置 —— 那会让可见窗口先跳一下再被
            // `ApplyWindowSize` 拉回底边。
            var firstShow = !IsVisible;
            if (firstShow)
            {
                var spot = ScreenLayout.BottomRightInWork(work, Width, EstimatedHeight, EdgeMargin);
                Left = spot.Item1;
                Top = spot.Item2;
            }

            View.Load(dir, pinyinEnabled);

            _hiding = false;
            _hideToken++;   // 作废进行中的淡出收尾（淡出途中又按了一次 /）
            if (firstShow)
            {
                // 🔴 0.01 而不是 0：WPF 在 `Opacity == 0` 时**跳过整帧提交**，窗口内容就一直停在
                // DWM 缓存的那张旧表面上（上一轮的查询词 + 结果列表）。0.01 照常渲染、上屏等于不可见，
                // 却能把一张新表面交给 DWM 盖掉旧缓存（主搜索壳第十五轮实证，这里同口径）。
                Opacity = 0.01;
                // 隐藏过一次 → DWM 里存着上一轮那张不透明的画面，`Show()` 到 WPF 提交首帧之间有
                // 几十毫秒会先把它亮出来（用户 2026-12-08 报「切回来按 / 还是会有上一轮的列表残留闪一下」）。
                // 呼出瞬间把窗口区域裁成空：窗口仍在屏内、照常按帧渲染，只是画不出来，用户看不到这段空白期。
                if (_hadHidden) ParkRegion();
                Show();
            }
            _shownAt = Environment.TickCount;

            // 窗口最终尺寸 = 头部 + 结果区上限，**呼出时定一次，之后过滤期间不再改**。
            // 🔴 每次改尺寸都会重建整块分层 surface（实测 15~55ms），那段时间画面还是旧表面，
            // 底边锚定的内容看起来就在窗口里上下滑（2026-12-08 第 21 轮用户反馈）。
            UpdateLayout();
            if (_chromeDip <= 0) CaptureChromeHeight();
            else ApplyWindowSize();

            // 真正把前台抢过来：钩子回调里本进程不在前台，裸 Activate() 会被系统拒绝，
            // 窗口可见但键盘事件仍留在资源管理器 —— Esc / 输入全失效（用户实测反馈）。
            if (Native.Foreground.Force(_hwnd)) Activate();
            View.FocusSearch();
            // 焦点转移存在竞态：下一拍再要一次焦点，确保直接可打字
            Dispatcher.BeginInvoke(new Action(delegate { View.FocusSearch(); }),
                System.Windows.Threading.DispatcherPriority.Input);

            // 淡出途中被重新呼出时也从当前透明度续补，不要先归零
            if (firstShow || Opacity < 1) FadeInAfterReveal(MotionFx.Ms("Motion.SummonMs"));
            else { UnparkRegion(); Opacity = 1; }

            _watchdog.Start();
            // 记下这次是哪种路径：窗口本来是隐藏的（first=True，DWM 里有旧表面）
            // 还是淡出没走完就被重新呼出（first=False，窗口一直可见）。用户再报残留时先看这一行。
            Logger.Info(string.Format("folder search shown: {0} first={1} hadHidden={2} opacity={3:0.00} body={4:0.0}",
                dir, firstShow, _hadHidden, Opacity, PART_View.BodyHeight));
        }

        /// <summary>用户主动收起（Esc / 点别处 / 资源管理器失焦）：淡出后再隐藏。</summary>
        private void OnDismiss()
        {
            HideAnimated(true);
        }

        /// <summary>
        /// 收起。animate=false 用于回车打开条目 —— 立即消失再去导航，不能让人等 100ms 淡出。
        /// <para>
        /// 隐藏后 Opacity 保持 0，但**这不足以清掉 DWM 的缓存表面**：WPF 在 `Opacity == 0` 时跳过整帧提交，
        /// 缓存里留下的还是隐藏前那张不透明的画面（instant 收起尤其明显）。所以下次呼出必须
        /// 先用 `ParkRegion` 把窗口区域裁空兜住那几十毫秒（见 `ShowForDirectory`）。
        /// </para>
        /// </summary>
        private void HideAnimated(bool animate)
        {
            if (!IsVisible || _hiding) return;
            _hiding = true;
            _watchdog.Stop();

            var token = ++_hideToken;
            var ms = animate ? MotionFx.Ms("Motion.HideMs") : 0;
            MotionFx.FadeThen(this, 0, ms, delegate
            {
                if (token != _hideToken) return; // 淡出期间又被呼出：交给 ShowForDirectory 接管
                // 呼出遮挡还没解除就收起（80ms 内按了 Esc）：别把空区域留到下次呼出，那时窗口会整个不可见
                UnparkRegion();
                Hide();
                _hadHidden = true; // DWM 从此记住了这张表面
                _hiding = false;
            });
        }

        /// <summary>
        /// 呼出瞬间把窗口区域裁成空（什么都不画），首帧渲染完再恢复。
        /// <para>
        /// `Show()` 到 WPF 提交首帧之间有几十毫秒，这期间屏幕上由 DWM 决定 —— 隐藏过的窗口
        /// 会先把上一次缓存的那张表面亮出来（上一轮的查询词 + 结果列表）。把窗口挪到屏幕外也能遮住，
        /// 但实测屏外渲染会被节流到 150ms 一帧；裁成空区域窗口仍在屏内，WPF 照常按帧渲染，
        /// 用户却看不到任何东西。这是主搜索壳第十五轮验证过的同一条路径（`App.ParkRegion`），
        /// 快搜窗此前从未做过。
        /// </para>
        /// </summary>
        private void ParkRegion()
        {
            if (_hwnd == IntPtr.Zero || _parkedRegion) return;
            var rgn = NativeMethods.CreateRectRgn(0, 0, 0, 0);
            if (rgn == IntPtr.Zero) return;
            if (NativeMethods.SetWindowRgn(_hwnd, rgn, true) == 0) NativeMethods.DeleteObject(rgn); // 失败时区域没被接管
            else _parkedRegion = true;
        }

        private void UnparkRegion()
        {
            if (!_parkedRegion) return;
            _parkedRegion = false;
            if (_hwnd != IntPtr.Zero) NativeMethods.SetWindowRgn(_hwnd, IntPtr.Zero, true);
        }

        /// <summary>
        /// 淡入。窗口区域被裁空时先等固定时长（`RevealDelayMs`）再恢复区域，然后才淡入 ——
        /// 恢复得太早会露出旧画面，恢复得太晚则白屏一瞬。
        /// </summary>
        private void FadeInAfterReveal(double ms)
        {
            if (!_parkedRegion) { MotionFx.Fade(this, 1, ms); return; }

            var token = _hideToken;
            var timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(RevealDelayMs)
            };
            timer.Tick += delegate
            {
                timer.Stop();
                // 期间收起 / 又被呼出：这一拍作废（收起那条路径会自己 Unpark，重新呼出会重起定时器）
                if (token != _hideToken || !IsVisible) return;
                UnparkRegion();
                MotionFx.Fade(this, 1, ms);
            };
            timer.Start();
        }

        /// <summary>
        /// 首次显示后量出「除结果区之外的窗口高」，并把窗口从 `SizeToContent` 切成固定尺寸。
        /// </summary>
        private void CaptureChromeHeight()
        {
            UpdateLayout();
            var height = ActualHeight;
            if (height < 40) return; // 布局还没落定，等下次呼出再说（本帧保持原样）

            _chromeDip = height;
            SizeToContent = SizeToContent.Manual;
            ApplyWindowSize();
        }

        /// <summary>
        /// 把窗口一次定到「头部 + 结果区上限」：**呼出时定一次，之后过滤期间不再改尺寸**。
        ///
        /// 🔴 2026-12-08 第 21 轮定稿。之前是每帧一枪 `SetWindowPos` 让窗口跟着结果长/缩，
        /// 但分层窗口（AllowsTransparency）每改一次尺寸都要重建整块 redirection surface，
        /// 实测单次 15~55ms；这段时间窗口已按新尺寸重排、画面上却还是旧表面，
        /// 底边锚定的内容就会在窗口里上下滑一下再归位 —— 用户看到的就是
        /// 「不闪了，但列表高度变化时输入框在上下移动」。
        /// 定死尺寸后，内容变化只是内容层重排，窗口几何一次都不动，根本上没有这个窗口期。
        ///
        /// 内容比窗口矮时多出来的部分是**顶部透明区**（露桌面），不是不透明底色：
        /// 根 Border 是 Bottom 对齐的，只画自己那块。
        /// 本函数只在 `Opacity = 0`（还没淡入）时执行，屏幕上看不到任何过程。
        /// </summary>
        private void ApplyWindowSize()
        {
            if (_work.IsEmpty || _chromeDip <= 0) return;

            // 结果区上限：超出就让列表内部滚动，绝不能把窗口顶出工作区
            var maxBody = _work.Height - EdgeMargin * 2 - _chromeDip;
            PART_View.MaxBodyHeight = Math.Max(120, maxBody);

            var body = Math.Min(PART_View.BodyCeiling, PART_View.MaxBodyHeight);
            var height = _chromeDip + body;
            var top = _bottomAnchor - height;

            // 同尺寸不重复下发（重复呼出 / 换屏时多数情况算出来一样）
            if (Math.Abs(Height - height) > 0.5) Height = height;
            if (Math.Abs(Top - top) > 0.5) Top = top;

            UpdateLayout();
            Logger.Debug(string.Format("folder search chrome={0:0.0} window={1:0.0} maxBody={2:0.0}",
                _chromeDip, height, PART_View.MaxBodyHeight));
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
            OnDismiss();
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

            HideAnimated(false); // 立即消失：回车要马上看到目录切过去，不等淡出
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
