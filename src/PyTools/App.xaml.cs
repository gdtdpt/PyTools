using System;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Threading;
using PyTools.Core;
using PyTools.Native;
using PyTools.Tray;
using PyTools.Views;
using PyTools.Windows;

namespace PyTools
{
    public partial class App : Application
    {
        private const int HotkeyIdMain = 0x0001;
        private const int HotkeyIdClipboard = 0x0002; // M3 接管剪贴板直呼

        private static readonly IntPtr HwndMessage = new IntPtr(-3);

        private AppConfig _config;
        private SingleInstance _single;
        private TrayController _tray;
        private SummonWindowBase _window;
        private SummonView _view;
        private ClipboardView _clipView;
        private bool _clipFromLauncher;   // 剪贴板视图是否由启动器条目进入（决定 Esc 退回层级）
        private VscProjectView _vscView;
        private FormatView _formatView;
        private EncodeView _encodeView;
        private CronView _cronView;
        private RegexView _regexView;
        private TranslateView _translateView;
        private NamingView _namingView;
        private DiffWindow _diffWindow; // 独立常驻窗口（M4 diff）：不寄居呼出壳，关闭即销毁
        private OcrWindow _ocrWindow;   // 独立常驻窗口（M4 ai-ocr）：与 diff 同族，多窗并存互不干扰
        private ClipboardHistory _clipHistory;
        private ClipboardWatcher _clipWatcher;
        private bool _clipboardRegistered;
        private bool _hiding; // 收起动画进行中，防重复触发
        private ClipRecord _pendingWriteBack; // 收起并恢复焦点后才写回剪贴板
        private AppIndex _index;
        private Favorites _favorites; // 收藏（2.4.0 P0）：collections.json，只存路径索引
        private bool _bubbleNextScan; // 手动重扫后气泡反馈（首扫不气泡）
        private string _debugQuery;   // --debug 配套 --query=<词>：呼出即预填搜索（UI 截图自验用）
        private bool _debugNoSummon;  // 调试分支已自行开窗（如收藏夹配置窗）：不再呼出主搜索窗
        private string _debugDiffLeft;  // --diff-left=<路径>：diff 窗口预载左文件（截图自验用）
        private string _debugDiffRight; // --diff-right=<路径>：diff 窗口预载右文件
        private string _debugOcrImage;  // --ocr-image=<路径>：ocr 窗口预载图片（截图自验用）
        private string _debugClipDump;  // --ocr-clip-dump=<路径>：把剪贴板 PNG 流原始字节落盘（诊断渲染问题用，写完即退）
        private string _bootAddApp;   // 冷启动 --add-app=<路径>：静默驻留，不呼出窗口
        private IntPtr _hotkeyHwnd = IntPtr.Zero;
        private HwndSource _hotkeySource;
        private bool _capturedForeground; // 呼出前已记录前台
        private bool _skipFocusRestoreOnce; // 下一次藏窗不恢复前台焦点（独立窗口接管焦点时用）
        private bool _instantHideOnce;      // 正在把前台转交给独立窗口：期间任何收起都直切（见 HandOffForeground）
        private Action _afterHide;          // 壳真正隐藏后要执行的动作（打开独立窗口用，一次性）
        private IntPtr _capturedTarget = IntPtr.Zero;
        private SynchronizationContext _uiContext;

        // ---- 资源管理器当前目录快搜（2026-11-30）----
        private ExplorerSlashHook _folderSearchHook;     // 低层键盘钩子：资源管理器里裸 / 触发
        private FolderSearchWindow _folderSearchWindow;  // 独立快搜窗（右下角，不占主呼出壳）

        // ---- 工具固定尺寸模式（M4，cron 首用；参照 v1 window-manager 的 setToolWindow/resetToolWindow）----
        private bool _toolSizeMode;        // 当前处于工具固定尺寸模式
        private Rect _toolRestoreBounds;   // 进入模式前的窗口 bounds（还原点）
        private static readonly DependencyProperty[] BoundsProps =
            { Window.LeftProperty, Window.TopProperty, Window.WidthProperty, Window.HeightProperty };

        public static string AppDirectory
        {
            get
            {
                // exe 旁（部署形态与开发形态一致），v1 的双模式不再保留
                return Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            }
        }

        /// <summary>
        /// 崩溃取证（2026-12-03 用户反馈「非首次呼出后进入列表功能有机率直接崩掉」）：
        /// 此前 WPF 的 Dispatcher 异常与后台线程异常都没人接，CLR 直接把进程干掉，
        /// 日志里连一行都没有，只能靠猜。两条链都接上：
        /// ① UI 线程异常 → 完整堆栈（含 InnerException）落日志 + 标记 Handled 继续跑。
        ///    这类异常多发生在渲染/布局回调里，是单次失败；杀掉整个进程对用户更糟（丢托盘、丢热键）。
        /// ② 后台线程异常 → 落日志（CLR 会终止进程，拦不住）。
        /// 日志未初始化时（启动极早期）退化为直接写 exe 旁的 crash.log。
        /// </summary>
        private void InstallCrashHandlers()
        {
            DispatcherUnhandledException += delegate(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs ev)
            {
                DumpCrash("dispatcher", ev.Exception);
                ev.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs ev)
            {
                DumpCrash("appdomain", ev.ExceptionObject as Exception);
            };
        }

        private int _crashCount;

        private void DumpCrash(string source, Exception ex)
        {
            _crashCount++;
            var text = "[" + source + " #" + _crashCount + "] " + (ex == null ? "(非 Exception 对象)" : ex.ToString());
            try { Logger.Error(text); } catch { /* 日志未初始化：走文件兜底 */ }
            try
            {
                File.AppendAllText(Path.Combine(AppDirectory, "crash.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text + Environment.NewLine);
            }
            catch { }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            InstallCrashHandlers(); // 早于任何业务代码：此前崩溃 = 进程静默消失、日志一片空白
            var args = new System.Collections.Generic.List<string>(e.Args);
            var debug = args.Contains("--debug");
            var bench = args.Contains("--bench");
            if (bench) PyTools.Core.SingleInstance.Suffix = ".Bench"; // 诊断实例：不与正式实例抢互斥体
            // 截图自验实例：--probe 让任意调试视图用 .Probe 互斥体，可与用户正在运行的正式实例并存
            if (args.Contains("--probe")) PyTools.Core.SingleInstance.Suffix = ".Probe";
            // 减少动态效果自验（--reduce-motion）：按「系统关闭动画」口径跑，免改系统设置即可验收（动效优化 2026-12-02）
            if (args.Contains("--reduce-motion")) PyTools.Core.MotionFx.ForceReduceMotion = true;
            // 快搜自验实例：--folder-search[=<目录>] 直接弹出快搜窗（不依赖资源管理器前台），独立互斥体
            var folderSearchArg = args.Find(a => a.StartsWith("--folder-search", StringComparison.Ordinal));
            if (folderSearchArg != null) PyTools.Core.SingleInstance.Suffix = ".FolderSearch";
            // 导航通道探针（--nav-test=）独立互斥体，可与正式实例并存
            if (args.Find(a => a.StartsWith("--nav-test=", StringComparison.Ordinal)) != null)
                PyTools.Core.SingleInstance.Suffix = ".NavTest";
            // 资源管理器「打开并抢前台」探针（--explorer-test=）独立互斥体
            if (args.Find(a => a.StartsWith("--explorer-test=", StringComparison.Ordinal)) != null)
                PyTools.Core.SingleInstance.Suffix = ".ExplorerTest";
            foreach (var arg in args)
            {
                if (arg.StartsWith("--query=", StringComparison.Ordinal))
                {
                    _debugQuery = arg.Substring("--query=".Length);
                }
                else if (arg.StartsWith("--diff-left=", StringComparison.Ordinal))
                {
                    _debugDiffLeft = arg.Substring("--diff-left=".Length);
                }
                else if (arg.StartsWith("--diff-right=", StringComparison.Ordinal))
                {
                    _debugDiffRight = arg.Substring("--diff-right=".Length);
                }
                else if (arg.StartsWith("--ocr-image=", StringComparison.Ordinal))
                {
                    _debugOcrImage = arg.Substring("--ocr-image=".Length);
                }
                else if (arg.StartsWith("--ocr-clip-dump=", StringComparison.Ordinal))
                {
                    _debugClipDump = arg.Substring("--ocr-clip-dump=".Length);
                }
                else if (arg.StartsWith("--naming-text=", StringComparison.Ordinal))
                {
                    _debugQuery = arg.Substring("--naming-text=".Length); // 与 --query= 等价，命名视图专用写法
                }
            }
            _bootAddApp = ExtractAddAppArg(args); // 空串 = 带参数但值无效；null = 未带参数

            if (args.Contains("--selftest"))
            {
                Environment.Exit(SelfTest.Run());
            }

            _single = new SingleInstance();
            if (!_single.TryAcquire())
            {
                Logger.Info("second instance -> signal existing");
                if (_bootAddApp != null) SingleInstance.SignalAddApp(_bootAddApp);
                else SingleInstance.SignalExisting();
                Shutdown();
                return;
            }

            Logger.Init(AppDirectory, debug);
            AiClient.Initialize(AppDirectory); // AI 共享层定位 ai-local.json（exe 旁，部署手工放置）

            // S10 补充：清理 v1 遗留的自启注册表残留（键名随版本漂移，v1 升级后删不到旧键）
            var legacyRuns = PyTools.Core.Startup.CleanupLegacy();
            if (legacyRuns.Count > 0)
                Logger.Info("removed legacy autostart Run entries: " + string.Join(", ", legacyRuns));

            try
            {
                _config = AppConfig.Load(Path.Combine(AppDirectory, "config.json"));
                _favorites = Favorites.Load(Path.Combine(AppDirectory, "collections.json")); // 收藏（2.4.0 P0）
                ReloadWorkflows(); // 工作流清单缓存（搜索入口用；设置关闭后再重载）
                ApplyTheme();
                _uiContext = SynchronizationContext.Current;

                // 启动器索引（M2a）：后台扫描开始，完成后结果上线
                _index = new AppIndex(AppDirectory, _config);
                _index.AppsUpdated += OnAppsUpdated;
                _index.ScanFinished += OnScanFinished;
                _index.RescanAsync();

                _tray = new TrayController();
                _tray.Init();
                _tray.OpenRequested += ToggleSummon;
                _tray.RescanRequested += delegate
                {
                    _bubbleNextScan = true;
                    _index.RescanAsync();
                };
                _tray.ExitRequested += ExitApplication;
                _tray.SettingsRequested += () => OpenSettings(); // 委托订阅：可选参数方法组不兼容 Action
                // 工作流后台执行完成/失败：点托盘气泡唤回运行窗（2026-11-25）
                _tray.BubbleClicked += WorkflowRunWindow.RevealBackgrounded;

                _window = _config.LiteMode ? (SummonWindowBase)new SummonOpaqueWindow() : new SummonWindow();
                _window.Width = _config.BoundsWidth; // 高度交给 SizeToContent（空态仅搜索框）
                _window.DpiChanged += delegate
                {
                    // 跨屏/改缩放导致 DPI 变化：WPF 会按系统建议矩形（比例 = 新旧 DPI 比）重排窗口，
                    // 与我们按目标屏预算好的尺寸冲突 → 下一拍把期望矩形连尺寸一起钉回
                    var h = _window != null ? new WindowInteropHelper(_window).Handle : IntPtr.Zero;
                    if (h != IntPtr.Zero)
                        Dispatcher.BeginInvoke(new Action(delegate { ReapplyPlacedRect(h); }),
                            System.Windows.Threading.DispatcherPriority.Loaded);
                };
                _view = (SummonView)_window.Content;
                _view.Index = _index;
                _view.PageStep = _config.PageStep;
                _view.Config = _config; // 网页搜索开关/引擎表：实时读，设置改动即时生效
                _view.WorkflowProvider = GetWorkflows; // 工作流清单（缓存，设置关闭后重载）
                _view.Favs = _favorites;                // 收藏（2.4.0 P0）
                _view.LaunchRequested += OnLaunchRequested;
                _view.ActionRequested += OnActionRequested;
                // 列表显隐 / 清单切换后的窗口高度补间：视图只管内容，几何仍由 App 动
                _view.ListHeightWillChange += OnSummonListHeightWillChange;
                _view.ListHeightChanged += OnSummonListHeightChanged;

                // 剪贴板历史（M3）：历史数据 + 监听 + 直呼视图。视图与启动器共用同一呼出壳（切 Content），
                // 焦点恢复/动效/位置记忆全部复用，不新建窗口。
                _clipHistory = new ClipboardHistory(AppDirectory) { PrivacyFilter = _config.ClipboardPrivacyFilter };
                _clipView = new ClipboardView { History = _clipHistory, PageStep = _config.PageStep };
                // 壳的 Margin 是阴影呼吸区（DropShadowEffect 画在 Border 之外，不留边距会被窗口边界裁切），
                // 切 Content 时必须沿用同一份边距，否则剪贴板视图的圆角处会出现尖刺伪影。
                if (_view != null) _clipView.Margin = _view.Margin;
                _clipView.SelectRequested += OnClipboardSelectRequested;
                _clipView.ContentHeightChanged += OnClipboardContentHeightChanged;

                // VSCode 最近项目（M4 首项工具）：同样寄居呼出壳（切 Content），不新建窗口
                _vscView = new VscProjectView { PageStep = _config.PageStep };
                if (_view != null) _vscView.Margin = _view.Margin; // 阴影呼吸区，必须与壳一致
                _vscView.CloseRequested += HideSummon;

                // 格式化视图（M4）：首个非列表型工具视图，同样寄居呼出壳。
                // 无内部藏窗路径（Esc 走 App 层路由），不订阅 CloseRequested
                _formatView = new FormatView();
                if (_view != null) _formatView.Margin = _view.Margin;

                // 编码转换视图（M4）：同样寄居呼出壳，无内部藏窗路径（Esc 走 App 层路由）
                _encodeView = new EncodeView { Config = _config };
                if (_view != null) _encodeView.Margin = _view.Margin;

                // Cron 表达式视图（M4）：首个使用「工具固定尺寸模式」的视图（进入时窗口动画放大，见 ApplyToolSizeMode）
                _cronView = new CronView();
                if (_view != null) _cronView.Margin = _view.Margin;

                // 正则测试视图（M4）：工具固定尺寸模式（860×620，比 cron 宽——双栏需要）
                _regexView = new RegexView();
                if (_view != null) _regexView.Margin = _view.Margin;

                // AI 翻译视图（M4 AI 批）：工具固定尺寸模式（900×620，双栏对照）
                _translateView = new TranslateView();
                if (_view != null) _translateView.Margin = _view.Margin;

                // 代码命名视图（M4 AI 批）：工具固定尺寸模式（780×560，单列列表）
                _namingView = new NamingView { PageStep = _config.PageStep };
                if (_view != null) _namingView.Margin = _view.Margin;

                _clipWatcher = new ClipboardWatcher(OnClipboardUpdate);
                if (!_clipWatcher.Start()) Logger.Error("clipboard watcher failed to start");

                _window.Deactivated += (sender, eventArgs) =>
                {
                    // M5 图钉在此挂钩：钉住时不响应失焦
                    // restoreFocus:false —— 失焦意味着用户刚点了别的窗口，那个窗口就是用户想要的焦点。
                    // 恢复「呼出前的前台」会把用户刚点的窗口压到后面（表现为几个窗口来回跳，2026-12-07）。
                    if (!debug) HideSummon(restoreFocus: false);
                };
                _window.EscapePressed += delegate
                {
                    // Esc 分层退出（唯一处理器）：动作面板 → 视图自身层级 → 藏窗。
                    // 工具视图（vsc）由启动器进入，退回启动器空态再按 Esc 才藏窗（M4 定案）。
                    var content = _window.Content;
                    if (ReferenceEquals(content, _view))
                    {
                        if (_view.TryExitActionMode()) return;
                        if (_view.TryExitFavoriteGroup()) return; // 收藏夹条目列表 → 组列表（或普通搜索）（2026-12-01）
                        if (_view.TryExitModeList()) return;     // 收藏 / 工作流清单态 → 普通搜索态（2026-12-01）
                        if (_view.TryExitToolListMode()) return; // 工具列表模式 → 普通搜索态（2026-11-06）
                        if (_view.TryExitSearchMode()) return;   // 引擎前缀态 → 普通搜索态（2026-11-19）
                        HideSummon();
                        return;
                    }
                    if (ReferenceEquals(content, _vscView))
                    {
                        if (_vscView.TryExitActionMode()) return;
                        ShowSummon();
                        return;
                    }
                    if (ReferenceEquals(content, _formatView))
                    {
                        if (_formatView.TryExitActionMode()) return;
                        ShowSummon();
                        return;
                    }
                    if (ReferenceEquals(content, _encodeView))
                    {
                        if (_encodeView.TryExitActionMode()) return;
                        ShowSummon();
                        return;
                    }
                    if (ReferenceEquals(content, _cronView))
                    {
                        if (_cronView.TryExitActionMode()) return;
                        ShowSummon();
                        return;
                    }
                    if (ReferenceEquals(content, _regexView))
                    {
                        if (_regexView.TryExitActionMode()) return;
                        ShowSummon();
                        return;
                    }
                    if (ReferenceEquals(content, _translateView))
                    {
                        if (_translateView.TryExitActionMode()) return;
                        ShowSummon();
                        return;
                    }
                    if (ReferenceEquals(content, _namingView))
                    {
                        if (_namingView.TryExitActionMode()) return;
                        ShowSummon();
                        return;
                    }
                    if (ReferenceEquals(content, _clipView) && _clipFromLauncher)
                    {
                        ShowSummon(); // 启动器进入的剪贴板：Esc 回启动器空态（M3 定案）
                        return;
                    }
                    HideSummon();
                };

                if (!RegisterHotkey(HotkeyIdMain, _config.Hotkey))
                {
                    _tray.ShowBubble("PyTools", "主热键注册失败：" + _config.Hotkey + "，可能已被占用");
                }
                if (_config.ClipboardHotkeyEnabled && !string.IsNullOrEmpty(_config.ClipboardHotkey))
                {
                    int errorCode;
                    if (RegisterHotkey(HotkeyIdClipboard, _config.ClipboardHotkey, out errorCode))
                    {
                        _clipboardRegistered = true;
                    }
                    else
                    {
                        _tray.ShowBubble("PyTools", "剪贴板热键注册失败：" + DescribeHotkeyFailure(_config.ClipboardHotkey, errorCode));
                    }
                }

                _single.ListenShow(_uiContext, ToggleSummon);
                _single.ListenAddApp(_uiContext, HandleAddAppRequest);

                // 资源管理器当前目录快搜：在资源管理器文件列表里按裸 / 触发。
                // 钩子只负责判定与吞键，读路径/枚举/弹窗全部异步，绝不占用钩子回调。
                _folderSearchHook = new ExplorerSlashHook();
                _folderSearchHook.Triggered += OnExplorerSlashCaptured;
                if (!_folderSearchHook.Install()) Logger.Error("folder-search hook install failed");

                // 右键菜单自愈：开关开启但注册表与期望不符（挪目录/旧格式）时幂等重写（v1 repair 语义）
                if (_config.AddAppContextMenu)
                {
                    var repairError = ContextMenuRegistry.Repair();
                    if (repairError != null) Logger.Error("context-menu repair failed: " + repairError);
                }

                Logger.Info("started, liteMode=" + _config.LiteMode + ", debug=" + debug);
                UiLagMonitor.Start(); // 主线程卡顿取样：cron 多次开关后「卡住一段时间」的取证（2026-12-03）

                // 探针：--explorer-test=<路径>[|select] 在资源管理器打开并抢前台（真机核验用）。
                // **故意放在 debug 分支之前**：不建任何窗口 → 本进程就是"不在前台"的后台进程，
                // 与真机上「呼出壳已隐藏、由本进程去开 explorer」的状态一致，才能验证抢前台的成色。
                var explorerTest = ArgValue(args, "--explorer-test=");
                if (!string.IsNullOrEmpty(explorerTest))
                {
                    var selectFile = explorerTest.EndsWith("|select", StringComparison.OrdinalIgnoreCase);
                    var probeTarget = selectFile
                        ? explorerTest.Substring(0, explorerTest.Length - "|select".Length)
                        : explorerTest;
                    var opened = PyTools.Native.ShellWindows.OpenExplorer(probeTarget, selectFile);
                    Logger.Info("explorer-test open=" + opened + " target=" + probeTarget + " select=" + selectFile);
                    System.Threading.Thread.Sleep(2500); // 等 explorer 建窗 + 抢前台落地再退出
                    return;
                }

                if (debug)
                {
                    // 调试模式：启动即显示且禁用失焦隐藏（与 v1 --debug 语义一致）
                    if (_debugClipDump != null)
                    {
                        DumpClipboardForOcr(_debugClipDump); // 诊断：落盘剪贴板字节后直接退出
                        return;
                    }
                    // 探针：--nav-test=<strategy>|<hwnd>|<path> 对比不同导航通道（地址栏/导航窗格表现）
                    var navTest = ArgValue(args, "--nav-test=");
                    if (!string.IsNullOrEmpty(navTest))
                    {
                        var parts = navTest.Split('|');
                        long rawHandle;
                        if (parts.Length >= 3 && long.TryParse(parts[1], out rawHandle))
                        {
                            var ok = PyTools.Native.ShellWindows.TryNavigateWith(
                                new IntPtr(rawHandle), parts[2], parts[0]);
                            Logger.Info("nav-test " + parts[0] + " -> " + ok);
                        }
                        System.Threading.Thread.Sleep(1500); // 等导航落地再退出，探针随后截图
                        return;
                    }
                    if (args.Contains("--clipboard")) ShowClipboard();
                    else if (ArgValue(args, "--fav-window=") != null)
                    {
                        // 收藏夹配置窗自验（--fav-window=<组名>，<new> 为新建）：直接弹窗截图，不经过搜索
                        var favName = ArgValue(args, "--fav-window=");
                        var favGroup = string.Equals(favName, "<new>", StringComparison.OrdinalIgnoreCase)
                            ? null
                            : (_favorites != null ? _favorites.Find(favName) : null);
                        FavoriteWindow.Open(_favorites, favGroup, null);
                        _debugNoSummon = true; // 配置窗自验：不再呼出主搜索窗，否则 Topmost 的壳会盖住它
                    }
                    else if (folderSearchArg != null)
                    {
                        // 快搜窗自验：不要求资源管理器在前台，可直接指定目录与预填查询（无来源窗口 → 选目录退回新开窗口）
                        var dir = ArgValue(args, "--folder-search=");
                        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) dir = AppDirectory;
                        var folderQuery = ArgValue(args, "--folder-query=");
                        _debugNoSummon = true; // 快搜自验：不再呼出主搜索窗，否则会盖在快搜窗上（探针抓到的是主窗）
                        ShowFolderSearch(dir, folderQuery, IntPtr.Zero);

                        // --fs-recall：1.8s 后**自动再呼出一次**（空态），配合「手动切走焦点」即可复现
                        // 「列表有结果 → 切走 → 切回来按 /」整条路径（2026-12-08 第 22 轮）。
                        // 收起故意不在这里做：交给真实失焦去触发，才能连「由后台抢回前台」一起测到。
                        if (args.Contains("--fs-recall"))
                        {
                            var recallDir = dir;
                            var showTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
                            showTimer.Tick += delegate
                            {
                                showTimer.Stop();
                                // 再呼出**不带查询**：真机上切回来按 `/` 就是这个空态，
                                // 而残留表面是上一轮有列表的画面 —— 两者差别明显，肉眼一看便知。
                                ShowFolderSearch(recallDir, null, IntPtr.Zero);
                            };
                            showTimer.Start();
                        }
                    }
                    else if (args.Contains("--vsc")) ShowVsc();
                    else if (args.Contains("--format")) ShowFormat();
                    else if (args.Contains("--encode")) ShowEncode();
                    else if (args.Contains("--cron")) ShowCron();
                    else if (args.Contains("--regex")) ShowRegex();
                    else if (args.Contains("--translate")) ShowTranslate();
                    else if (args.Contains("--naming"))
                    {
                        // --naming-text=<描述> 预填；--naming-demo 直接铺两批示例结果（截图自验，不请求 AI）
                        ShowNaming(delegate
                        {
                            if (_namingView != null) _namingView.DebugPreload(_debugQuery, args.Contains("--naming-demo"));
                        });
                    }
                    else if (args.Contains("--diff"))
                    {
                        // 预载必须挂到开窗回调里：窗口要到壳隐藏后才创建
                        ShowDiff(delegate
                        {
                            if (_diffWindow != null) _diffWindow.DebugPreload(_debugDiffLeft, _debugDiffRight);
                        });
                    }
                    else if (args.Contains("--settings")) OpenSettings(ArgValue(args, "--settings-page=")); // 调试/自验开关：启动即开设置窗口（可选 --settings-page=<tag> 直达分类页）
                    else if (args.Contains("--ocr"))
                    {
                        // --ocr-image=<路径> 预载图片；--ocr-demo 直接填一段示例结果并进缩略态（截图自验用）
                        ShowOcr(delegate
                        {
                            if (_ocrWindow != null)
                                _ocrWindow.DebugPreload(_debugOcrImage, args.Contains("--ocr-demo") ? OcrDemoText : null);
                        });
                    }
                    else if (bench)
                    {
                        // 主搜索键入基准（2026-11-30）：呼出后自动模拟逐键输入，报告落 exe 旁 bench-report.txt 后退出
                        Views.Bench.Enabled = true;
                        ShowSummon();
                        Views.Bench.Run((SummonView)_view, "2.2.0",
                            Path.Combine(AppDirectory, "bench-report.txt"), Shutdown);
                    }
                    else if (!_debugNoSummon) ShowSummon();
                    // 收藏夹组视图自验（--fav-group=<组名>）：必须在 ShowSummon 之后——
                    // 呼出会走 ResetForSummon 清空视图状态；--query= 的值作为组内过滤词
                    var debugFavGroup = ArgValue(args, "--fav-group=");
                    if (debugFavGroup != null && _favorites != null)
                    {
                        var group = _favorites.Find(debugFavGroup);
                        if (group == null) Logger.Error("fav-group not found: " + debugFavGroup);
                        else
                        {
                            Logger.Info("fav-group probe " + group.Name + " items=" + group.Items.Count);
                            _view.EnterFavoriteGroup(group, _debugQuery);
                        }
                    }
                    // 清单态自验（--fav-list / --wf-list / --win-list）：同样必须在 ShowSummon 之后，--query= 作过滤词
                    var debugFavList = args.Contains("--fav-list");
                    var debugWfList = args.Contains("--wf-list");
                    var debugWinList = args.Contains("--win-list");
                    if (debugFavList)
                    {
                        Logger.Info("fav-list probe");
                        _view.EnterFavoritesMode(_debugQuery ?? "");
                    }
                    else if (debugWfList)
                    {
                        Logger.Info("wf-list probe");
                        _view.EnterWorkflowsMode(_debugQuery ?? "");
                    }
                    else if (debugWinList)
                    {
                        Logger.Info("win-list probe");
                        _view.EnterWindowsMode(_debugQuery ?? "");
                    }
                    // 动效自验（2026-12-02）：--action-panel 直接呼出动作面板、--toast 直接弹提示条
                    if (args.Contains("--action-panel"))
                    {
                        Logger.Info("action-panel probe");
                        _view.ShowActionPanelForProbe();
                    }
                    if (args.Contains("--toast"))
                    {
                        Logger.Info("toast probe");
                        _view.ShowToast("探针提示：Toast 淡入自验");
                    }
                    // 工具窗尺寸过渡自验（--tool-resize）：壳已显示时切 cron，走「尺寸补间 + 新内容后段淡入」
                    if (args.Contains("--tool-resize"))
                    {
                        Logger.Info("tool-resize probe");
                        var delay = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
                        delay.Tick += delegate { delay.Stop(); ShowCron(); };
                        delay.Start();
                    }
                    if (_debugQuery != null && debugFavGroup == null && !debugFavList && !debugWfList && !debugWinList)
                    {
                        // --query 配套当前视图：截图自验用
                    if (args.Contains("--clipboard")) _clipView.SearchBox.Text = _debugQuery;
                    else if (args.Contains("--vsc")) _vscView.SearchBox.Text = _debugQuery;
                    else if (args.Contains("--format")) { /* 编辑区无查询语义 */ }
                    else if (args.Contains("--cron")) _cronView.ExprBox.Text = _debugQuery;
                    else if (args.Contains("--regex")) { _regexView.ExprBox.Text = _debugQuery; }
                    else if (args.Contains("--translate")) { _translateView.SourceBox.Text = _debugQuery; }
                    else if (args.Contains("--naming")) { _namingView.InputBox.Text = _debugQuery; }
                    else _view.SearchBox.Text = _debugQuery;
                    }
                }
                else if (_bootAddApp != null)
                {
                    // 右键「添加到 PyTools」冷启动：静默登记，不呼出窗口（v1 语义）
                    HandleAddAppRequest(_bootAddApp);
                }
                else if (args.Contains("--settings"))
                {
                    OpenSettings(ArgValue(args, "--settings-page=")); // 调试/自验开关：启动即开设置窗口（可选 --settings-page=<tag> 直达分类页）
                }
            }
            catch (Exception ex)
            {
                Logger.Error("startup failed: " + ex);
                throw;
            }
        }

        /// <summary>--ocr-demo 用的示例识别结果（截图自验：免真实请求也能看到缩略态与信息卡）。</summary>
        private const string OcrDemoText =
            "月度对账说明\r\n\r\n本月对账工作于 11 月 3 日完成，共核对 128 笔交易，\r\n其中 3 笔存在金额差异，已提交财务复核。\r\n\r\n编号            金额          状态\r\nTXN-20261103    12,480.00     已核对\r\nTXN-20261104     8,300.00     待复核\r\nTXN-20261105     4,150.00     已核对";

        /// <summary>
        /// 重挂主题字典（2026-11-05 明暗主题）。挂载顺序 Theme → Dark → Lite → Controls：
        /// Dark 与 Lite（简洁模式）正交可叠加；Controls 必须最后挂。
        /// 设置窗口点击即调用（热切换，DynamicResource 全应用即时刷新）。
        /// </summary>
        public void ApplyTheme()
        {
            bool dark = ResolveDark();
            var baseUri = new Uri("pack://application:,,,/Themes/Theme.xaml");
            Resources.MergedDictionaries.Clear();
            Resources.MergedDictionaries.Add(new ResourceDictionary { Source = baseUri });
            if (dark)
            {
                Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/Themes/Theme.Dark.xaml")
                });
            }
            if (_config.LiteMode)
            {
                Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/Themes/Theme.Lite.xaml")
                });
            }
            // 图标资源：与主题字典同生命周期（清空重挂后必须补回）；Controls 仍最后挂
            Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Themes/Icons.xaml")
            });
            // 控件隐式样式库：必须后挂，且与主题形态无关（控件圆角两形态一致）
            Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Themes/Controls.xaml")
            });
        }

        /// <summary>
        /// 是否使用深色：v2.theme = dark，或 system 且系统应用为深色。
        /// 跟随系统只在启动与设置点击时读一次注册表（不监听实时变化，2026-11-05 拍板）。
        /// </summary>
        private bool ResolveDark()
        {
            var theme = _config != null ? _config.Theme : "light";
            if (theme == "dark") return true;
            if (theme != "system") return false;
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    var v = key != null ? key.GetValue("AppsUseLightTheme") : null;
                    if (v is int) return ((int)v) == 0;
                }
            }
            catch (Exception ex) { Logger.Error("read AppsUseLightTheme failed: " + ex.Message); }
            return false; // 读不到（异常/键缺失）按浅色
        }

        // ---- 热键 ----

        private bool RegisterHotkey(int id, string text)
        {
            int errorCode;
            return RegisterHotkey(id, text, out errorCode);
        }

        private bool RegisterHotkey(int id, string text, out int errorCode)
        {
            errorCode = 0;
            uint mods, vk; string err;
            if (!HotkeyParser.TryParse(text, out mods, out vk, out err))
            {
                Logger.Error("hotkey parse failed: " + text + " -> " + err);
                errorCode = -1;
                return false;
            }
            EnsureHotkeyWindow();
            // MOD_NOREPEAT：长按不连发（主热键与剪贴板热键统一带）
            var ok = NativeMethods.RegisterHotKey(_hotkeyHwnd, id, mods | NativeMethods.ModNoRepeat, vk);
            if (!ok) errorCode = Marshal.GetLastWin32Error();
            Logger.Info("register hotkey id=" + id + " \"" + text + "\" -> " + ok + (ok ? "" : " err=" + errorCode));
            return ok;
        }

        private void EnsureHotkeyWindow()
        {
            if (_hotkeySource != null) return;
            var parameters = new HwndSourceParameters("PyTools.Hotkey")
            {
                ParentWindow = HwndMessage, // message-only 窗口，不进任务栏不抢焦点
                HwndSourceHook = WndProc
            };
            _hotkeySource = new HwndSource(parameters);
            _hotkeyHwnd = _hotkeySource.Handle;
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == NativeMethods.WmHotkey)
            {
                var id = wParam.ToInt32();
                if (id == HotkeyIdMain) Dispatcher.Invoke(ToggleSummon);
                else if (id == HotkeyIdClipboard) Dispatcher.Invoke(ToggleClipboard);
                handled = true;
            }
            return IntPtr.Zero;
        }

        // ---- 资源管理器当前目录快搜 ----

        /// <summary>
        /// 钩子命中回调（运行在钩子回调线程，即 UI 线程的消息循环内）。
        /// 这里只做转发就返回：低层钩子回调超时会被系统摘掉，任何 COM/IO 都必须挪到后面。
        /// </summary>
        private void OnExplorerSlashCaptured()
        {
            Dispatcher.BeginInvoke(new Action(OpenFolderSearchForForeground),
                System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>读前台资源管理器的当前目录，弹快搜窗。读不到目录就什么都不做（按键已被吞，代价可接受）。</summary>
        private void OpenFolderSearchForForeground()
        {
            try
            {
                var foreground = NativeMethods.GetForegroundWindow();
                string dir;
                if (!ShellWindows.TryGetFolderPath(foreground, out dir) || !Directory.Exists(dir))
                {
                    Logger.Debug("folder search: no folder path for foreground window");
                    return;
                }
                ShowFolderSearch(dir, null, foreground);
            }
            catch (Exception ex)
            {
                Logger.Error("folder search open failed: " + ex);
            }
        }

        /// <summary>弹出（或刷新）快搜窗。query 非空时预填查询（自验用）。
        /// sourceExplorer：触发快搜的资源管理器窗口；选目录时在它内部跳转，IntPtr.Zero = 无来源（退回新开窗口）。</summary>
        private void ShowFolderSearch(string dir, string query, IntPtr sourceExplorer)
        {
            if (_folderSearchWindow == null) _folderSearchWindow = new FolderSearchWindow();
            _folderSearchWindow.ShowForDirectory(dir, _index != null && _index.PinyinEnabled, sourceExplorer);
            if (!string.IsNullOrEmpty(query)) _folderSearchWindow.View.SetQuery(query);
        }

        // ---- 呼出 / 收起 ----

        /// <summary>主热键：显示应用列表；已显示剪贴板视图时原地切回应用列表。</summary>
        private void ToggleSummon()
        {
            if (_window == null) return;
            if (_window.IsVisible && !_hiding)
            {
                if (ReferenceEquals(_window.Content, _view)) HideSummon();
                else ShowSummon();
                return;
            }
            ShowSummon();
        }

        /// <summary>剪贴板热键：显示剪贴板视图；已显示应用列表时原地切换。</summary>
        private void ToggleClipboard()
        {
            if (_window == null) return;
            if (_window.IsVisible && !_hiding)
            {
                if (ReferenceEquals(_window.Content, _clipView)) HideSummon();
                else ShowClipboard();
                return;
            }
            ShowClipboard();
        }

        private void ShowSummon()
        {
            ShowShell(_view, _view.ResetForSummon, "apps");
        }

        /// <summary>VSCode 项目视图（M4）：由启动器内置命令条目进入。</summary>
        private void ShowVsc()
        {
            ShowShell(_vscView, _vscView.ResetForVsc, "vsc");
        }

        /// <summary>格式化视图（M4）：由启动器内置命令条目进入。</summary>
        private void ShowFormat()
        {
            ShowShell(_formatView, _formatView.ResetForFormat, "format");
        }

        /// <summary>编码转换视图（M4）：由启动器内置命令条目进入；每次进入预填剪贴板并立即转换。</summary>
        private void ShowEncode()
        {
            ShowShell(_encodeView, _encodeView.ResetForEncode, "encode");
        }

        /// <summary>Cron 表达式视图（M4）：由启动器内置命令条目进入；固定尺寸模式（窗口动画放大到 760×560）。</summary>
        private void ShowCron()
        {
            ShowShell(_cronView, _cronView.ResetForCron, "cron", new Size(760, 560));
        }

        /// <summary>正则测试视图（M4）：由启动器内置命令条目进入；固定尺寸模式（860×620，双栏需要比 cron 宽）。</summary>
        private void ShowRegex()
        {
            ShowShell(_regexView, _regexView.ResetForRegex, "regex", new Size(860, 620));
        }

        /// <summary>AI 翻译视图（M4 AI 批）：由启动器内置命令条目进入；固定尺寸模式（900×620，双栏对照）。</summary>
        private void ShowTranslate()
        {
            ShowShell(_translateView, _translateView.ResetForTranslate, "translate", new Size(900, 620));
        }

        /// <summary>代码命名视图（M4 AI 批）：由启动器内置命令条目进入；固定尺寸模式（780×560，单列列表）。</summary>
        private void ShowNaming(Action afterOpen = null)
        {
            ShowShell(_namingView, _namingView.ResetForNaming, "naming", new Size(780, 560));
            if (afterOpen != null) afterOpen();
        }

        /// <summary>
        /// 文件差异对比（M4 第六项）：**独立常驻窗口**，不寄居呼出壳。
        /// 关闭 diff 不回启动器（用户拍板：关闭 = 一次工具调用工作结束）；再次从启动器进入即新开一次。
        /// 收起呼出壳但不恢复前台焦点——焦点要交给 diff 窗口。
        /// </summary>
        private void ShowDiff(Action afterOpen = null)
        {
            if (_diffWindow != null)
            {
                _diffWindow.Activate();
                if (afterOpen != null) afterOpen();
                return;
            }

            // 顺序很关键：先 Show+Activate 让 diff 拿到前台，再收壳。
            // 反过来（先藏壳再开窗）实测前台会落到进程内隐藏的 Hotkey 消息窗口上，diff 只到 Z 序顶层却没激活。
            // 壳这边：Activate 会触发它的 Deactivated → 自动开始收起；这里的 restoreFocus:false 只是补上
            // 「收起后别把呼出前的窗口抢回前台」的标记（重入路径不清标记，见 HideSummon）。
            _diffWindow = new DiffWindow();
            _diffWindow.Closed += delegate { _diffWindow = null; };
            _diffWindow.Show();
            _diffWindow.Activate();
            HideSummon(restoreFocus: false);
            Logger.Info("diff window opened");
            if (afterOpen != null) afterOpen();
        }

        /// <summary>
        /// 图片文字识别（M4 AI 批第二项）：**独立常驻窗口**（与 diff 同族，2026-11-05 拍板）。
        /// 与 diff 并存的场景 = 两个工具窗口同时开着：多次从启动器进入只激活已有窗口、保留当前图片与结果；
        /// 关闭即结束一次识别工作，不新建第二个。层叠偏移避免两窗中心完全重叠。
        /// </summary>
        private void ShowOcr(Action afterOpen = null)
        {
            if (_ocrWindow != null)
            {
                _ocrWindow.Activate();
                if (afterOpen != null) afterOpen();
                return;
            }

            var ocr = new OcrWindow();
            ocr.ApplyCascade(CascadeSteps());
            _ocrWindow = ocr;
            ocr.Closed += delegate { _ocrWindow = null; };
            // 顺序同 diff：先 Show+Activate 拿前台，再收壳（反过来前台会落到进程内隐藏的消息窗口）
            ocr.Show();
            ocr.Activate();
            HideSummon(restoreFocus: false);
            Logger.Info("ocr window opened");
            if (afterOpen != null) afterOpen();
        }

        /// <summary>层叠偏移档数：已打开的独立工具/设置窗口各占一档（最多 2 档，避免顶到屏幕边缘）。</summary>
        private int CascadeSteps()
        {
            var count = 0;
            if (_diffWindow != null) count++;
            // 用 IsVisible 判活：设置窗可能已被预热构造但还没 Show，不能算「已打开的一档」
            if (_settingsWindow != null && _settingsWindow.IsVisible) count++;
            return Math.Min(count, 2);
        }

        /// <summary>
        /// 诊断用：走 OcrImage.FromClipboard 同一条链路，把拿到的原始字节与元信息落盘后退出。
        /// 沙箱里 OpenClipboard 被禁，只能借本进程读剪贴板，定位「渲染空白」类问题。
        /// </summary>
        private void DumpClipboardForOcr(string path)
        {
            var record = PyTools.Core.OcrImage.FromClipboard();
            var lines = new List<string>
            {
                "ok=" + record.Ok,
                "mime=" + record.Mime,
                "size=" + record.Width + "x" + record.Height,
                "bytes=" + record.ByteCount,
                "error=" + record.Error,
            };
            try
            {
                var data = Clipboard.GetDataObject();
                if (data != null) lines.Add("formats=" + string.Join(",", data.GetFormats()));
            }
            catch (Exception ex) { lines.Add("formats-error=" + ex.Message); }
            File.WriteAllLines(path + ".txt", lines);
            if (record.Ok && record.Bytes != null && record.Bytes.Length > 0)
                File.WriteAllBytes(path, record.Bytes);
            Logger.Info("ocr clip dump: " + string.Join(" | ", lines));
            Shutdown(0);
        }

        private void ShowClipboard()
        {
            ShowClipboard(fromLauncher: false);
        }

        private void ShowClipboard(bool fromLauncher)
        {
            _clipFromLauncher = fromLauncher; // 启动器进入：Esc 先回启动器空态（M3 定案）；热键直呼：Esc 一步藏窗
            ShowShell(_clipView, _clipView.ResetForClipboard, "clipboard");
        }

        /// <summary>
        /// 呼出壳统一入口：切换内容视图 → （首次显示时）记录前台、定位、显示、淡入。
        /// 两个视图共用同一份 windowBounds，所以切换视图时位置不变，只变高度（顶边锚定）。
        /// toolFixedSize 非空 = 工具固定尺寸模式（如 cron 的 760×560）：窗口带过渡动画放大，退出时还原。
        /// </summary>
        private void ShowShell(object content, Action reset, string tag)
        {
            ShowShell(content, reset, tag, null);
        }

        private void ShowShell(object content, Action reset, string tag, Size? toolFixedSize)
        {
            if (_window == null || _hiding) return;
            var sw = Stopwatch.StartNew();
            var alreadyVisible = _window.IsVisible;

            // 冷呼出：先把上一次可能残留的「固定高度 / MinHeight / 在途补间」清干净，
            // 否则窗口会带着上次的尺寸出现（搜索框 + 一大片空，或直接是工具窗大小）
            if (!alreadyVisible && !_toolSizeMode) NormalizeSummonGeometry();

            if (!alreadyVisible)
            {
                // 呼出前记录前台（进程内同步调用，零开销）——焦点恢复的依据
                // 已在显示中切视图时**不能**重抓：此刻前台就是自己，重抓会导致收起时无处可恢复
                _capturedTarget = WindowArrange.ResolveTarget(Foreground.Capture()); // 前台是自己时回退最近的非 PyTools 窗口（2026-12-01）
                _capturedForeground = true;
                Logger.Debug("captured foreground=0x" + _capturedTarget.ToString("X"));
                // 窗口排布 P0：呼出前焦点窗口 = 排布目标，推给清单态消费
                if (ReferenceEquals(content, _view)) _view.WindowsTarget = _capturedTarget;
                _hiding = false;
            }

            // 尺寸模式：进入在内容切换前（冻结当前高度，避免 SizeToContent 瞬跳）；
            // 退出在内容切换后（还原高度按新内容自然尺寸实测）
            var wasToolMode = _toolSizeMode;
            var toolResized = false;
            if (toolFixedSize.HasValue) toolResized = EnterToolSizeMode(toolFixedSize.Value, alreadyVisible);

            // 显示中切视图（搜索 ↔ 剪贴板 / 收藏清单 / 工具列表…）：同样在换内容前冻高度，
            // 换完再补间到新内容的自然高——否则尺寸一变就是一下跳（2026-12-02 验收反馈：
            // 剪贴板、清单态的高度变化只有淡入在闪，看不出过渡）
            var heightTween = alreadyVisible && !toolFixedSize.HasValue && !wasToolMode && !_toolSizeMode;
            if (heightTween) FreezeHeightForTween();

            // 「工具视图 → 主搜索」这一程要不要做高度补间，交给下面两个落点判断（2026-12-08 第二十五轮）。
            // 必须在 Content 换掉之前算：判据是「新内容是主搜索、旧内容不是」。
            _toolExitToSummon = ReferenceEquals(content, _view) && !ReferenceEquals(_window.Content, _view);

            // 切走主搜索（进工具 / 剪贴板 / 设置…）时先把它的列表收干净：否则 ESC 回来时
            // 旧结果会在搜索框下面闪一帧（2026-12-04 第八轮，format/encode 退出可见）。
            if (!ReferenceEquals(content, _view)) _view.PrepareForHide();

            _window.Content = content;
            if (toolResized) FadeInContentAfterResize(MotionFx.MoveMs("Motion.ToolResizeMs"));
            // 切视图前统一收动作面板：面板是独立 Popup HWND，不随 Content 切换而消失（与 HideSummon 同理）
            _view.ExitActionMode();
            _vscView.ExitActionMode();
            _formatView.ExitActionMode();
            _encodeView.ExitActionMode();
            _cronView.ExitActionMode();
            _regexView.ExitActionMode();
            reset();

            if (wasToolMode && !toolFixedSize.HasValue) ExitToolSizeMode(content, alreadyVisible);
            else if (heightTween) TweenHeightToContent(MotionFx.MoveMs("Motion.ListMs"));

            if (!alreadyVisible)
            {
                // 🔴 Show 前给「近透明」而不是 0（2026-12-07 第十五轮逐帧实证）：
                // Opacity=0 时 WPF 会整帧跳过提交，DWM 于是复用隐藏前缓存的表面——那是上一轮
                // 的搜索词 + 结果列表（完全不透明）。用户看到的就是「呼出瞬间闪一下上次的画面」，
                // 只在 instant 隐藏（切设置窗 / 工作流编辑器）之后出现，因为那条路径隐藏时表面不透明。
                // 0.01 会正常渲染，上屏等于不可见，却能把一张新表面交给 DWM 盖掉旧缓存。
                _window.Opacity = 0.01;
                // 🔴 先停在屏幕外，等首帧渲染完再落位（2026-12-07 第十五轮逐帧实证）：
                // Show() 到 WPF 提交首帧之间有 40~50ms，这段时间屏幕上是 DWM 缓存的旧表面
                // （上一轮搜索词 + 结果列表）。把窗口停到屏幕外，这段空白期就发生在用户看不见的地方。
                var parkHwnd = new WindowInteropHelper(_window).EnsureHandle();
                var placement = ComputeSummonPlacement();
                if (placement.Valid) EnsureOnScreen(); else EnsureOnScreenLegacy();
                if (_hasHiddenOnce) ParkRegion(parkHwnd); // 首次显示时 DWM 没有旧表面，不必遮
                _window.Show();
                _window.Activate();
                // 冷呼出同步聚焦：Window.Show() 同步完成 Loaded，此刻焦点立即可设。
                // 原先统一 BeginInvoke(Loaded) 延迟一拍，呼出后立刻打字的首字符落在焦点间隙被吃
                // （2026-11-27 用户反馈「连续输入吃掉第一个字符」）。
                _window.FocusSearch();
            }
            else
            {
                // 焦点交给内容视图搜索框。必须延迟到 Loaded 优先级：窗口可见中切换 Content 时，
                // 新视图的 Loaded 在下一拍才触发，同步调用 Focus() 会因 IsLoaded=false 静默失败
                Dispatcher.BeginInvoke(new Action(delegate { _window.FocusSearch(); }), System.Windows.Threading.DispatcherPriority.Loaded);
            }

            if (!alreadyVisible)
            {
                var ms = GetTokenDouble("Motion.SummonMs");
                if (ms > 0) StartSummonFadeIn(ms);
                else { UnparkRegion(); _window.Opacity = 1; }
            }

            sw.Stop();
            Logger.Info("summon show [" + tag + "] elapsed=" + sw.ElapsedMilliseconds + "ms");
        }

        /// <summary>
        /// 呼出淡入：等第一帧（0.01 那帧占位）真正上屏之后再启动。
        /// <para>
        /// Show() 之后到 WPF 提交首帧之间有一到两帧的间隙，这期间屏幕上是什么由 DWM 缓存决定；
        /// 若立刻开始 0→1 的淡入，动画会把窗口重新拉回 Opacity=0，WPF 于是又不提交，
        /// 旧缓存就一直亮着（2026-12-07 第十五轮实测：10ms 处仍能看到上一轮的搜索词与蓝色选中行）。
        /// 放到 Loaded 优先级（渲染之后）启动，届时首帧已在屏上，淡入从它接着走。
        /// </para>
        /// </summary>
        private void StartSummonFadeIn(double ms)
        {
            var started = false;
            var fadeWatch = Stopwatch.StartNew();
            Action start = delegate
            {
                if (started) return;
                started = true;
                if (_window == null || !_window.IsVisible) return;
                Logger.Info("summon reveal at " + fadeWatch.ElapsedMilliseconds + "ms");
                UnparkRegion(); // 首帧已经是新内容了，恢复窗口区域
                var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new QuadraticEase() };
                _window.BeginAnimation(UIElement.OpacityProperty, anim);
            };
            if (!_parkedRegion) { start(); return; } // 首次显示（无旧表面）：直接淡入，不付这 80ms
            // 恢复区域只能等固定时长：WPF 的渲染事件（Rendering / ContentRendered）都比
            // 实际提交到 DWM 早 40~60ms，实测据此恢复仍会露出旧画面。0.01 的第 N 帧上屏之后
            // 缓存表面已经是近乎透明的新内容，此时恢复才安全。
            var timer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Normal, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(80)
            };
            timer.Tick += delegate { timer.Stop(); start(); };
            timer.Start();
        }

        // ---- 工具固定尺寸模式（v1 setToolWindow 同语义：还原点 + 三次缓出插值 + 防重入）----

        /// <summary>
        /// 进入工具固定尺寸模式：记还原点 → SizeToContent 切 Manual → 冻结当前高度 →
        /// 动画到目标尺寸（窗口中心锚定，钳制在虚拟屏内）。冷启动直呼无动画，直接按目标尺寸显示。
        /// 必须先于 Content 切换调用（否则 SizeToContent 高度瞬跳、动画形同虚设）。
        /// 返回是否真的走了尺寸补间（调用方据此决定要不要给新内容做后段淡入）。
        /// </summary>
        private bool EnterToolSizeMode(Size target, bool windowVisible)
        {
            if (_toolSizeMode) return false; // 已在模式内（cron 重入）：维持现状
            _toolSizeMode = true;
            _toolRestoreBounds = CaptureRestoreBounds(windowVisible);
            _window.SizeToContent = SizeToContent.Manual;
            if (!windowVisible)
            {
                // 冷启动：无动画直接放大；位置交给 EnsureOnScreen（这里只钳制尺寸到鼠标所在屏，混合 DPI 下不能用虚拟桌面值）
                var dipWork = ScreenLayout.WorkAreaDip(ScreenLayout.CursorScreen());
                _window.Width = Math.Min(target.Width, dipWork.IsEmpty ? SystemParameters.VirtualScreenWidth : dipWork.Width);
                _window.Height = Math.Min(target.Height, dipWork.IsEmpty ? SystemParameters.VirtualScreenHeight : dipWork.Height);
                _window.MinHeight = _window.Height; // 无动画路径没有完成回调，直接钉住（防内容挂载竞态把高度压回自然高）
                return false;
            }
            _window.Height = _window.ActualHeight; // 冻结当前高度，内容切换不再瞬跳
            var ms = MotionFx.MoveMs("Motion.ToolResizeMs"); // 几何位移：简洁模式或系统关闭动画时归零 = 直切
            var targetRect = TargetRectFor(target);
            Logger.Debug("tool size mode animate ms=" + ms + " from=" + _window.Left + "," + _window.Top
                + " " + _window.ActualWidth + "x" + _window.ActualHeight + " to=" + targetRect);
            AnimateWindowBounds(targetRect, ms, true);
            return ms > 0;
        }

        // ---- 列表 0↔N 的窗口高度过渡（动效条目 1，2026-12-02 第三轮重做）----
        //
        // 三步走，缺一不可：
        //   ① 视图显隐变化「之前」同步冻结窗口高（SizeToContent 切 Manual）——
        //      平时窗口是 SizeToContent=Height，列表一出现 WPF 在同一个布局里就把它撑到目标高，
        //      补间拿到的 from 已经等于 to（实测日志 from==to），表现就是直切/闪一下；
        //   ② 视图换完内容、布局落定后量自然高（无限约束 Measure），作为补间终点；
        //   ③ 从冻结高补到自然高，收尾交回 SizeToContent。
        // 提示条在视图里是「底对齐 + 列表让位」的浮层，所以补间期间它始终贴在窗口底边、不会被裁掉。

        private void OnSummonListHeightWillChange()
        {
            if (_window == null || !_window.IsVisible || _hiding || _toolSizeMode) return;
            if (MotionFx.MoveMs("Motion.ListMs") <= 0) return; // 简洁模式/关闭动画：不冻，直切
            if (_window.SizeToContent != SizeToContent.Height) return; // 已在补间中：起点保持
            var h = _window.ActualHeight;
            if (h <= 0) return;
            _window.BeginAnimation(FrameworkElement.HeightProperty, null);
            _window.SizeToContent = SizeToContent.Manual;
            _window.Height = h;
            Logger.Debug("summon height freeze " + h.ToString("F1"));
        }

        private void OnSummonListHeightChanged(double contentHeight, double ms)
        {
            if (_window == null || !_window.IsVisible || _hiding || _toolSizeMode)
            {
                SnapWindowHeight();
                return;
            }
            var from = _window.ActualHeight;
            var to = contentHeight;
            if (ms <= 0 || from <= 0 || to <= 0) { SnapWindowHeight(); return; }

            if (Math.Abs(to - from) < 2)
            {
                if (!_boundsTweening) { SnapWindowHeight(); return; } // 已经在目标上：交回自动尺寸
                StopTweenAt(to); // 飞行中恰好经过新目标：就地停住，别继续飞向旧目标
                Logger.Debug("summon height retarget-hit " + to.ToString("F1"));
                return;
            }

            Logger.Debug("summon height tween " + from.ToString("F1") + " -> " + to.ToString("F1") + " ms=" + ms);
            _window.SizeToContent = SizeToContent.Manual;
            _window.BeginAnimation(FrameworkElement.HeightProperty, null);
            _window.Height = from;
            // 几何一律走 Win32（AnimateWindowBounds）：Window.Height 的 DoubleAnimation 在 200% DPI 下
            // 实测只落 3 帧（629→613→281→199），等于没有过渡。工具窗的展开/收起早就验证过这条路。
            AnimateWindowBounds(new Rect(_window.Left, _window.Top, _window.ActualWidth, to), ms, true);
        }

        /// <summary>就地停在同一高度（重定向命中目标时用）：停表 → 写终值 → 交回自动尺寸。</summary>
        private void StopTweenAt(double height)
        {
            StopBoundsTween(false);
            ApplyBounds(new Rect(_window.Left, _window.Top, _window.ActualWidth, height));
            SnapWindowHeight();
        }

        /// <summary>换视图前把高度冻在当前值（SizeToContent 切 Manual）：新内容一挂上就不会瞬跳。</summary>
        private bool _contentHeightTween;

        /// <summary>本次切换是「工具视图 → 主搜索」（见 ShowShell）。</summary>
        private bool _toolExitToSummon;

        /// <summary>
        /// 工具退出时「窗口高 - 主搜索自然高」超过这个值（DIP）就一次性跳变、不做高度补间。
        /// <para>
        /// 为什么（2026-12-08 第二十五轮逐帧实测）：补间期间窗口还是一整个工具大小，而内容已经
        /// 换成只占 121 DIP 的主搜索空态 —— 剩下那块只有窗口底色，看起来就是「工具界面先整块空掉、
        /// 再慢慢缩成小窗」。format（531→121）、cron（560→121）差 400+ DIP，空掉的那一大块非常显眼；
        /// clipboard（165→121）、translate（192→121）差不到 100 DIP，补间反而更顺。
        /// </para>
        /// </summary>
        private const double ToolExitSnapThreshold = 200;

        private void FreezeHeightForTween()
        {
            // 已在 Manual = 有补间在飞：起点保持，只把「待量一次」的旗标再立起来（走重定向）
            if (_window.SizeToContent == SizeToContent.Height)
            {
                var height = _window.ActualHeight;
                if (height <= 0) return;
                _window.BeginAnimation(FrameworkElement.HeightProperty, null);
                _window.SizeToContent = SizeToContent.Manual;
                _window.Height = height;
            }
            _contentHeightTween = true;
        }

        /// <summary>新内容挂上后补间到它的自然高度；高度差太小或令牌为 0 时直接交回 SizeToContent。
        /// 测量必须延后一拍（Loaded 优先级）：切清单时 SetListVisible 会连发两次渲染事件，
        /// 首帧测到的是「数据还没填完」的中间高度，补间会被打断成两段、看着像抖动。</summary>
        private int _heightTweenSeq;

        /// <summary>
        /// 量「内容自然高」（DIP，含阴影呼吸区的 Margin），作为窗口高度补间的终点。
        ///
        /// 🔴 不要直接量 `UserControl` 自己（2026-12-07 第十三轮）：模板层（`ContentPresenter`）
        /// 会把同一 tick 内的第二次无限高测量吞掉、原样交回上一次的 `DesiredSize`。
        /// 从剪贴板/工具按 Esc 回主搜索时就是这条路径，量到的是**上一个视图的高度**（实测 313），
        /// 窗口于是先补到 313、再被 `SizeToContent` 拉到 121 —— 看着就是「缩到一半跳一下」。
        /// 主搜索改走它自己的口径（直接量 `ContentGrid`）；其余视图退回「作废后量自身」。
        /// </summary>
        private double MeasureContentHeight(FrameworkElement fe)
        {
            if (fe == null) return 0;
            // 先跑一次真实布局：换完内容/清完列表之后，树的 DesiredSize 还是上一轮的状态，
            // 直接做「无限高测量」会拿到那个旧值（实测：列表已 Collapsed、子元素 DesiredSize 已归零，
            // 量回来仍是 183.2 = 43 + 112 + 28.2）。跑完真实布局，各层缓存才与当前内容一致。
            fe.InvalidateMeasure();
            _window.UpdateLayout();
            if (ReferenceEquals(fe, _view)) return _view.ProbeNaturalHeight();
            fe.Measure(new Size(_window.ActualWidth, double.PositiveInfinity));
            return fe.DesiredSize.Height;
        }

        private void TweenHeightToContent(double ms)
        {
            if (!_contentHeightTween) return;
            _contentHeightTween = false;
            var seq = ++_heightTweenSeq;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                // 标志在这里消费：ShowShell 里紧接着就会返回，而这笔补间是延后一拍跑的
                var exitToSummon = _toolExitToSummon;
                _toolExitToSummon = false;
                if (seq != _heightTweenSeq) return; // 又来了新的一次渲染：只跑最后一次
                if (_window == null || !_window.IsVisible || _hiding || _toolSizeMode) return;
                var fe = _window.Content as FrameworkElement;
                if (ms <= 0 || fe == null) { SnapWindowHeight(); return; }
                var from = _window.ActualHeight;
                // 🔴 量自然高之前先跑一次真实布局（2026-12-07）：连续两次「无限高测量」会命中
                // WPF 的测量缓存，第二次直接交回上一次的 DesiredSize（UserControl 的模板层尤其明显），
                // 窗口就按那个旧值落定——表现为列表最后一项被提示条压住。先 UpdateLayout 让
                // 上一次布局的约束回到窗口真实值，下面这次无限高测量的约束才算「变了」，必然重算。
                var to = MeasureContentHeight(fe);
                Logger.Debug("tween height ms=" + ms + " from=" + from + " to=" + to + " stc=" + _window.SizeToContent);
                if (from <= 0 || to <= 0 || Math.Abs(to - from) < 2) { SnapWindowHeight(); return; }
                // 从工具退回主搜索、落差又很大：不做补间（补间期那一段只有窗口底色 = 用户看到的「闪」）
                if (exitToSummon && from - to > ToolExitSnapThreshold)
                {
                    Logger.Info("tool exit snap height " + from.ToString("F1") + " -> " + to.ToString("F1"));
                    SnapWindowHeight();
                    return;
                }
                _window.SizeToContent = SizeToContent.Manual;
                _window.BeginAnimation(FrameworkElement.HeightProperty, null);
                _window.Height = from;
                var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = MotionFx.SymEase };
                anim.Completed += delegate { SnapWindowHeight(); };
                _window.BeginAnimation(FrameworkElement.HeightProperty, anim);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>
        /// 剪贴板视图内条目数变化（打字过滤 / 历史更新）：窗口跟着一起变高变矮。
        /// 与搜索列表同一条路——冻结旧高 → 量新自然高 → 补（短档 Motion.FilterMs）。
        /// 早先剪贴板没有这条链，过滤时窗口只能靠 SizeToContent 硬跳（2026-12-03 反馈 1 / 3）。
        /// </summary>
        private void OnClipboardContentHeightChanged(bool shrinking)
        {
            if (_window == null || !_window.IsVisible || _hiding || _toolSizeMode) return;
            if (_clipView == null || !ReferenceEquals(_window.Content, _clipView)) return;
            FreezeHeightForTween();
            if (shrinking)
            {
                // 变少直切（与主列表同口径）：补间期间列表已按新内容排好、窗口还停在旧高，
                // 中间那段空白就是「列表变短了、过一会儿窗口才缩」。交回自动尺寸即贴合。
                _contentHeightTween = false;
                _heightTweenSeq++;   // 作废在途的一次性回调
                SnapWindowHeight();
                return;
            }
            TweenHeightToContent(MotionFx.MoveMs("Motion.FilterMs"));
        }

        /// <summary>撤销高度补间，交回 SizeToContent（动画结束 / 藏窗 / 途中内容变化时调用）。</summary>
        private void SnapWindowHeight()
        {
            if (_window == null || _toolSizeMode) return;
            StopBoundsTween(); // 高度补间也走这条渲染帧驱动：停下并写回最后一帧
            // 交回自动尺寸之前，先把「收缩后待清」的列表清掉：SizeToContent=Height 会按当前内容
            // 重新量一次，列表还挂着就会把窗口又撑回去（实测一帧回弹 = 退出时列表滞留一闪）。
            if (_view != null) _view.CommitPendingCollapse();
            if (_window.SizeToContent != SizeToContent.Manual) return;
            _window.BeginAnimation(FrameworkElement.HeightProperty, null);
            _window.SizeToContent = SizeToContent.Height;
            _window.Height = double.NaN;
            AuditSummonHeight(); // 交回自动尺寸后复核一次（缓存复用过旧 DesiredSize 时窗口会停错高）
        }

        /// <summary>
        /// 空闲复核：窗口高度必须等于内容自然高。
        ///
        /// 为什么需要（2026-12-07 实测）：`SummonView.MeasureNaturalHeight` 早先只
        /// `InvalidateMeasure()` 自己、没作废子链缓存，量回来的是上一次的 DesiredSize；
        /// 窗口随后按这个值重排，高度就**永久**停在错的位置——表现是「列表最后一项被提示条压住」
        /// 或「列表底下露一截空白」，而且不会自己恢复（要等下一次内容变化才重排）。
        /// 测量侧已修（`InvalidateSizeChain`），这里再兜一层：发现不等就自愈一遍并落 WARN，
        /// 下次真机若还有偏差，日志里能直接看到 actual / natural 两个数。
        /// </summary>
        private int _heightAuditSeq;

        private void AuditSummonHeight()
        {
            if (_window == null || _view == null || !_window.IsVisible || _hiding || _toolSizeMode) return;
            if (!ReferenceEquals(_window.Content, _view)) return;
            var seq = ++_heightAuditSeq;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (seq != _heightAuditSeq) return;
                if (_window == null || _view == null || !_window.IsVisible || _hiding || _toolSizeMode) return;
                if (!ReferenceEquals(_window.Content, _view)) return;
                if (_boundsTweening || _window.SizeToContent != SizeToContent.Height) return; // 还在飞：由那条链收尾
                var actual = _window.ActualHeight;
                var natural = _view.ProbeNaturalHeight();
                if (natural <= 0 || actual <= 0) return;
                if (Math.Abs(natural - actual) < 1) return;
                Logger.Warn("summon height mismatch actual=" + actual.ToString("F1")
                            + " natural=" + natural.ToString("F1") + " -> resnap");
                NormalizeSummonGeometry(); // 回到「Height=NaN + SizeToContent=Height + 无在途补间」
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>
        /// 窗口几何状态自愈（2026-12-02 第三轮验收反馈）：收起 / 冷呼出时强制回到
        /// 「SizeToContent=Height + Height=NaN + MinHeight=0 + 无在途补间」。
        ///
        /// 为什么必须有：跨视图高度过渡会把窗口切到 Manual 并冻结一个 Height，而它的收尾依赖
        /// Dispatcher 回调——藏窗、切视图、补间被打断都可能让回调提前 return，窗口就永久停在
        /// Manual + 固定高度。表现是「呼出来只有搜索框，底下一大片空」（用户截图）以及
        /// 「cron 第二次起没动效，直接闪出完整界面」（起点已经是目标尺寸，补间无从谈起）。
        /// </summary>
        private void NormalizeSummonGeometry()
        {
            if (_window == null || _toolSizeMode) return;
            StopBoundsTween();
            _contentHeightTween = false;
            _heightTweenSeq++;              // 作废在途的高度补间回调
            _window.BeginAnimation(FrameworkElement.HeightProperty, null);
            _window.MinHeight = 0;
            if (_window.SizeToContent != SizeToContent.Height) _window.SizeToContent = SizeToContent.Height;
            if (!double.IsNaN(_window.Height)) _window.Height = double.NaN;
        }

        /// <summary>
        /// 工具窗放大期间的新内容淡入（动效条目 5，2026-12-02）。
        /// 2026-12-03 调：早先 BeginTime = 补间过半 + 从 0 淡入，前 110ms 是「空白窗口在放大」，
        /// 连续开几次后观感就是「没有打开动效、内容突然闪出来」。改成从第一帧就 60% 可见、
        /// 立即起淡入——内容跟着窗口一起露出来，放大过程才是连续的。
        /// </summary>
        private void FadeInContentAfterResize(double resizeMs)
        {
            var fe = _window != null ? _window.Content as FrameworkElement : null;
            if (fe == null) return;
            var fadeMs = MotionFx.Ms("Motion.FadeMs");
            if (fadeMs <= 0 || resizeMs <= 0) { fe.Opacity = 1; return; }
            fe.Opacity = 0.6;
            var anim = new DoubleAnimation(0.6, 1, TimeSpan.FromMilliseconds(fadeMs)) { EasingFunction = MotionFx.Ease };
            var target = fe;
            anim.Completed += delegate
            {
                target.BeginAnimation(UIElement.OpacityProperty, null);
                target.Opacity = 1;
            };
            fe.BeginAnimation(UIElement.OpacityProperty, anim);
        }

        /// <summary>
        /// 退出工具固定尺寸模式：动画还原到进入前的 bounds。必须在 Content 切换之后调用——
        /// 还原高度按新内容自然尺寸实测（还原点高度在冷启动路径是估计值，列表/工具视图高度走 SizeToContent）。
        /// </summary>
        private void ExitToolSizeMode(object newContent, bool windowVisible)
        {
            if (!_toolSizeMode) return;
            // 标志同步消费（这条路径不会延后执行）
            var exitToSummon = _toolExitToSummon;
            _toolExitToSummon = false;
            if (!windowVisible) { SnapRestoreBounds(); return; }
            _toolSizeMode = false; // 动画完成后回调据此恢复 SizeToContent（此前漏复位 → 高度被冻结在实测值，列表再变也撑不开窗口）
            _window.MinHeight = 0; // 先撤防线再动画：MinHeight 不撤会把收缩动画钳在工具尺寸上
            var target = _toolRestoreBounds;
            var fe = newContent as FrameworkElement;
            if (fe != null)
            {
                var natural = MeasureContentHeight(fe);   // 主搜索走 ContentGrid 口径，别量 UserControl
                if (natural > 0) target.Height = natural; // 含 Margin
            }
            // 落差太大就一枪到位（理由见 ToolExitSnapThreshold）：补间期那一大块只有窗口底色
            if (exitToSummon && _window.ActualHeight - target.Height > ToolExitSnapThreshold)
            {
                Logger.Info("tool exit snap bounds " + _window.ActualHeight.ToString("F1") + " -> " + target.Height.ToString("F1"));
                SnapRestoreBounds();
                return;
            }
            AnimateWindowBounds(target, MotionFx.MoveMs("Motion.CollapseMs"), false);
        }

        /// <summary>还原点捕获：窗口已显示用实值；未显示时 Left/Top 为 NaN（实测踩过：NaN 进 BeginAnimation 直接 ArgumentException），
        /// 按 config + EnsureOnScreen 同口径取默认列表位。</summary>
        private Rect CaptureRestoreBounds(bool windowVisible)
        {
            var width = _window.ActualWidth;
            if (windowVisible && !double.IsNaN(_window.Left) && !double.IsNaN(_window.Top) && width > 0)
                return new Rect(_window.Left, _window.Top, width, _window.ActualHeight);

            width = _config.BoundsWidth;
            if (double.IsNaN(width) || width <= 0) width = 640;
            var screen = ScreenLayout.CursorScreen();
            var dipWork = ScreenLayout.WorkAreaDip(screen);
            double left, top;
            double offsetX, offsetY;
            if (!dipWork.IsEmpty && _config.TryGetSummonOffset(screen.Key, out offsetX, out offsetY))
            {
                left = dipWork.Left + offsetX;
                top = dipWork.Top + offsetY;
            }
            else if (!dipWork.IsEmpty)
            {
                left = dipWork.Left + (dipWork.Width - width) / 2.0;
                top = dipWork.Top + dipWork.Height / 3.0;
            }
            else
            {
                left = _config.BoundsX;
                top = _config.BoundsY;
                if (double.IsNaN(left)) left = (SystemParameters.WorkArea.Width - width) / 2 + SystemParameters.VirtualScreenLeft;
                if (double.IsNaN(top)) top = SystemParameters.WorkArea.Height / 3 + SystemParameters.VirtualScreenTop;
            }
            return new Rect(left, top, width, 420); // 高度是过渡估计值，退出动画完成后 SizeToContent 接管
        }

        /// <summary>目标 rect：以窗口当前中心为锚伸缩，钳制在「窗口当前所在屏」工作区内（2026-11-09 从虚拟桌面收窄到单屏，
        /// 固定尺寸模式不再骑缝两屏；v1 是跳到工作区居中，v2 保持用户记忆位附近）。所在屏取不到时退回虚拟桌面口径。</summary>
        private Rect TargetRectFor(Size target)
        {
            var hwnd = _window != null ? new WindowInteropHelper(_window).Handle : IntPtr.Zero;
            var dipWork = ScreenLayout.WorkAreaDip(ScreenLayout.ScreenForWindow(hwnd));
            bool hasWork = !dipWork.IsEmpty;
            var left = hasWork ? dipWork.Left : SystemParameters.VirtualScreenLeft;
            var top = hasWork ? dipWork.Top : SystemParameters.VirtualScreenTop;
            var boundWidth = hasWork ? dipWork.Width : SystemParameters.VirtualScreenWidth;
            var boundHeight = hasWork ? dipWork.Height : SystemParameters.VirtualScreenHeight;
            var width = Math.Min(target.Width, boundWidth);
            var height = Math.Min(target.Height, boundHeight);
            // 左上角锚定（2026-12-04 第八轮）：原先按窗口中心伸缩，「主搜索小窗 → 工具大窗」会先上移再展开，
            // 与「在 tools 列表里进入工具」的观感不一致（用户反馈两种入口行为不同）。
            // 改成保持左上角、向右下展开；只有右下越界时才回退，保证工具窗完整落在工作区内。
            var x = Math.Max(left, Math.Min(_window.Left, left + boundWidth - width));
            var y = Math.Max(top, Math.Min(_window.Top, top + boundHeight - height));
            return new Rect(x, y, width, height);
        }

        // ---- 窗口几何补间（工具固定尺寸模式的进入 / 退出）----
        //
        // 不碰 Window.Left/Top/Width/Height 的动画：逐帧探针实测（2026-12-02），四轴同时动时
        // WPF 的 Window 只把一轴落到窗口上（宽度逐帧在走，高度一路停在上一次的布局值，直到收尾的
        // MinHeight 才一跳到位）；只单轴动画 Height 时又完全正常。逐帧写本地值也不行——高度照样滞后，
        // 末端还会来回抖（宽度每帧变化牵动重排）。
        // 结论：几何补间整段走 Win32 SetWindowPos（物理像素，一枪四值），WPF 只负责在落定时把
        // 托管层读数对齐；驱动用 CompositionTarget.Rendering（每渲染帧一次，与 WPF 自己动画同节拍）。
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpNoOwnerZOrder = 0x0200;

        private bool _boundsTweening;
        private long _boundsLastStepMs; // 上一次真正下发 SetWindowPos 的时刻（节流用）
        private const double BoundsStepMinMs = 10;
        private Stopwatch _boundsClock;
        private NativeMethods.NativeRect _boundsFromPhys;
        private NativeMethods.NativeRect _boundsToPhys;
        private Rect _boundsFromDip;
        private Rect _boundsTo;
        private double _boundsMs;
        private bool _boundsSymmetric; // 用对称曲线（展开）还是快起慢收（回缩）
        private Rect _boundsLastDip; // 最后一帧的 DIP 几何：补间被打断时写回托管层，位置记忆才不落半截数据

        /// <summary>四轴缓出补间到目标矩形；ms&lt;=0 直切。落定后按模式收尾。
        /// symmetric=true 用对称曲线（窗口展开：快起慢收会让顶边上移抢在高度增长前面，
        /// 看着像「先整体上移、再向下长」，验收反馈已确认）。</summary>
        private void AnimateWindowBounds(Rect to, double ms, bool symmetric)
        {
            StopBoundsTween();
            var from = new Rect(_window.Left, _window.Top, _window.ActualWidth, _window.ActualHeight);
            if (HasNaN(from) || HasNaN(to))
            {
                Logger.Error("animate bounds has NaN, abort"); // 防御：NaN 传进布局会把窗口撑到无穷
                SnapRestoreBounds();
                return;
            }
            if (ms <= 0)
            {
                // 简洁模式 / 系统关闭「显示动画」：直切，收尾逻辑照走（工具模式仍要钉住高度）
                ApplyBounds(to);
                OnBoundsSettled(to);
                return;
            }
            var hwnd = new WindowInteropHelper(_window).Handle;
            NativeMethods.NativeRect phys;
            if (hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out phys) || from.Width <= 0 || from.Height <= 0)
            {
                ApplyBounds(to); // 拿不到真实窗口：直切，别让工具视图卡在半截几何
                OnBoundsSettled(to);
                return;
            }
            // DIP → 物理的比值取自「窗口物理尺寸 / 托管 DIP 尺寸」。补间期间窗口不换屏，比值恒定，
            // 不用去问 GetDpiForMonitor（混合 DPI 下按屏取值反而容易和 WPF 的 DIP 空间对不上）。
            var sx = (phys.Right - phys.Left) / from.Width;
            var sy = (phys.Bottom - phys.Top) / from.Height;
            _boundsFromPhys = phys;
            _boundsToPhys = new NativeMethods.NativeRect
            {
                Left = phys.Left + (int)Math.Round((to.X - from.X) * sx),
                Top = phys.Top + (int)Math.Round((to.Y - from.Y) * sy),
                Right = phys.Left + (int)Math.Round((to.X - from.X + to.Width) * sx),
                Bottom = phys.Top + (int)Math.Round((to.Y - from.Y + to.Height) * sy)
            };
            _boundsFromDip = from;
            _boundsTo = to;
            _boundsLastDip = from;
            _boundsMs = ms;
            _boundsSymmetric = symmetric;
            _boundsClock = Stopwatch.StartNew();
            _boundsLastStepMs = -1000; // 首帧必须立刻下发
            _boundsTweening = true;
            SuppressShadowForTween();
            StartRenderHeartbeat(ms);
            System.Windows.Media.CompositionTarget.Rendering += OnBoundsRenderFrame;
            // 兜底驱动：只改原生窗口尺寸时，WPF 判定「没有内容要重绘」→ Rendering 事件不再逐帧触发，
            // 补间会卡在第一帧（实测 60ms 后窗口纹丝不动）。DispatcherTimer 在 DPI 缩放下可能 40ms 一拍，
            // 但足以让步进继续；两个驱动取先到者，同一帧重复 SetWindowPos 同值无害。
            if (_boundsTimer == null)
            {
                _boundsTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(15) };
                _boundsTimer.Tick += delegate { StepBounds(); };
            }
            _boundsTimer.Start();
        }

        private System.Windows.Threading.DispatcherTimer _boundsTimer;

        private void OnBoundsRenderFrame(object sender, EventArgs e)
        {
            StepBounds();
        }

        /// <summary>补间步进（两条驱动共用，幂等）。</summary>
        private void StepBounds()
        {
            if (!_boundsTweening) return;
            var elapsed = _boundsClock.ElapsedMilliseconds;
            // 节流：同一时刻只允许一次 SetWindowPos。
            // `CompositionTarget.Rendering` 与 15ms 的 DispatcherTimer 是两条驱动，再加上 SetWindowPos
            // 自身会强制整窗重新合成 → 又触发 Rendering，形成自激：实测每 3~4ms 就下发一次
            // （600 帧/秒级的整窗重合成，200% DPI 下把 UI 线程吃满）。代价不只是白烧 CPU——
            // 同期挂着的 WPF 动画（进组 / 退组的 48 DIP 横移）时钟被饿住，位移**冻结在起点 190ms
            // 然后一帧跳到终点**，观感就是「横移卡顿」（2026-12-03 逐帧取证：帧间隔 3~4ms、
            // 位移全程 48.0 不动，节流到 10ms 后立刻恢复 48→37→20→9.5→6→1.8→0 的逐帧推进）。
            // 末帧不受节流限制：p 到 1 仍要写终值。
            if (elapsed - _boundsLastStepMs < BoundsStepMinMs && elapsed < (long)_boundsMs) return;
            _boundsLastStepMs = elapsed;
            var p = elapsed / _boundsMs;
            if (p >= 1.0) p = 1.0;
            var k = (_boundsSymmetric ? MotionFx.SymEase : MotionFx.Ease).Ease(p);
            var x = Lerp(_boundsFromPhys.Left, _boundsToPhys.Left, k);
            var y = Lerp(_boundsFromPhys.Top, _boundsToPhys.Top, k);
            var w = Lerp(_boundsFromPhys.Right, _boundsToPhys.Right, k) - x;
            var h = Lerp(_boundsFromPhys.Bottom, _boundsToPhys.Bottom, k) - y;
            var hwnd = new WindowInteropHelper(_window).Handle;
            if (hwnd != IntPtr.Zero)
                NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
            // 托管层只记账（不写 Window 属性，免得触发 WPF 那套「只吃一轴」的尺寸应用）：落定 / 打断时用
            _boundsLastDip = new Rect(
                Lerp(_boundsFromDip.X, _boundsTo.X, k),
                Lerp(_boundsFromDip.Y, _boundsTo.Y, k),
                Lerp(_boundsFromDip.Width, _boundsTo.Width, k),
                Lerp(_boundsFromDip.Height, _boundsTo.Height, k));
            if (p >= 1.0)
            {
                StopBoundsTween(false);
                ApplyBounds(_boundsTo);
                OnBoundsSettled(_boundsTo);
            }
        }

        private static int Lerp(int from, int to, double k)
        {
            return (int)Math.Round(from + (to - from) * k);
        }

        private static double Lerp(double from, double to, double k)
        {
            return from + (to - from) * k;
        }

        /// <summary>停表。writeBack=true：把最后一帧几何写回托管层（被打断时用，正常落定自己会写终值）。</summary>
        private void StopBoundsTween(bool writeBack)
        {
            if (!_boundsTweening) return;
            _boundsTweening = false;
            System.Windows.Media.CompositionTarget.Rendering -= OnBoundsRenderFrame;
            if (_boundsTimer != null) _boundsTimer.Stop();
            StopRenderHeartbeat();
            RestoreShadowAfterTween();
            if (writeBack) ApplyBounds(_boundsLastDip);
        }

        // ---- 补间期间的渲染心跳 ----
        //
        // 只改原生窗口尺寸时，WPF 认为「没有内容要重绘」→ CompositionTarget.Rendering 不再逐帧触发，
        // 补间会卡在第一帧；DispatcherTimer 在 200% DPI 下只有 ~40ms 一拍（实测 60ms 才走 1~2 次），
        // 一样不够。给它一个不可见的持续动画（位移 0→0.01px，永不到头）把渲染循环按住，
        // Rendering 就恢复逐帧 —— 每帧只更新一次 GPU 变换，不触发内容重绘，成本可忽略。

        private System.Windows.Media.TranslateTransform _heartbeat;

        private void StartRenderHeartbeat(double ms)
        {
            var fe = _window != null ? _window.Content as FrameworkElement : null;
            if (fe == null) return;
            var tg = fe.RenderTransform as System.Windows.Media.TranslateTransform;
            if (tg == null)
            {
                tg = new System.Windows.Media.TranslateTransform();
                fe.RenderTransform = tg;
            }
            _heartbeat = tg;
            var anim = new DoubleAnimation(0, 0.01, TimeSpan.FromMilliseconds(Math.Max(1, ms)))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            tg.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, anim);
        }

        private void StopRenderHeartbeat()
        {
            if (_heartbeat == null) return;
            _heartbeat.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, null);
            _heartbeat.X = 0;
            _heartbeat = null;
        }

        // ---- 补间期间的阴影抑制 ----
        //
        // 根 Border 挂着 DropShadowEffect：窗口每变一次尺寸，WPF 都要重绘整层阴影（200% DPI 下尤其贵），
        // 15ms 的驱动节拍被拖成 30~50ms，补间看着就是「卡两下再跳完」。补间期间临时摘掉阴影，落定再挂回。

        private FrameworkElement _shadowHost;
        private System.Windows.Media.Effects.Effect _savedShadow;

        private void SuppressShadowForTween()
        {
            if (_shadowHost != null) return;
            _shadowHost = FindShadowHost(_window.Content as DependencyObject);
            if (_shadowHost == null) return;
            _savedShadow = _shadowHost.Effect;
            _shadowHost.Effect = null;
        }

        private void RestoreShadowAfterTween()
        {
            if (_shadowHost == null) return;
            _shadowHost.Effect = _savedShadow;
            _shadowHost = null;
            _savedShadow = null;
        }

        private static FrameworkElement FindShadowHost(DependencyObject root)
        {
            if (root == null) return null;
            var fe = root as FrameworkElement;
            if (fe != null && fe.Effect != null) return fe;
            var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var found = FindShadowHost(System.Windows.Media.VisualTreeHelper.GetChild(root, i));
                if (found != null) return found;
            }
            return null;
        }

        private void StopBoundsTween()
        {
            StopBoundsTween(true);
        }

        /// <summary>四轴一起写本地值（同一 tick 内连续赋值，布局只跑一次，两轴都生效）。</summary>
        private void ApplyBounds(Rect r)
        {
            _window.Left = r.X;
            _window.Top = r.Y;
            _window.Width = r.Width;
            _window.Height = r.Height;
        }

        private static bool HasNaN(Rect r)
        {
            return double.IsNaN(r.X) || double.IsNaN(r.Y) || double.IsNaN(r.Width) || double.IsNaN(r.Height);
        }

        /// <summary>补间落定。工具模式：钉住目标高（MinHeight 经 WM_GETMINMAXINFO 钳制一切 SetWindowPos）。
        /// 退出模式：交回 SizeToContent 自适应（列表/工具视图的高度仍由内容决定）。</summary>
        private void OnBoundsSettled(Rect to)
        {
            if (_toolSizeMode)
            {
                // 不能在补间开始就设 MinHeight：会钳掉中间帧，增长动画直接跳变
                _window.MinHeight = to.Height;
                return;
            }
            // 交回 SizeToContent 之前先把「收缩后待清」的列表清掉：那一刻窗口按内容重量一次，
            // 列表还挂着就会把窗口又撑回去（实测一帧回弹 = 退出时列表滞留一闪）。
            if (_view != null) _view.CommitPendingCollapse();
            _window.SizeToContent = SizeToContent.Height;
            _window.Height = double.NaN;
            AuditSummonHeight(); // 落定后复核：窗口高必须等于内容自然高
        }

        /// <summary>瞬间还原（无动画）：藏窗或窗口不可见时使用，保证位置记忆不被放大尺寸污染。</summary>
        private void SnapRestoreBounds()
        {
            StopBoundsTween(); // 补间途中被打断（藏窗 / NaN 兜底）：就地停表，下面直接写终值
            foreach (var prop in BoundsProps) _window.BeginAnimation(prop, null);
            _window.MinHeight = 0; // 撤掉工具尺寸防线，否则启动器高度被钉死
            _window.Left = _toolRestoreBounds.Left;
            _window.Top = _toolRestoreBounds.Top;
            _window.Width = _toolRestoreBounds.Width;
            _window.SizeToContent = SizeToContent.Height;
            _window.Height = double.NaN;
            _toolSizeMode = false;
        }

        private void HideSummon()
        {
            HideSummon(true, null);
        }

        private void HideSummon(bool restoreFocus)
        {
            HideSummon(restoreFocus, null);
        }

        /// <summary>
        /// restoreFocus=false：藏窗后不把焦点还给呼出前的窗口（如焦点要转交给随后打开的独立窗口）。
        /// afterHide：壳**真正隐藏**（淡出动画结束）后才执行的后续动作。独立窗口必须挂在这里开——
        /// 壳是 Topmost 且此刻仍是前台，提前 Show 会让新窗口先成为前台、随即被壳的隐藏/焦点恢复压到后面（diff 实测踩过）。
        /// </summary>
        private void HideSummon(bool restoreFocus, Action afterHide)
        {
            HideSummon(restoreFocus, afterHide, false);
        }

        /// <summary>
        /// instant=true：跳过 100ms 淡出，直接隐藏后再执行 afterHide。
        /// <para>
        /// 🔴 **切到另一个窗口必须用 instant**（2026-12-07 逐帧实测）：淡出期间壳是半透明的，
        /// 后台窗口的文字会透过壳显出来糊成一片（实测 151ms 那一帧：列表 + 后台文字重叠），
        /// 紧接着壳消失、新窗口才出现 —— 用户看到的就是「设置窗打开时闪一下」。
        /// 呼出壳淡出只对「收起回桌面」有意义，切窗口场景纯粹是负面。
        /// </para>
        /// </summary>
        private void HideSummon(bool restoreFocus, Action afterHide, bool instant)
        {
            // 前台正在转交给独立窗口：此时壳是被新窗「顶掉」的，中途淡出会让后台窗口透出来
            // 糊成一片，必须直切（与切窗口用 instant 同一条理由）。
            if (_instantHideOnce) instant = true;
            if (afterHide != null) _afterHide = afterHide;
            if (!restoreFocus) _skipFocusRestoreOnce = true;
            if (_window == null || !_window.IsVisible)
            {
                // 壳没显示：没有隐藏过程可等，直接执行后续动作（并清掉本次焦点标记，避免残留到下一次藏窗）
                _skipFocusRestoreOnce = false;
                RunAfterHide();
                return;
            }
            // 已在收起流程中：本次调用的 skip/afterHide 交给进行中的那次消费。
            // 这里绝不能清 _skipFocusRestoreOnce——新窗口 Activate 会让壳触发 Deactivated → HideSummon()，
            // 清掉标记后收尾就会把呼出前的窗口抢回前台，新窗口被压到后面。
            if (_hiding) return;
            var sw = Stopwatch.StartNew();
            _hiding = true;

            // 高度过渡若正在跑（列表 0↔N）：先定格回自然高度，免得半截高度被位置记忆落盘
            SnapWindowHeight();

            // 动作面板是独立 Popup HWND，不随主窗隐藏而消失，必须显式关（否则藏窗后面板残留屏幕）
            _view.ExitActionMode();
            _vscView.ExitActionMode();
            _formatView.ExitActionMode();
            _encodeView.ExitActionMode();
            _cronView.ExitActionMode();
            _regexView.ExitActionMode();

            // 工具尺寸模式下藏窗：不当场还原（760×560 瞬缩 640×420 的跳变会被看见）——
            // 保持原样淡出，Hide 之后再瞬间还原（CompleteHide）；落盘直接用还原点
            if (_toolSizeMode)
                SaveRestorePosition();
            else
                // 位置记忆（沿用 v1 的 windowBounds 键；2026-11-09 起同步写目标屏偏移）
                SavePosition();

            var ms = instant ? 0 : GetTokenDouble("Motion.HideMs");
            if (ms > 0)
            {
                // 淡出完成后才真正隐藏（BeginAnimation 不阻塞，直接 Hide 会让动画形同虚设）
                var anim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new QuadraticEase() };
                anim.Completed += (sender, e) => CompleteHide(sw);
                _window.BeginAnimation(UIElement.OpacityProperty, anim);
                return;
            }
            CompleteHide(sw);
        }

        private void CompleteHide(Stopwatch sw)
        {
            _window.BeginAnimation(UIElement.OpacityProperty, null);
            // 🔴 隐藏时把不透明度留在 0，不要复位成 1（2026-12-07 第十五轮逐帧实证）：
            // DWM 会缓存窗口隐藏前的最后一张合成表面，下次 Show 时在 WPF 提交新帧之前先把它显示出来。
            // 普通收起是淡出到 0 再隐藏，缓存表面是透明的，看不出问题；但 instant 隐藏（切设置窗 /
            // 工作流编辑器）前 Opacity 仍是 1，缓存的就是**完全不透明的上一轮画面**——
            // 用户下次呼出时先闪一帧「上次的搜索词 + 列表」，然后才变空。
            // 归零后缓存表面透明，正好与 ShowShell 里的 Opacity=0 起淡入衔接。
            _window.Opacity = 0;
            UnparkRegion(); // 万一遮挡还没解除就收起（80ms 内按了 Esc），别把空区域留到下次呼出
            _window.Hide();
            _hasHiddenOnce = true;
            // 隐藏后才清列表 / 停延迟计时器：淡出途中清会让窗口突然缩高，隐藏后清则一帧都不落
            _view.PrepareForHide();
            // 窗口已不可见，此刻瞬间还原尺寸模式（用户看不到缩放）
            if (_toolSizeMode) SnapRestoreBounds();
            else NormalizeSummonGeometry(); // 收起后不留 Manual/固定高度，下次呼出从空态尺寸开始
            _hiding = false;

            // 焦点恢复（验证 + 重试 + 全程打点）
            if (_capturedForeground)
            {
                _capturedForeground = false;
                var target = _capturedTarget;
                _capturedTarget = IntPtr.Zero;
                if (_skipFocusRestoreOnce) _skipFocusRestoreOnce = false; // 焦点转交给新打开的独立窗口
                else Foreground.Restore(target);
            }

            sw.Stop();
            Logger.Info("summon hide elapsed=" + sw.ElapsedMilliseconds + "ms");

            // 剪贴板回填：必须在焦点恢复之后才写——否则用户按 Ctrl+V 会粘回自己
            FlushPendingWriteBack();

            // 壳已彻底隐藏，此刻才适合打开接管焦点的独立窗口
            RunAfterHide();
        }

        /// <summary>执行并清空 afterHide 回调；同时清掉未消费的焦点标记（壳没显示/无捕获时标记会残留）。</summary>
        private void RunAfterHide()
        {
            _skipFocusRestoreOnce = false;
            var action = _afterHide;
            _afterHide = null;
            if (action == null) return;
            try { action(); }
            catch (Exception ex) { Logger.Error("after-hide action failed: " + ex.Message); }
        }

        /// <summary>
        /// 呼出定位（2026-11-09 改造：跟随鼠标所在屏）。
        /// 新配置：目标屏 = 鼠标所在屏，位置 = 该屏工作区原点 + 记忆偏移（v2.summonOffsetX/Y，DIP）；
        /// 旧配置（偏移字段为 NaN，尚未迁移）：按旧绝对坐标口径定位一次，首次 SavePosition 即写入偏移字段，
        /// 之后开始跟随。两种口径最终都钳进目标屏工作区（收窄到单屏，窗口不再骑缝虚拟桌面）。
        /// </summary>
        /// <summary>
        /// 呼出落位（2026-11-10 全程物理像素）：鼠标所在屏工作区 + 记忆偏移（DIP × 目标屏 Scale）→ SetWindowPos 直接落位。
        /// 不能用 WPF 的 Left/Top：它按「窗口当前所在屏」的 DPI 折算，跨屏 DPI 切换时一定偏
        /// （混合 DPI 下表现为高分辨率屏跑左下角、低分辨率屏整窗看不见）。
        /// </summary>
        private void EnsureOnScreen()
        {
            var hwnd = new WindowInteropHelper(_window).EnsureHandle();
            if (hwnd == IntPtr.Zero) { EnsureOnScreenLegacy(); return; }
            var p = ComputeSummonPlacement();
            if (!p.Valid) { EnsureOnScreenLegacy(); return; }
            PlacePhysical(hwnd, p.Left, p.Top, (int)Math.Round(p.Width));
        }

        /// <summary>
        /// 呼出瞬间把窗口区域裁成空（什么都不画），首帧渲染完再恢复。
        /// <para>
        /// 为什么要这么做：Show() 到 WPF 提交首帧之间有几十毫秒，这期间屏幕上是 DWM 缓存的旧表面
        /// （上一轮的搜索词 + 结果列表）。把窗口挪到屏幕外能遮住，但实测屏外渲染会被节流到 150ms 一帧；
        /// 裁成空区域窗口仍在屏内，WPF 照常按帧渲染，用户却看不到任何东西。
        /// </para>
        /// </summary>
        private void ParkRegion(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            var rgn = NativeMethods.CreateRectRgn(0, 0, 0, 0);
            if (rgn == IntPtr.Zero) return;
            if (NativeMethods.SetWindowRgn(hwnd, rgn, true) == 0) NativeMethods.DeleteObject(rgn); // 失败时区域没被接管
            else _parkedRegion = true;
        }

        private void UnparkRegion()
        {
            if (!_parkedRegion || _window == null) return;
            _parkedRegion = false;
            var hwnd = new WindowInteropHelper(_window).Handle;
            if (hwnd != IntPtr.Zero) NativeMethods.SetWindowRgn(hwnd, IntPtr.Zero, true);
        }

        private bool _parkedRegion;

        /// <summary>壳被真正隐藏过（DWM 里因此留下了「上一次的表面」）。首次显示不必遮。</summary>
        private bool _hasHiddenOnce;

        /// <summary>呼出落位的目标矩形（物理像素，高度不管）。只做计算与打点，不动窗口。</summary>
        private struct SummonPlacement
        {
            public double Left, Top, Width;
            public bool Valid;
        }

        private SummonPlacement ComputeSummonPlacement()
        {
            var result = new SummonPlacement();
            var screen = ScreenLayout.CursorScreen();
            if (!screen.Available) return result;

            var scale = screen.Scale > 0 ? screen.Scale : 1.0;
            var widthDip = _window.Width;
            if (double.IsNaN(widthDip) || widthDip <= 0) widthDip = 640;
            var widthPx = (int)Math.Round(widthDip * scale);

            // 默认位：目标屏内水平居中 + 垂直上 1/3
            var centerLeft = screen.Work.Left + (screen.Work.Width - widthPx) / 2.0;
            var defaultTop = screen.Work.Top + screen.Work.Height / 3.0;

            double left, top;
            string source;
            double offsetX, offsetY;
            if (_config.TryGetSummonOffset(screen.Key, out offsetX, out offsetY))
            {
                left = screen.Work.Left + offsetX * scale;
                top = screen.Work.Top + offsetY * scale;
                // 记忆是「这块屏 + 这个分辨率」下的（键含整屏物理尺寸），理论上必然装得下；
                // 但显示器排列/任务栏变化会让它越界。越界就退回默认居中位，而不是让它骑在屏幕边缘
                // ——那正是「右侧留白小于左侧」这个观感的来源。
                if (left < screen.Work.Left || left + widthPx > screen.Work.Right + 1)
                {
                    left = centerLeft; top = defaultTop; source = "memory-oob->default";
                }
                else source = "memory";
            }
            else
            {
                // 无该屏记忆（首次运行 / 换屏 / 旧语义作废）→ 默认位。历史 windowBounds 是 DIP 口径，
                // 不能当物理像素沿用（scale≠1 时偏到左上），位置记忆从首次收起重新建立。
                left = centerLeft;
                top = defaultTop;
                source = "default";
            }

            var clamped = ScreenLayout.ClampIntoWork(screen.Work, left, top, widthPx, 80 * scale, 120 * scale);
            result.Left = clamped.Item1;
            result.Top = clamped.Item2;
            result.Width = widthPx;
            result.Valid = true;
            Logger.Info("summon place [" + source + "] key=" + screen.Key
                + " work=" + (int)screen.Work.Left + "," + (int)screen.Work.Top
                + " " + (int)screen.Work.Width + "x" + (int)screen.Work.Height
                + " scale=" + scale.ToString("0.##")
                + " -> " + (int)clamped.Item1 + "," + (int)clamped.Item2 + " w=" + widthPx);
            return result;
        }

        /// <summary>取不到显示器信息时的兜底：旧虚拟桌面 DIP 口径（单屏场景等价）。</summary>
        private void EnsureOnScreenLegacy()
        {
            var left = _config.BoundsX;
            var top = _config.BoundsY;
            var virtualLeft = SystemParameters.VirtualScreenLeft;
            var virtualTop = SystemParameters.VirtualScreenTop;
            var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
            var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;
            if (double.IsNaN(left) || left < virtualLeft - 8 || left > virtualRight - 80)
                left = (SystemParameters.WorkArea.Width - _window.Width) / 2 + virtualLeft;
            if (double.IsNaN(top) || top < virtualTop - 8 || top > virtualBottom - 80)
                top = SystemParameters.WorkArea.Height / 3 + virtualTop;
            _window.Left = left;
            _window.Top = top;
        }

        // 最近一次呼出落位的期望物理矩形（只有 x/y/width；高度交给 SizeToContent 自管）。
        // 跨屏 DPI 切换时 WPF 会按系统建议矩形重排——建议矩形按「新旧 DPI 比」缩放**当前**尺寸，
        // 而我们的尺寸已按**目标屏** DPI 预折算过，再缩一次必错（rc9 真机：200% 主屏 → 100% 副屏
        // 被缩半，640px 变 320px，表现为「搜索栏很小且不居中」）。所以 DPI 变更后必须连尺寸一起钉回。
        private bool _placedValid;
        private int _placedX, _placedY, _placedW;

        /// <summary>
        /// 物理像素落位。必须**先挪位置、再设尺寸**：挪到目标屏会让 HWND 的 DPI 先切过去，
        /// 随后的尺寸设置才落在目标屏 DPI 上；若先设好尺寸再挪，尺寸会被建议矩形按 DPI 比例再缩一次。
        /// 落位后两拍 + DpiChanged 钩子把期望矩形钉回（WPF 应用建议矩形的时机不定，见 ReapplyPlacedRect）。
        /// </summary>
        private void PlacePhysical(IntPtr hwnd, double left, double top, int widthPx)
        {
            _placedX = (int)Math.Round(left);
            _placedY = (int)Math.Round(top);
            _placedW = widthPx;
            _placedValid = true;
            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, _placedX, _placedY, 0, 0,
                NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate | NativeMethods.SwpNoSize);
            ReapplyPlacedRect(hwnd);
            SettlePlacement(hwnd, 0);
            SettlePlacement(hwnd, 200); // DPI 变更回调异步：第二拍兜住
        }

        private void SettlePlacement(IntPtr hwnd, int delayMs)
        {
            if (delayMs <= 0)
            {
                Dispatcher.BeginInvoke(new Action(delegate { ReapplyPlacedRect(hwnd); }),
                    System.Windows.Threading.DispatcherPriority.Loaded);
                return;
            }
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
            timer.Tick += delegate { timer.Stop(); ReapplyPlacedRect(hwnd); };
            timer.Start();
        }

        /// <summary>把期望矩形（x/y/width）钉回；高度沿用当前实际值。宽度与期望差 &gt;1px 记日志（DPI 重排错比例的信号）。</summary>
        private void ReapplyPlacedRect(IntPtr hwnd)
        {
            if (!_placedValid || hwnd == IntPtr.Zero || _window == null || _toolSizeMode) return;
            Rect actual;
            if (!ScreenLayout.TryGetWindowRect(hwnd, out actual) || actual.Width <= 0 || actual.Height <= 0) return;
            var widthOff = Math.Abs(actual.Width - _placedW) > 1;
            var posOff = (int)actual.Left != _placedX || (int)actual.Top != _placedY;
            if (!widthOff && !posOff) return;
            if (widthOff)
                Logger.Info("place rescale corrected: actual w=" + (int)actual.Width + " expected=" + _placedW);
            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, _placedX, _placedY, _placedW, (int)actual.Height,
                NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
        }

        /// <summary>
        /// 位置记忆落盘：偏移按「相对所在屏工作区原点」的 DIP 记（还原时乘目标屏 Scale），
        /// 同时沿用 v1 的 windowBounds 绝对坐标键。读取窗口物理矩形换算，不用 WPF 的 Left/Top。
        /// </summary>
        private void SavePosition()
        {
            var hwnd = _window != null ? new WindowInteropHelper(_window).Handle : IntPtr.Zero;
            var screen = ScreenLayout.ScreenForWindow(hwnd);
            Rect physical;
            if (!ScreenLayout.TryGetWindowRect(hwnd, out physical) || physical.Width <= 0)
            {
                _config.SaveBounds(_window.Left, _window.Top, _window.ActualWidth, _window.ActualHeight);
                return;
            }
            var scale = screen.Available && screen.Scale > 0 ? screen.Scale : 1.0;
            SavePositionFromDip(new Rect(physical.Left / scale, physical.Top / scale,
                physical.Width / scale, physical.Height / scale), screen);
        }

        /// <summary>工具尺寸模式下的落盘：窗口当前是放大态，必须用还原点（DIP）。</summary>
        private void SaveRestorePosition()
        {
            var hwnd = _window != null ? new WindowInteropHelper(_window).Handle : IntPtr.Zero;
            SavePositionFromDip(_toolRestoreBounds, ScreenLayout.ScreenForWindow(hwnd));
        }

        private void SavePositionFromDip(Rect dipBounds, ScreenInfo screen)
        {
            var dipWork = ScreenLayout.WorkAreaDip(screen);
            if (!dipWork.IsEmpty)
                _config.SaveSummonOffset(screen.Key, dipBounds.Left - dipWork.Left, dipBounds.Top - dipWork.Top);
            _config.SaveBounds(dipBounds.Left, dipBounds.Top, dipBounds.Width, dipBounds.Height);
        }

        // ---- 剪贴板历史（M3，C1-C4 + S9）----

        /// <summary>列表里选中一条：先收起（含焦点恢复），再由 CompleteHide 触发写回。</summary>
        private void OnClipboardSelectRequested(ClipRecord record)
        {
            if (record == null) return;
            _pendingWriteBack = record;
            if (_window != null && _window.IsVisible) HideSummon();
            else FlushPendingWriteBack(); // 兜底：窗口已收起（如 --debug 场景）
        }

        /// <summary>把待回填记录写入剪贴板。时序硬性要求：必须在焦点恢复之后（见 §6）。</summary>
        private void FlushPendingWriteBack()
        {
            var record = _pendingWriteBack;
            _pendingWriteBack = null;
            if (record == null || _clipHistory == null) return;
            var error = _clipHistory.WriteBack(record);
            if (error != null)
            {
                Logger.Error("clipboard writeback failed: " + error);
                _tray.ShowBubble("PyTools", error);
                return;
            }
            Logger.Info("clipboard writeback ok: " + record.KindLabel);
            if (_clipView != null) _clipView.OnHistoryChanged();
        }

        /// <summary>剪贴板监听回调（UI 线程）：隐私过滤 → 去重 → 落盘 → 刷新视图。</summary>
        private void OnClipboardUpdate(IDataObject data)
        {
            if (_clipHistory == null) return;
            if (_clipHistory.InSelfWriteWindow)
            {
                Logger.Debug("clipboard update ignored (self write)");
                return;
            }
            _clipHistory.PrivacyFilter = _config.ClipboardPrivacyFilter;
            string skipReason;
            var record = _clipHistory.Capture(data, out skipReason);
            if (record == null)
            {
                if (skipReason != null && skipReason != "duplicate") Logger.Debug("clipboard skipped: " + skipReason);
                return;
            }
            Logger.Info("clipboard captured: " + record.KindLabel);
            if (_clipView != null) _clipView.OnHistoryChanged();
        }

        /// <summary>
        /// 应用剪贴板直呼热键（设置窗口调用）。返回 null = 成功，否则错误文案。
        /// key 由程序生成或用户录制；Win 组合只能由程序生成（WPF 录制不到 Win+V 的 V 键）。
        /// </summary>
        private string ApplyClipboardHotkey(string newHotkey, bool enabled)
        {
            var key = (newHotkey ?? "").Trim();
            if (enabled && key.Length == 0) return "请先按下一个组合键，或点右侧「Win+V」";

            uint mods, vk; string parseError;
            if (enabled && !HotkeyParser.TryParse(key, out mods, out vk, out parseError)) return parseError;

            // 与主热键相同：先判定，不交给系统报 1409（文案更有用）
            if (enabled && string.Equals(key, _config.Hotkey, StringComparison.OrdinalIgnoreCase))
                return "不能与主热键相同";

            if (_clipboardRegistered && _hotkeyHwnd != IntPtr.Zero)
            {
                NativeMethods.UnregisterHotKey(_hotkeyHwnd, HotkeyIdClipboard);
                _clipboardRegistered = false;
            }

            if (enabled)
            {
                int errorCode;
                if (!RegisterHotkey(HotkeyIdClipboard, key, out errorCode))
                {
                    // 回滚：恢复原已注册的热键
                    if (_config.ClipboardHotkeyEnabled && !string.IsNullOrEmpty(_config.ClipboardHotkey))
                        _clipboardRegistered = RegisterHotkey(HotkeyIdClipboard, _config.ClipboardHotkey);
                    return DescribeHotkeyFailure(key, errorCode);
                }
                _clipboardRegistered = true;
            }

            _config.ClipboardHotkey = key;
            _config.ClipboardHotkeyEnabled = enabled;
            _config.Save();
            return null;
        }

        private static string DescribeHotkeyFailure(string key, int errorCode)
        {
            if (errorCode == NativeMethods.ErrorHotkeyAlreadyRegistered)
            {
                if (key.IndexOf("Win+", StringComparison.OrdinalIgnoreCase) == 0)
                {
                    return "已被系统或其他程序占用：Win10 1809+ 的系统剪贴板历史会占 Win+V，"
                         + "可在「设置 → 系统 → 剪贴板」关闭后重试，或改用其他组合键";
                }
                return "已被系统或其他程序占用，请换一个组合键";
            }
            if (errorCode == -1) return "组合键格式不受支持";
            return "注册失败（错误码 " + errorCode + "）";
        }

        // ---- 启动器（M2a）----

        private void OnAppsUpdated()
        {
            // 重扫完成后，呼出中的列表按当前查询刷新
            if (_view != null) _view.OnAppsReplaced();
        }

        /// <summary>
        /// 动作型条目「格式化剪贴板」：静默执行（不弹窗、不切视图）——读剪贴板 → 自动识别
        /// JSON/XML → 固定 2 空格格式化 → 写回 → 托盘气泡报结果；失败同样走气泡（M4 定案）。
        /// </summary>
        private void RunFormatClipboardAction()
        {
            HideSummon(); // 动作语义：窗口都不闪一下，收起后气泡反馈
            string input;
            try { input = Clipboard.GetText(); }
            catch (Exception ex)
            {
                _tray.ShowBubble("格式化剪贴板", "读取剪贴板失败：" + ex.Message);
                return;
            }
            if (string.IsNullOrWhiteSpace(input))
            {
                _tray.ShowBubble("格式化剪贴板", "剪贴板没有内容");
                return;
            }
            try
            {
                var result = StructuredFormats.Process(input, "format", "auto", "2");
                Clipboard.SetText(result.Output);
                var name = result.Format == "json" ? "JSON" : "XML";
                _tray.ShowBubble("格式化剪贴板",
                    "已格式化并写回（" + name + "，" + input.Length + " → " + result.Output.Length + " 字符）");
            }
            catch (FormatException err)
            {
                _tray.ShowBubble("格式化剪贴板", err.Message);
            }
            catch (Exception ex)
            {
                _tray.ShowBubble("格式化剪贴板", "写回剪贴板失败：" + ex.Message);
            }
        }

        private void OnScanFinished()
        {
            var count = _index.Apps.Count;
            Logger.Info("scan finished, apps=" + count);
            if (_bubbleNextScan)
            {
                _bubbleNextScan = false;
                _tray.ShowBubble("PyTools", "重新扫描完成：" + count + " 个应用");
            }
        }

        /// <summary>
        /// 绝对路径行执行（2026-11-30 第二版「列表即动作」）：按行的 Kind 分发，不再走动作面板。
        /// 目录在资源管理器展开；文件交默认程序；「所在目录」用 explorer /select 选中文件；
        /// 两个终端项复用 TerminalLauncher（与应用动作同一实现）；「路径不存在」那行落到父目录。
        /// 一律成功才收窗，失败弹 toast 留在原地让用户换一行按。
        ///
        /// 资源管理器分支（2026-12-01）一律挂到 afterHide + OpenExplorer：explorer 的窗口由已在运行
        /// 的 shell 建，拿不到本进程的前台授权，壳还是 Topmost 前台时开出来的窗口只能排到 Z 序底部
        /// （用户反馈「打开的文件资源浏览器会出现在底下」）。壳真正隐藏后再开，并由 OpenExplorer
        /// 自己把那个窗口抢到前台。
        /// </summary>
        /// <summary>
        /// 收藏行执行（2026-12-01，2.4.0 P0）：建库 / 进组 / 改配置 / 清理死链 / 打开条目。
        /// 打开条目与路径行同口径：目录 → 资源管理器（打开后抢前台），文件 → 默认程序；
        /// 一律不提供「新窗口打开」。
        /// </summary>
        private void RunFavoriteRow(AppEntry entry)
        {
            if (Favorites.IsKind(entry, Favorites.BrowseId))
            {
                // 主搜索入口行：切到收藏清单态（组列表），打字即过滤
                Logger.Info("favorites mode enter");
                _view.EnterFavoritesMode("");
                return;
            }
            if (Favorites.IsKind(entry, Favorites.KindNew))
            {
                OpenFavoriteWindow(null);
                return;
            }
            if (Favorites.IsKind(entry, Favorites.KindOpenGroup))
            {
                var group = _favorites.Find(entry.GroupName);
                if (group == null) { _view.ShowToast("收藏夹不存在：" + entry.GroupName); return; }
                Logger.Info("favorites enter " + group.Name + " filter=" + entry.Args);
                _view.EnterFavoriteGroup(group, entry.Args); // 组名后的过滤词一并带入（「素材 图标」一步到位）
                return;
            }
            if (Favorites.IsKind(entry, Favorites.KindEditGroup))
            {
                OpenFavoriteWindow(_favorites.Find(entry.GroupName));
                return;
            }
            if (Favorites.IsKind(entry, Favorites.KindCleanup))
            {
                var group = _favorites.Find(entry.GroupName);
                if (group == null) return;
                var removed = _favorites.CleanupDead(group);
                try { _favorites.Save(); }
                catch (Exception ex) { Logger.Error("favorites cleanup save failed: " + ex.Message); }
                Logger.Info("favorites cleanup " + group.Name + " removed=" + removed);
                _view.OnFavoritesChanged();
                _view.ShowToast("已清理 " + removed + " 项失效路径");
                return;
            }
            if (Favorites.IsKind(entry, Favorites.KindItem)) OpenFavoriteItem(entry);
        }

        private void OpenFavoriteItem(AppEntry entry)
        {
            var path = entry.Path;
            bool isDir, isFile;
            try
            {
                isDir = Directory.Exists(path);
                isFile = File.Exists(path);
            }
            catch { isDir = false; isFile = false; }

            if (!isDir && !isFile) { _view.ShowToast("路径不存在：" + path); return; }

            Logger.Info("favorites open " + path + (isDir ? " (dir)" : " (file)"));
            // 壳隐藏后再开：Topmost 前台壳会把新开的窗口压到底层（同路径行，2026-12-01）
            HideSummon(false, delegate
            {
                bool ok;
                if (isFile)
                {
                    // 文件走系统默认程序（ShellExecute，同路径行 OpenItem 口径）；
                    // 「在资源管理器中显示」保留在条目动作（fav-reveal）里
                    ok = ShellWindows.OpenItem(path);
                }
                else
                {
                    // 目录：资源管理器打开（无「选中」语义）
                    ok = ShellWindows.OpenExplorer(path, false);
                }
                if (!ok) Logger.Error("favorites open failed: " + path);
            });
        }

        /// <summary>打开收藏夹配置窗（group 为 null 时新建）。先隐藏呼出壳，否则独立窗被 Topmost 壳压住。</summary>
        private void OpenFavoriteWindow(FavoriteGroup group)
        {
            Logger.Info("favorites window open " + (group != null ? group.Name : "<new>"));
            HideSummon(false, delegate
            {
                FavoriteWindow.Open(_favorites, group, delegate(FavoriteGroup saved)
                {
                    Logger.Info("favorites window saved " + saved.Name + " items=" + saved.Items.Count);
                    _view.OnFavoritesChanged();
                });
            });
        }

        /// <summary>
        /// 窗口排布动作执行（2026-12-01 P0）。目标 = 呼出前焦点窗口（EnterWindowsMode 时已持有）。
        /// Precheck 在壳还开着时拦（提权 / 全屏 / 无快照 / 已关闭——失败能 toast 留在原地）；
        /// 落位走 afterHide：壳真正隐藏、焦点恢复给目标窗口之后再 SetWindowPos（几何不影响焦点）。
        /// </summary>
        private void RunWindowArrangeAction(string actionId)
        {
            var hwnd = _view.WindowsTarget;
            var reject = WindowArrange.Precheck(actionId, hwnd);
            if (reject != null)
            {
                Logger.Info("win arrange reject " + actionId + ": " + reject);
                _view.ShowToast(reject);
                return;
            }
            Logger.Info("win arrange " + actionId + " target=0x" + hwnd.ToString("X"));
            HideSummon(true, delegate
            {
                var error = WindowArrange.Execute(actionId, hwnd);
                if (error != null) Logger.Error("win arrange failed: " + actionId + " " + error);
            });
        }

        private void RunPathRow(AppEntry entry)
        {
            var target = PathQuery.TargetOf(entry);
            var error = (string)null;
            string explorerTarget = null;   // 非空 = 走「资源管理器打开」，延后到壳隐藏后执行
            var explorerSelect = false;

            try
            {
                if (PathQuery.IsKind(entry, PathQuery.KindFile))
                {
                    if (!File.Exists(target)) { _view.ShowToast("路径不存在：" + target); return; }
                    if (!ShellWindows.OpenItem(target)) error = "打开失败：" + target;
                }
                else if (PathQuery.IsKind(entry, PathQuery.KindFileDir))
                {
                    // Path 存的是文件本身（TargetPath 是它所在目录）：优先在资源管理器里选中该文件
                    var file = entry.Path;
                    if (!string.IsNullOrEmpty(file) && File.Exists(file)) { explorerTarget = file; explorerSelect = true; }
                    else if (Directory.Exists(target)) explorerTarget = target;
                    else { _view.ShowToast("目录不存在：" + target); return; }
                }
                else if (PathQuery.IsKind(entry, PathQuery.KindCmd)) error = TerminalLauncher.OpenCmd(target);
                else if (PathQuery.IsKind(entry, PathQuery.KindPowershell)) error = TerminalLauncher.OpenPowerShell(target);
                else
                {
                    // dir / missing-dir：都在资源管理器里打开目录
                    if (!Directory.Exists(target)) { _view.ShowToast("目录不存在：" + target); return; }
                    explorerTarget = target;
                }
            }
            catch (Exception ex) { error = "打开失败：" + ex.Message; }

            if (error != null) { _view.ShowToast(error); return; }

            if (explorerTarget != null)
            {
                var open = explorerTarget;
                var select = explorerSelect;
                Logger.Info("path row " + entry.CommandArg + " " + open + (select ? " (select)" : ""));
                HideSummon(false, delegate
                {
                    // 失败只能落日志：壳已隐藏，toast 用户看不见（存在性已在上面挡过，这里只剩极端竞态）
                    if (!ShellWindows.OpenExplorer(open, select)) Logger.Error("path row open failed: " + open);
                });
                return;
            }

            Logger.Info("path row " + entry.CommandArg + " " + target);
            // restoreFocus=false：刚打开的窗口应留前台，不把呼出前的窗口抢回来
            HideSummon(restoreFocus: false);
        }

        private void OnLaunchRequested(AppEntry entry)
        {
            // 内置命令条目（M4 工具入口）：按 Kind 切视图或执行动作，不当作文件启动
            if (entry != null && entry.IsCommand)
            {
                if (string.Equals(entry.CommandId, PathQuery.CommandId, StringComparison.OrdinalIgnoreCase))
                {
                    RunPathRow(entry); // 绝对路径条目（2026-11-30 第二版：每个动作一行，回车即执行）
                    return;
                }
                if (Favorites.IsFavEntry(entry))
                {
                    RunFavoriteRow(entry); // 收藏行（2.4.0 P0）
                    return;
                }
                if (string.Equals(entry.CommandId, "web-open", StringComparison.OrdinalIgnoreCase))
                {
                    // 网页搜索 / URL 直开（2026-11-19）：URL 由 View 或 WebSearch 预先拼好放在 CommandArg
                    Logger.Info("web-open " + entry.CommandArg);
                    var webError = WebSearch.Open(entry.CommandArg);
                    if (webError != null) { _view.ShowToast(webError); return; }
                    // restoreFocus=false：不把呼出前的窗口抢回前台，否则刚启动/激活的浏览器
                    // 会被压回后台（2026-11-19 用户反馈「浏览器打开后自动切回原前台」）
                    HideSummon(restoreFocus: false);
                    return;
                }
                if (string.Equals(entry.CommandId, "tools", StringComparison.OrdinalIgnoreCase))
                {
                    _view.EnterToolListMode(); // 工具列表模式（2026-11-06，v1 tools 命令同款）
                    return;
                }
                if (string.Equals(entry.CommandId, "settings", StringComparison.OrdinalIgnoreCase))
                {
                    // 打字打开设置：**先把前台交给设置窗再藏壳**（顺序理由见 OpenSettingsByHandoff）
                    Logger.Info("settings open from launcher");
                    OpenSettingsByHandoff(null);
                    return;
                }
                if (string.Equals(entry.CommandId, WorkflowCatalog.BrowseId, StringComparison.OrdinalIgnoreCase))
                {
                    // 主搜索入口行：切到工作流清单态（首行是管理项，其余是可运行的流程）
                    Logger.Info("workflow mode enter");
                    _view.EnterWorkflowsMode("");
                    return;
                }
                if (string.Equals(entry.CommandId, WindowArrange.BrowseId, StringComparison.OrdinalIgnoreCase))
                {
                    // 主搜索入口行：切到窗口排布清单态（2026-12-01 P0）
                    Logger.Info("window arrange mode enter target=0x" + _view.WindowsTarget.ToString("X"));
                    _view.EnterWindowsMode("");
                    return;
                }
                if (WindowArrange.IsArrangeAction(entry.CommandId))
                {
                    RunWindowArrangeAction(entry.CommandId); // 排布动作（2026-12-01 P0）
                    return;
                }
                if (string.Equals(entry.CommandId, "workflow-run", StringComparison.OrdinalIgnoreCase))
                {
                    // 工作流一键运行（2026-11-25）：收起呼出窗、弹独立置顶运行窗；
                    // 同名运行实例已存在时只激活旧窗（WorkflowRunWindow.Open 内部处理）
                    var def = FindWorkflow(entry.CommandArg);
                    if (def == null) { _view.ShowToast("找不到工作流：" + entry.CommandArg); return; }
                    Logger.Info("workflow run " + def.Name);
                    HideSummon();
                    WorkflowRunWindow.Open(def, AppDirectory, _tray);
                    return;
                }
                if (string.Equals(entry.CommandId, "vsc", StringComparison.OrdinalIgnoreCase)) ShowVsc();
                else if (string.Equals(entry.CommandId, "clipboard", StringComparison.OrdinalIgnoreCase)) ShowClipboard(fromLauncher: true);
                else if (string.Equals(entry.CommandId, "format", StringComparison.OrdinalIgnoreCase)) ShowFormat();
                else if (string.Equals(entry.CommandId, "encode", StringComparison.OrdinalIgnoreCase)) ShowEncode();
                else if (string.Equals(entry.CommandId, "cron", StringComparison.OrdinalIgnoreCase)) ShowCron();
                else if (string.Equals(entry.CommandId, "regex", StringComparison.OrdinalIgnoreCase)) ShowRegex();
                else if (string.Equals(entry.CommandId, "translate", StringComparison.OrdinalIgnoreCase)) ShowTranslate();
                else if (string.Equals(entry.CommandId, "naming", StringComparison.OrdinalIgnoreCase)) ShowNaming();
                else if (string.Equals(entry.CommandId, "diff", StringComparison.OrdinalIgnoreCase)) ShowDiff();
                else if (string.Equals(entry.CommandId, "ocr", StringComparison.OrdinalIgnoreCase)) ShowOcr();
                else if (string.Equals(entry.CommandId, "format-clipboard", StringComparison.OrdinalIgnoreCase)) RunFormatClipboardAction();
                else                 if (string.Equals(entry.CommandId, "workflow", StringComparison.OrdinalIgnoreCase))
                {
                    // 工作流管理入口（2026-11-25）：直达设置的「工作流」页。
                    // 2026-12-08 第二十四轮：改为「先转交前台、再藏壳」，与 settings 入口同一条路径
                    // （原来先藏壳再开窗，中间 24ms 前台落在别的窗口上 = 标题栏闪一下）。
                    OpenSettingsByHandoff("workflow");
                }
                return;
            }

            var result = AppLauncher.Open(entry, _index.Roots, _index.Custom);
            if (result == null)
            {
                // 启动成功：收起并恢复焦点
                HideSummon();
                return;
            }
            if (result.RemovedDeadEntry) _index.RescanAsync(); // 死条目已移除，列表刷新
            if (!string.IsNullOrEmpty(result.Message)) _view.ShowToast(result.Message);
            // 失败或移除场景都保持窗口展开：用户停留在已清理/已提示的列表上
        }

        // ---- Tab 操作菜单（M2b，L5）----

        private void OnActionRequested(AppEntry entry, string actionId)
        {
            switch (actionId)
            {
                case "open":
                    OnLaunchRequested(entry); // 统一入口：含死条目检查与失败提示
                    return;
                case "show-folder":
                {
                    // 同 RunPathRow 的资源管理器分支：壳隐藏后再开，否则新窗口排到 Z 序底部（2026-12-01）
                    var file = TargetFileOf(entry);
                    var isDir = false;
                    try { isDir = Directory.Exists(file); } catch { }
                    if (!isDir && !File.Exists(file)) { FinishAction("目标不存在：" + file); return; }
                    Logger.Info("show-folder " + file);
                    HideSummon(false, delegate
                    {
                        if (!ShellWindows.OpenExplorer(file, !isDir)) Logger.Error("show-folder open failed: " + file);
                    });
                    return;
                }
                case "copy-name":
                    FinishAction(CopyText(entry.Name));
                    return;
                case "copy-path":
                    FinishAction(CopyText(TargetFileOf(entry)));
                    return;
                case "copy-dir":
                    FinishAction(CopyText(TargetDirOf(entry)));
                    return;
                case "cmd":
                    FinishAction(OpenTerminal("cmd", TargetDirOf(entry)));
                    return;
                case "powershell":
                    FinishAction(OpenTerminal("powershell", TargetDirOf(entry)));
                    return;
                case "run-admin":
                {
                    // 以管理员身份运行应用条目（cmd/powershell）：UAC 确认后新进程应留前台，
                    // restoreFocus=false 不把呼出前窗口抢回（同网页打开路径）；取消则 toast 保持展开。
                    var result = AppLauncher.Open(entry, _index.Roots, _index.Custom, elevated: true);
                    if (result == null) HideSummon(restoreFocus: false);
                    else
                    {
                        _view.ExitActionMode();
                        if (!string.IsNullOrEmpty(result.Message)) _view.ShowToast(result.Message);
                    }
                    return;
                }
                case "remove-custom":
                    // v1 无手动移除出口（仅目标被删自动移除），本项补体验缺口（2026-10-30 用户确认）
                    if (_index.Custom.Remove(entry.Path))
                    {
                        _index.RescanAsync();
                        _view.ExitActionMode();
                        HideSummon();
                        _tray.ShowBubble("PyTools", "已移除登记：" + entry.Name);
                    }
                    else
                    {
                        _view.ShowToast("移除登记失败：清单中没有该条目");
                    }
                    return;
                case "fav-reveal":
                {
                    // 收藏条目「在资源管理器中显示」：同路径行的打开时机（壳隐藏后再开 + 抢前台）
                    var favPath = entry.Path;
                    var favIsDir = false;
                    try { favIsDir = Directory.Exists(favPath); } catch { }
                    if (!favIsDir && !File.Exists(favPath)) { FinishAction("路径不存在：" + favPath); return; }
                    Logger.Info("fav-reveal " + favPath);
                    HideSummon(false, delegate
                    {
                        if (!ShellWindows.OpenExplorer(favPath, !favIsDir)) Logger.Error("fav-reveal failed: " + favPath);
                    });
                    return;
                }
                case "fav-copy-path":
                    FinishAction(CopyText(entry.Path));
                    return;
                case "fav-cmd":
                case "fav-ps":
                {
                    // 收藏目录条目「在 CMD/PowerShell 打开目录」（2026-12-01）：动作表只在目录条目给出，
                    // 路径即目录直接传——不走 TargetDirOf（会把目录当文件取父目录）
                    FinishAction(OpenTerminal(actionId == "fav-cmd" ? "cmd" : "powershell", entry.Path));
                    return;
                }
                case "fav-edit-group":
                    // 组行动作（2026-12-01）：改配置窗（改名 / 增删 / 收藏窗显示形式）
                    OpenFavoriteWindow(_favorites.Find(entry.GroupName));
                    return;
                case "fav-cleanup-group":
                {
                    var cleanupGroup = _favorites.Find(entry.GroupName);
                    if (cleanupGroup == null) { FinishAction("收藏夹已不存在：" + entry.GroupName); return; }
                    var cleaned = _favorites.CleanupDead(cleanupGroup);
                    try { _favorites.Save(); }
                    catch (Exception ex) { Logger.Error("favorites cleanup save failed: " + ex.Message); }
                    Logger.Info("favorites cleanup " + cleanupGroup.Name + " removed=" + cleaned);
                    _view.ExitActionMode();
                    _view.OnFavoritesChanged();
                    _view.ShowToast("已清理 " + cleaned + " 项失效路径");
                    return;
                }
                case "fav-remove":
                {
                    var favGroup = _favorites.Find(entry.GroupName);
                    if (favGroup == null || !_favorites.RemoveItem(favGroup, entry.Path))
                    {
                        FinishAction("从收藏移除失败：条目已不存在");
                        return;
                    }
                    try { _favorites.Save(); }
                    catch (Exception ex) { Logger.Error("favorites remove save failed: " + ex.Message); }
                    Logger.Info("favorites remove " + entry.Path + " from " + favGroup.Name);
                    _view.ExitActionMode();
                    _view.OnFavoritesChanged();
                    _view.ShowToast("已从「" + favGroup.Name + "」移除");
                    return;
                }
                default:
                    _view.ShowToast("未知操作：" + actionId);
                    return;
            }
        }

        /// <summary>动作收口：成功收起呼出窗（v1 语义）；失败 toast 原因并退出操作模式回列表。</summary>
        private void FinishAction(string error)
        {
            if (error == null)
            {
                HideSummon();
                return;
            }
            _view.ExitActionMode();
            _view.ShowToast(error);
        }

        private static string TargetFileOf(AppEntry entry)
        {
            return string.IsNullOrEmpty(entry.TargetPath) ? entry.Path : entry.TargetPath;
        }

        private static string TargetDirOf(AppEntry entry)
        {
            if (!string.IsNullOrEmpty(entry.TargetDir)) return entry.TargetDir;
            try { return Path.GetDirectoryName(TargetFileOf(entry)) ?? ""; }
            catch { return ""; }
        }

        private static string CopyText(string text)
        {
            try { Clipboard.SetText(text ?? ""); return null; }
            catch (Exception ex) { return "复制失败：" + ex.Message; }
        }

        private string OpenTerminal(string shell, string dir)
        {
            // 统一走 TerminalLauncher（与 vsc 工具的项目动作同一实现，避免两套终端启动逻辑漂移）
            return shell == "cmd" ? TerminalLauncher.OpenCmd(dir) : TerminalLauncher.OpenPowerShell(dir);
        }

        // ---- 静默添加（M2b，L9）----

        /// <summary>提取 --xxx=&lt;值&gt; 形式的参数值（不存在该前缀返回 null）。</summary>
        private static string ArgValue(System.Collections.Generic.List<string> args, string prefix)
        {
            foreach (var arg in args)
            {
                if (!arg.StartsWith(prefix, StringComparison.Ordinal)) continue;
                return arg.Substring(prefix.Length).Trim('"', ' ');
            }
            return null;
        }

        /// <summary>提取 --add-app= 自包含 token（空串 = 带参但值无效，null = 未带参）。</summary>
        private static string ExtractAddAppArg(System.Collections.Generic.List<string> args)
        {
            foreach (var arg in args)
            {
                if (!arg.StartsWith("--add-app=", StringComparison.Ordinal)) continue;
                return arg.Substring("--add-app=".Length).Trim('"', ' ');
            }
            return null;
        }

        private void HandleAddAppRequest(object raw)
        {
            var target = raw as string;
            if (string.IsNullOrEmpty(target)) return;
            Logger.Info("add-app request: " + target);
            var result = _index.Custom.Add(target);
            if (result.Ok)
            {
                _index.RescanAsync();
                _tray.ShowBubble("PyTools", "已添加：" + result.Name);
            }
            else
            {
                _tray.ShowBubble("PyTools", AddAppFailureText(result.Reason));
            }
        }

        private static string AddAppFailureText(string reason)
        {
            switch (reason)
            {
                case "invalid": return "路径无效，未添加";
                case "not-found": return "文件不存在或快捷方式指向失效，未添加";
                case "not-file": return "目标不是文件，未添加";
                case "not-app": return "仅支持可执行应用（exe/lnk），未添加";
                case "shortcut-broken": return "快捷方式已损坏，未添加";
                case "duplicate": return "该应用已在应用列表中";
                default: return "添加失败：" + reason;
            }
        }

        /// <summary>动效令牌读取（统一走 MotionFx，取到 0 一律直切）。</summary>
        private static double GetTokenDouble(string key)
        {
            return PyTools.Core.MotionFx.Ms(key);
        }

        // ---- 设置窗口（M2b，L10）----

        private SettingsWindow _settingsWindow;

        /// <summary>打开设置窗；page 非空时直达对应分类页（工作流搜索入口用）。</summary>
        private void OpenSettings(string page = null)
        {
            // 预热过的窗口 `_settingsWindow` 已非空但还没 Show，不能用「非空 = 已开着」判活
            var w = EnsureSettingsWindow(page);
            if (w.IsVisible)
            {
                if (page != null) w.NavigateTo(page); // 已开着：切到目标页再激活
                w.Activate();
                ForceFrontOnce(w);
                return;
            }
            w.Show();
            w.Activate();
            ForceFrontOnce(w);
        }

        /// <summary>
        /// 从呼出壳**直接把前台交给设置窗**（`settings` / `workflow` 两条入口）。
        /// <para>
        /// 🔴 顺序绝不能是「先藏壳、再开窗」（2026-12-08 第二十四轮，用户报「打开设置窗前焦点在
        /// 主搜索 / 上一个焦点窗口 / 设置窗之间跳，上一个窗口标题栏颜色闪」）：壳一 `Hide()`，
        /// 前台立刻被系统交给下一个窗口 —— 逐 4ms 实测中间有 **24ms** 落在非目标窗口上
        /// （由热键辅助窗接住；真机上就是上一个应用，它的标题栏先变活动色再变回去）。
        /// 设置窗随后再抢回来，就是肉眼可见的**第二次**切换。
        /// </para>
        /// <para>
        /// 正确顺序：壳仍持有前台时先 `Show()` + `Activate()` 设置窗 —— 本进程此刻持有前台权限，
        /// 系统必然允许（不需要 `ForceFrontOnce` 那条 Topmost 兜底）；随后再藏壳，壳此时已不是
        /// 前台，藏它不引发任何转移。全程只有一次切换，且只发生在壳与新窗之间。
        /// </para>
        /// <para>
        /// 期间 `_instantHideOnce` 让壳的收起一律直切：壳是被新窗顶掉的，淡出会让后台内容
        /// 透过半透明的壳糊在新窗上。
        /// </para>
        /// </summary>
        private void OpenSettingsByHandoff(string page)
        {
            var w = EnsureSettingsWindow(page);
            _instantHideOnce = true;
            try
            {
                if (w.IsVisible)
                {
                    if (page != null) w.NavigateTo(page);
                }
                else
                {
                    w.Show();
                }
                w.Activate();
                // 兜底：正常路径这里必然已拿到前台（壳仍持有前台，本进程就是前台）。
                // 万一没拿到（时序异常 / 焦点被别的程序抢走），才用一拍 Topmost 强露；
                // 常态下不做，免得白白翻一次 z 序。
                var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                if (hwnd == IntPtr.Zero || NativeMethods.GetForegroundWindow() != hwnd)
                    ForceFrontOnce(w);
            }
            finally
            {
                // 壳可能已被 Deactivated 那条路径收起；这里幂等兜底（--debug 不走 Deactivated 分支）
                HideSummon(false, null, instant: true);
                _instantHideOnce = false;
            }
        }

        /// <summary>
        /// 构造设置窗并提前建 HWND（**不显示**）。切窗口场景在隐藏呼出壳之前预热，
        /// 把构造 + 建窗口的成本挪到壳还可见的时候——否则「壳已消失 → 设置窗才 Show」之间
        /// 会留 40~60ms 的纯后台空档（2026-12-07 逐帧实测：126ms 那一帧只有后台窗口）。
        /// </summary>
        private SettingsWindow EnsureSettingsWindow(string page)
        {
            if (_settingsWindow != null) return _settingsWindow;
            var w = new SettingsWindow(_config, _index, ApplyHotkey, ApplyClipboardHotkey, ResetSummonPosition, page);
            w.Closed += (sender, eventArgs) =>
            {
                _settingsWindow = null;
                ReloadWorkflows(); // 工作流编辑器改动即时落盘：关窗后重载搜索清单缓存
            };
            _settingsWindow = w;
            // ⚠ 不要在这里 EnsureHandle()：提前建 HWND 会让随后的 Show()+Activate() 抛
            // 「显示 Window 之前，无法调用 DragMove 或 Activate」（2026-12-07 实测）。
            // 开销大头是构造（构建全部导航页控件），建 HWND 只有几毫秒，不值得为它换这个坑。
            return w;
        }

        /// <summary>
        /// 一拍置顶兜底：afterHide 路径开窗时壳已 Hide、前台已被系统转移给呼出前的窗口，
        /// 本进程不再持有前台权限，Activate() 会被系统静默拒绝（只闪任务栏）→ 窗口落后台
        /// （2026-11-27 用户真机实测「workflow 回车设置窗跳到底层」；探针 PostMessage 注入输入
        /// 掩盖了此竞态，探针环境验证通过但真机仍复现）。短暂 Topmost 强制露出，下一拍取消，
        /// 不常驻置顶（运行窗常驻置顶是独立设计，设置窗不能照抄）。
        /// </summary>
        private void ForceFrontOnce(Window window)
        {
            window.Topmost = true;
            Dispatcher.BeginInvoke(new Action(() => window.Topmost = false),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        // ---- 工作流清单缓存（2026-11-25）----

        private List<WorkflowDef> _workflows = new List<WorkflowDef>();

        private List<WorkflowDef> GetWorkflows()
        {
            return _workflows;
        }

        /// <summary>从 workflows.json 重载清单缓存（启动 / 设置窗口关闭后调用）。</summary>
        private void ReloadWorkflows()
        {
            try { _workflows = WorkflowStore.Load(WorkflowStore.DefaultPath(AppDirectory)); }
            catch (Exception ex) { Logger.Error("load workflows failed: " + ex.Message); _workflows = new List<WorkflowDef>(); }
        }

        private WorkflowDef FindWorkflow(string name)
        {
            foreach (var def in _workflows)
                if (string.Equals(def.Name, name, StringComparison.OrdinalIgnoreCase)) return def;
            return null;
        }

        /// <summary>热键重录（设置窗口调用）：null = 成功，否则错误文案。失败回滚原热键。</summary>
        private string ApplyHotkey(string newHotkey)
        {
            NativeMethods.UnregisterHotKey(_hotkeyHwnd, HotkeyIdMain);
            if (!RegisterHotkey(HotkeyIdMain, newHotkey))
            {
                RegisterHotkey(HotkeyIdMain, _config.Hotkey); // 回滚原热键
                return "注册失败：" + newHotkey + "（可能已被占用），已保留原热键";
            }
            _config.Hotkey = newHotkey;
            _config.Save();
            return null;
        }

        /// <summary>恢复默认呼出位置（设置窗口调用）：清除位置记忆；呼出中则立即归位。
        /// null = 成功，否则错误文案。</summary>
        private string ResetSummonPosition()
        {
            try
            {
                _config.ResetBounds();
                if (_window != null && _window.IsVisible && !_hiding) EnsureOnScreen();
                return null;
            }
            catch (Exception ex) { return "恢复失败：" + ex.Message; }
        }

        // ---- 退出 ----

        private void ExitApplication()
        {
            try
            {
                if (_hotkeyHwnd != IntPtr.Zero)
                {
                    NativeMethods.UnregisterHotKey(_hotkeyHwnd, HotkeyIdMain);
                    NativeMethods.UnregisterHotKey(_hotkeyHwnd, HotkeyIdClipboard);
                }
                if (_hotkeySource != null) _hotkeySource.Dispose();
                if (_clipWatcher != null) _clipWatcher.Dispose();
                if (_folderSearchHook != null) _folderSearchHook.Dispose();
                if (_folderSearchWindow != null) _folderSearchWindow.Close();
                if (_diffWindow != null) _diffWindow.Close(); // 常驻工具窗口随托盘退出一并关闭
                if (_ocrWindow != null) _ocrWindow.Close();
                if (_window != null && _window.IsVisible)
                {
                    if (_toolSizeMode) SnapRestoreBounds(); // 工具尺寸模式：退出前还原，位置记忆不被污染
                    SavePosition();
                }
                if (_tray != null) _tray.Dispose();
                if (_single != null) _single.Dispose();
                Logger.Info("exit");
            }
            catch { /* 退出路径尽力而为 */ }
            Shutdown();
        }
    }
}
