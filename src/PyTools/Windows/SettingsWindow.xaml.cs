using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using PyTools.Core;
using PyTools.Native;

namespace PyTools.Windows
{
    /// <summary>引擎行输入框的占位文案载体（WebEngineBox 模板经 TemplateBinding 读取）。</summary>
    public static class WebBoxPlaceholder
    {
        public static string GetText(DependencyObject obj) { return obj.GetValue(TextProperty) as string ?? ""; }
        public static void SetText(DependencyObject obj, string value) { obj.SetValue(TextProperty, value); }
        public static readonly DependencyProperty TextProperty =
            DependencyProperty.RegisterAttached("Text", typeof(string), typeof(WebBoxPlaceholder),
                new FrameworkPropertyMetadata(""));
    }

    /// <summary>
    /// 设置窗口（M2b，L10+S10）。复用令牌层；开关点击即生效（注册表类动作回读实况，
    /// 失败回滚勾选态并提示——意图与实况分离，Mino 教训）。
    /// </summary>
    public partial class SettingsWindow : Window
    {
        private readonly AppConfig _config;
        private readonly AppIndex _index;
        private readonly Func<string, string> _hotkeyApplier;                  // 主热键：null=成功，否则错误文案
        private readonly Func<string, bool, string> _clipboardHotkeyApplier;   // 剪贴板热键（key, enabled）
        private readonly Func<string> _positionResetter;                       // 恢复默认呼出位置：null=成功，否则错误文案

        private bool _loaded;          // Loaded 之前不响应控件事件
        private TextBox _captureBox;   // 正在捕获的输入框（null = 未在捕获）
        private TextBlock _captureHint;
        private bool _webEnginePopulating; // 重建引擎行期间抑制复选框/单选事件

        // 工作流（2026-11-25）：定义存 exe 旁 workflows.json；编辑区按选中项展开
        private List<WorkflowDef> _workflows = new List<WorkflowDef>();
        private string _workflowsPath = "";
        private bool _workflowPopulating;   // 重建列表行期间抑制 SelectionChanged
        private WorkflowDef _editing;       // 当前编辑的工作流（null = 收起编辑区）
        private WorkflowStep _editingStep;  // 当前选中的步骤（null = 无表单）
        private bool _argsTemplateDirty;    // 用户/AI 改过参数模板 → 换应用不覆盖
        private TextBlock _argsNoteText;    // 应用表单的参数说明行
        private TextBox _argsTemplateBox;   // 应用表单的参数模板框（AI 结果/换应用时同步）
        private readonly string _initialPage; // 构造传入的初始分类页（null = 常规页默认）

        // AI 模型分组：后台拉取期间的填充抑制 + 当前选中（回滚基准）+ 拉取序号（刷新竞态）
        private bool _aiPopulating;
        private string _aiCurrentModel = "";
        private int _aiFetchSeq;

        public SettingsWindow(AppConfig config, AppIndex index, Func<string, string> hotkeyApplier,
            Func<string, bool, string> clipboardHotkeyApplier, Func<string> positionResetter, string initialPage = null)
        {
            InitializeComponent();
            // 窗口为定高布局（分栏后内容分页显示），仍按工作区封顶，兼顾小屏/缩放
            MaxHeight = Math.Max(480, SystemParameters.WorkArea.Height - 40);
            _config = config;
            _index = index;
            _hotkeyApplier = hotkeyApplier;
            _clipboardHotkeyApplier = clipboardHotkeyApplier;
            _positionResetter = positionResetter;
            _initialPage = initialPage; // 工作流搜索入口直达用；Loaded 刷新完后切换
            SourceInitialized += (s, e) => { SetDarkTitleBar(); ApplyPreFrameBackground(); CloakForFirstFrame(); };
            // 首帧内容已提交 → 解除遮挡。
            // 🔴 不能直接在 `ContentRendered` 里解：那时 WPF 刚排完版，**合成表面里还可能是那张白底**
            // （2026-12-08 复测：三次里仍有一次在解除点后露一帧 `255.0 / std 0.00`）。
            // 要等下一帧真正提交（`CompositionTarget.Rendering` 第一拍）再解，白底已被内容覆盖。
            ContentRendered += delegate { UncloakOnNextFrame(); };
            var reveal = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(400)   // 兜底：ContentRendered 没来也不能把窗口永久藏住
            };
            reveal.Tick += delegate { reveal.Stop(); UncloakWindow(); };
            _revealFallback = reveal;
            Loaded += delegate { _revealFallback.Start(); };
        }

        // ---- 分类导航（2026-11-05 分栏改造）----

        /// <summary>左侧分类切换：只改可见性，各页的表单与「点击即生效」逻辑完全不动。</summary>
        private void OnNavChanged(object sender, RoutedEventArgs e)
        {
            if (PageGeneral == null) return; // XAML 解析期（IsChecked 初值）其他页字段尚未创建
            var radio = sender as RadioButton;
            ShowPage(radio != null ? radio.Tag as string : "general");
        }

        private bool _firstPageShown; // 首次显示不做页面淡入（理由见 FadeInPage）
        private bool _cloaked;        // 首帧就绪前被 DWM cloak（见 CloakForFirstFrame）
        private System.Windows.Threading.DispatcherTimer _revealFallback;

        private void ShowPage(string tag)
        {
            PageGeneral.Visibility = tag == "general" ? Visibility.Visible : Visibility.Collapsed;
            PageWebSearch.Visibility = tag == "websearch" ? Visibility.Visible : Visibility.Collapsed;
            PageWorkflow.Visibility = tag == "workflow" ? Visibility.Visible : Visibility.Collapsed;
            PageClipboard.Visibility = tag == "clipboard" ? Visibility.Visible : Visibility.Collapsed;
            PageContextMenu.Visibility = tag == "contextmenu" ? Visibility.Visible : Visibility.Collapsed;
            PageAi.Visibility = tag == "ai" ? Visibility.Visible : Visibility.Collapsed;
            PageApps.Visibility = tag == "apps" ? Visibility.Visible : Visibility.Collapsed;
            var animate = _firstPageShown;
            _firstPageShown = true;
            FadeInPage(tag, animate);
        }

        /// <summary>分类页淡入（2026-12-02 动效条目 6）：页面 120ms 淡入 + 8px 横向位移。
        /// 导航 pill 不做滑动（低频窗口，成本不抵收益）。
        /// <para>
        /// 🔴 **首次显示必须直切**（2026-12-07 逐帧实测）：`Window.Loaded` 触发时窗口已经呈现过一帧，
        /// 此时把页面 `Opacity` 从 0 拉起来，实测「窗口出现 → 内容区亮度 24.2 停留 300ms → 才爬到 39.9」，
        /// 用户看到的就是「设置窗打开时闪一下 / 空壳一会儿才出内容」。淡入只对**导航切页**有意义。
        /// </para></summary>
        private void FadeInPage(string tag, bool animate)
        {
            FrameworkElement page = null;
            switch (tag)
            {
                case "general": page = PageGeneral; break;
                case "websearch": page = PageWebSearch; break;
                case "workflow": page = PageWorkflow; break;
                case "clipboard": page = PageClipboard; break;
                case "contextmenu": page = PageContextMenu; break;
                case "ai": page = PageAi; break;
                case "apps": page = PageApps; break;
                default: return;
            }
            if (page == null) return;
            var ms = MotionFx.Ms("Motion.FadeMs");
            if (!animate || ms <= 0)
            {
                // 直切：必须连动画一起撤，否则上一次被打断的淡入会把 Opacity 拖回中途值
                page.BeginAnimation(UIElement.OpacityProperty, null);
                page.Opacity = 1;
                return;
            }
            page.Opacity = 0;
            MotionFx.Fade(page, 1, ms);
        }

        private void SetDarkTitleBar()
        {
            // v2 令牌层为深色视觉，标题栏跟随（DWMWA_USE_IMMERSIVE_DARK_MODE）
            var source = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this);
            if (source == null) return;
            var attribute = 1;
            NativeMethods.DwmSetWindowAttribute(source.Handle, 20, ref attribute, sizeof(int));
            // 🔴 关掉 DWM 对该窗口的过渡动画（2026-12-07 逐帧实测）：设置窗从启动器切过来时，
            // DWM 会给新显示的窗口做 ~200ms 整体淡入——实测画面亮度 27.8 → 45.1 爬了 333ms，
            // 期间窗口是半透明的，后台窗口文字透过来糊成一片，用户看到的就是「打开时闪一下」。
            // 这是系统级过渡，WPF 侧改 Opacity 治不了；DWMWA_TRANSITIONS_FORCEDISABLED(3) 才是开关。
            var noTransition = 1;
            NativeMethods.DwmSetWindowAttribute(source.Handle, 3, ref noTransition, sizeof(int));
        }

        /// <summary>
        /// 把窗口「首帧之前」的填充色改成主题窗口底色，消掉打开瞬间的纯白帧。
        /// <para>
        /// 🔴 白帧是 WPF 的 `HwndTarget.BackgroundColor`（默认 **白**）画出来的：`Show()` 建好 HWND 后，
        /// 到第一个 WPF 帧提交之间要经过一次布局 + 光栅化，这段（实测一帧 ~16~34ms）屏幕上就是这块纯白。
        /// 2026-12-08 逐帧实测：窗口块均值 `255.0 / std 0.00`，同一帧窗口左侧桌面块 `236.9`（正常）
        /// ⇒ 真白帧，不是 BitBlt 伪影（伪影会把整块缓冲区一起清空）。
        /// </para>
        /// <para>
        /// 改这里而不是改 `Window.Background`：后者只画内容，管不到首帧之前那一帧。
        /// 主题热切换（本窗口就是切换入口）要跟着重刷，否则深色主题下仍会闪浅色底。
        /// </para>
        /// </summary>
        private void ApplyPreFrameBackground()
        {
            var source = PresentationSource.FromVisual(this) as System.Windows.Interop.HwndSource;
            if (source == null || source.CompositionTarget == null) return;
            var brush = TryFindResource("Bg.Window") as SolidColorBrush;
            if (brush == null || brush.Color.A == 0) return;
            source.CompositionTarget.BackgroundColor = brush.Color;
        }

        /// <summary>
        /// 首帧就绪前把窗口从 DWM 合成里摘出去（`DWMWA_CLOAK`）。
        /// <para>
        /// 🔴 只改 `CompositionTarget.BackgroundColor` **不够**（2026-12-08 实测）：改完仍然是
        /// `255.0 / std 0.00` 的一帧纯白 —— 那一帧不是 WPF 画的，是 DWM 给「还没呈现过内容的窗口」
        /// 垫的白色表面。cloak 是系统专门为此提供的开关：被 cloak 的窗口仍 `WS_VISIBLE`、照常收消息、
        /// 照常渲染，但不参与合成 ⇒ 屏幕上什么都不出现，也就没有白帧。
        /// </para>
        /// <para>
        /// cloak 状态下的 `Activate()` 仍然生效（cloak 只影响合成，不影响前台判定），
        /// 所以「Show 后立刻抢前台」的既有顺序不用改。
        /// </para>
        /// </summary>
        private void CloakForFirstFrame()
        {
            var source = PresentationSource.FromVisual(this) as System.Windows.Interop.HwndSource;
            if (source == null) return;
            var on = 1;
            NativeMethods.DwmSetWindowAttribute(source.Handle, 13 /* DWMWA_CLOAK */, ref on, sizeof(int));
            _cloaked = true;
        }

        /// <summary>
        /// 等**下一帧提交**再解除遮挡。`ContentRendered` 只说明排版完成，合成表面此时可能还是
        /// 空白那张；多等一拍 `CompositionTarget.Rendering`（≈一个刷新周期）内容才真正上屏。
        /// 有 400ms 兜底计时器，这里不设额外超时。
        /// </summary>
        private void UncloakOnNextFrame()
        {
            if (!_cloaked) return;
            EventHandler tick = null;
            tick = delegate
            {
                System.Windows.Media.CompositionTarget.Rendering -= tick;
                UncloakWindow();
            };
            System.Windows.Media.CompositionTarget.Rendering += tick;
        }

        /// <summary>解除遮挡：幂等，`ContentRendered` 与 400ms 兜底都会调。</summary>
        private void UncloakWindow()
        {
            if (!_cloaked) return;
            _cloaked = false;
            if (_revealFallback != null) _revealFallback.Stop();
            var source = PresentationSource.FromVisual(this) as System.Windows.Interop.HwndSource;
            if (source == null) return;
            var off = 0;
            NativeMethods.DwmSetWindowAttribute(source.Handle, 13, ref off, sizeof(int));
            Logger.Debug("settings uncloak");
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            HotkeyBox.Text = _config.Hotkey;
            AutoStartCheck.IsChecked = _config.AutoStart;
            PinyinCheck.IsChecked = _config.PinyinSearch;
            PageStepBox.Text = _config.PageStep.ToString();
            LiteModeCheck.IsChecked = _config.LiteMode;
            ThemeLightRadio.IsChecked = _config.Theme != "dark" && _config.Theme != "system";
            ThemeDarkRadio.IsChecked = _config.Theme == "dark";
            ThemeSystemRadio.IsChecked = _config.Theme == "system";
            // 右键菜单与自启以系统实况为准（意图 ≠ 实况）
            ContextMenuCheck.IsChecked = ContextMenuRegistry.Configured();
            AutoStartCheck.IsChecked = Startup.IsApplied();
            SetHint(HotkeyHint, HotkeyIdleHint);
            SetHint(ContextMenuHint, "更改即时写入注册表，点击即生效");
            RefreshClipboardSection();
            RefreshCustomList();
            RefreshWebEngines();
            RefreshWorkflowSection();
            _loaded = true;
            RefreshAiModels(); // 必须在 _loaded 之后：其入口有 !_loaded 守卫
            // XAML 里 IsChecked="True" 的 Checked 事件早于其他页字段创建，被 OnNavChanged 守卫丢弃：
            // 这里按当前选中项显式落位（默认「常规」）；构造传入 initialPage 时直达对应页
            if (_initialPage != null) NavigateTo(_initialPage); // 含左侧导航高亮
            else ShowPage("general");
        }

        /// <summary>外部直达某分类页（工作流搜索入口 / 已开窗时切页）：勾选对应导航项触发 OnNavChanged。</summary>
        public void NavigateTo(string tag)
        {
            RadioButton target;
            switch (tag)
            {
                case "general": target = NavGeneral; break;
                case "websearch": target = NavSearch; break;
                case "workflow": target = NavWorkflow; break;
                case "clipboard": target = NavClipboard; break;
                case "contextmenu": target = NavContextMenu; break;
                case "ai": target = NavAi; break;
                case "apps": target = NavApps; break;
                default: return;
            }
            target.IsChecked = true; // Checked → OnNavChanged → ShowPage
        }

        private void RefreshClipboardSection()
        {
            // 键位原样显示（不迁移、不改判）；空串 = 未设置
            ClipHotkeyBox.Text = _config.ClipboardHotkey;
            ClipEnabledCheck.IsChecked = _config.ClipboardHotkeyEnabled && _config.ClipboardHotkey.Length > 0;
            PrivacyFilterCheck.IsChecked = _config.ClipboardPrivacyFilter;
            SetHint(ClipHotkeyHint, ClipHotkeyIdleHint);
            SetHint(PrivacyHint, "关闭后所有复制内容都会进历史，含密码管理器与隐私窗口内的复制内容。"
                               + "若某程序复制后总不进历史，可临时关闭本项排查。");
        }

        /// <summary>提示行统一出口。提示行常驻占位（不折叠）——状态文字出现/消失不推挤下方表单布局。</summary>
        private static void SetHint(System.Windows.Controls.TextBlock target, string text)
        {
            target.Text = text;
        }

        private const string HotkeyIdleHint = "点击后按下新的组合键（如 Ctrl+Alt+J），Esc 取消";
        private const string ClipHotkeyIdleHint = "点击后按下组合键；Win 组合请点右侧「Win+V」（Win+V 的 V 键录不到）";

        // ---- 热键捕获（主热键 / 剪贴板热键共用一套：按 sender 分流）----

        private void HotkeyBox_OnGotFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (!_loaded) return;
            var box = sender as TextBox;
            if (box == null || box == _captureBox) return;
            EndCapture(); // 另一行还在捕获时先收掉，避免两行同时高亮
            BeginCapture(box, box == HotkeyBox ? HotkeyHint : ClipHotkeyHint);
        }

        private void BeginCapture(TextBox box, TextBlock hint)
        {
            _captureBox = box;
            _captureHint = hint;
            // 视觉反馈要落在「点击」这一刻：边框高亮 + 提示，让用户知道现在就能按
            box.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "Accent");
            box.BorderThickness = new Thickness(1.5);
            SetHint(hint, box == HotkeyBox
                ? "请按下新的组合键（如 Ctrl+Alt+J）…Esc 取消"
                : "请按下组合键…Esc 取消（Win 组合请点右侧「Win+V」）");
        }

        private void EndCapture()
        {
            if (_captureBox == null) return;
            _captureBox.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "Border.Input");
            _captureBox.BorderThickness = new Thickness(1);
            _captureBox = null;
            _captureHint = null;
        }

        private void HotkeyBox_OnLostFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (sender != _captureBox) return;
            var hint = _captureHint;
            EndCapture();
            if (hint != null) SetHint(hint, hint == HotkeyHint ? HotkeyIdleHint : ClipHotkeyIdleHint); // 回到常驻文案，不改变行高
        }

        private void HotkeyBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (!_loaded || sender != _captureBox) return;
            var box = _captureBox;
            var hint = _captureHint;

            if (e.Key == Key.Escape)
            {
                EndCapture();
                box.Text = IsMainBox(box) ? _config.Hotkey : _config.ClipboardHotkey;
                SetHint(hint, "已取消捕获");
                // 焦点移出只读框：否则焦点仍在框内、再按键无响应且无提示，用户会再次困惑
                box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                e.Handled = true;
                return;
            }

            var key = e.Key == Key.System ? e.SystemKey : e.Key;

            // Win 组合在 WPF 键盘事件里录不到 V：按 Win 会弹出开始菜单并抢走焦点，
            // 后续按键被送到开始菜单而不是本窗口（目标机实测：框里只出现 Super，V 永不出现）。
            // 这里给出准确指引，而不是让用户对着不动的输入框反复按。
            if (key == Key.LWin || key == Key.RWin)
            {
                SetHint(hint, "Win 组合无法在此录制：按 Win 会弹出开始菜单抢走焦点。剪贴板热键请点右侧「Win+V」");
                e.Handled = true;
                return;
            }

            var text = ToHotkeyString(Keyboard.Modifiers, key);
            if (text == null) { e.Handled = true; return; } // 纯修饰键，继续等

            e.Handled = true;
            ApplyCaptured(box, hint, text);
        }

        private void ApplyCaptured(TextBox box, TextBlock hint, string text)
        {
            if (IsMainBox(box))
            {
                uint mods, vk; string parseError;
                if (!HotkeyParser.TryParse(text, out mods, out vk, out parseError))
                {
                    SetHint(hint, parseError);
                    return;
                }
                var error = _hotkeyApplier(text);
                if (error != null) { SetHint(hint, error); return; }
                EndCapture();
                box.Text = _config.Hotkey;
                SetHint(hint, "热键已更新：" + _config.Hotkey);
            }
            else
            {
                var error = _clipboardHotkeyApplier(text, true);
                if (error != null) { SetHint(hint, error); return; }
                EndCapture();
                box.Text = _config.ClipboardHotkey;
                ClipEnabledCheck.IsChecked = _config.ClipboardHotkeyEnabled;
                SetHint(hint, "已启用：" + _config.ClipboardHotkey);
            }
            box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        }

        private static bool IsMainBox(TextBox box)
        {
            return box != null && box.Name == "HotkeyBox";
        }

        // ---- 剪贴板直呼热键（S9）：Win+V 由程序生成串试注册，不经过键盘录制 ----

        private void OnClipWinV(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            EndCapture();
            var error = _clipboardHotkeyApplier("Win+V", true);
            if (error != null) { SetHint(ClipHotkeyHint, error); return; }
            ClipHotkeyBox.Text = _config.ClipboardHotkey;
            ClipEnabledCheck.IsChecked = _config.ClipboardHotkeyEnabled;
            SetHint(ClipHotkeyHint, "已启用 Win+V，请按一次确认真的能唤出");
        }

        private void OnClipClear(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            EndCapture();
            var error = _clipboardHotkeyApplier("", false);
            if (error != null) { SetHint(ClipHotkeyHint, error); return; }
            ClipHotkeyBox.Text = "";
            ClipEnabledCheck.IsChecked = false;
            SetHint(ClipHotkeyHint, "已清除，剪贴板直呼热键关闭");
        }

        private void OnClipEnabledChanged(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            var enable = ClipEnabledCheck.IsChecked == true;
            if (enable && string.IsNullOrEmpty(_config.ClipboardHotkey))
            {
                ClipEnabledCheck.IsChecked = false;
                SetHint(ClipHotkeyHint, "请先设置热键（点右侧「Win+V」或点输入框录制）");
                return;
            }
            var error = _clipboardHotkeyApplier(_config.ClipboardHotkey, enable);
            if (error != null)
            {
                ClipEnabledCheck.IsChecked = _config.ClipboardHotkeyEnabled; // 回滚到实况
                SetHint(ClipHotkeyHint, error);
                return;
            }
            SetHint(ClipHotkeyHint, enable
                ? "已启用：" + _config.ClipboardHotkey + "（请按一次确认能唤出）"
                : "已关闭剪贴板直呼热键");
        }

        private void OnPrivacyFilterChanged(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _config.ClipboardPrivacyFilter = PrivacyFilterCheck.IsChecked == true;
            _config.Save();
        }

        /// <summary>WPF Key → 配置串（HotkeyParser 语义）；纯修饰键返回 null。</summary>
        private static string ToHotkeyString(ModifierKeys modifiers, Key key)
        {
            var parts = new List<string>();
            if ((modifiers & ModifierKeys.Control) != 0) parts.Add("Ctrl");
            if ((modifiers & ModifierKeys.Alt) != 0) parts.Add("Alt");
            if ((modifiers & ModifierKeys.Shift) != 0) parts.Add("Shift");
            if ((modifiers & ModifierKeys.Windows) != 0) parts.Add("Win");

            string name;
            if (key >= Key.A && key <= Key.Z) name = key.ToString();
            else if (key >= Key.D0 && key <= Key.D9) name = ((int)(key - Key.D0)).ToString();
            else if (key >= Key.F1 && key <= Key.F24) name = key.ToString();
            else
            {
                switch (key)
                {
                    case Key.Space: name = "Space"; break;
                    case Key.Tab: name = "Tab"; break;
                    case Key.Enter: name = "Enter"; break;
                    case Key.Back: name = "Backspace"; break;
                    case Key.Insert: name = "Insert"; break;
                    case Key.Delete: name = "Delete"; break;
                    case Key.Home: name = "Home"; break;
                    case Key.End: name = "End"; break;
                    case Key.PageUp: name = "PgUp"; break;
                    case Key.PageDown: name = "PgDn"; break;
                    case Key.Left: name = "Left"; break;
                    case Key.Up: name = "Up"; break;
                    case Key.Right: name = "Right"; break;
                    case Key.Down: name = "Down"; break;
                    default: return null; // 其余键不作为主键
                }
            }
            if (parts.Count == 0) return null; // 必须带修饰符
            parts.Add(name);
            return string.Join("+", parts.ToArray());
        }

        // ---- 开关类（点击即生效 + 实况回读）----

        private void OnAutoStartChanged(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            var enable = AutoStartCheck.IsChecked == true;
            var error = Startup.Apply(enable);
            if (error != null)
            {
                AutoStartCheck.IsChecked = Startup.IsApplied(); // 回滚到实况
                MessageBox.Show(this, error, "PyTools", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _config.AutoStart = enable;
            _config.Save();
        }

        private void OnPinyinChanged(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _config.PinyinSearch = PinyinCheck.IsChecked == true;
            _config.Save();
        }

        private void OnLiteModeChanged(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _config.SaveLiteMode(LiteModeCheck.IsChecked == true); // 重启生效
        }

        /// <summary>
        /// 主题三态（浅色/深色/跟随系统）：点击即写配置并热切换（App.ApplyTheme 重挂字典，
        /// DynamicResource 全应用刷新）。Checked/Unchecked 都会进来（同组单选切换时成对触发），
        /// 统一按当前勾选态落值，天然幂等。
        /// </summary>
        private void OnThemeChanged(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            var theme = ThemeDarkRadio.IsChecked == true ? "dark"
                      : ThemeSystemRadio.IsChecked == true ? "system"
                      : "light";
            _config.SaveTheme(theme);
            ((PyTools.App)Application.Current).ApplyTheme();
            ApplyPreFrameBackground(); // 首帧底色跟着主题走（否则深色主题下打开仍会闪浅色底）
        }

        private void OnContextMenuChanged(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            var enable = ContextMenuCheck.IsChecked == true;
            var error = enable ? ContextMenuRegistry.Enable() : ContextMenuRegistry.Disable();
            var live = ContextMenuRegistry.Configured();
            if (error != null || live != enable)
            {
                ContextMenuCheck.IsChecked = live; // 实况回滚
                SetHint(ContextMenuHint, (error ?? "注册表状态与预期不符") + "（当前实况：" + (live ? "已开启" : "已关闭") + "）");
                return;
            }
            SetHint(ContextMenuHint, enable ? "已开启（点击即生效）" : "已关闭");
            _config.AddAppContextMenu = live;
            _config.Save();
        }

        // ---- 呼出位置 ----

        private void OnResetPosition(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            var error = _positionResetter != null ? _positionResetter() : "功能不可用";
            SetHint(PositionHint, error ?? "已恢复默认位置，下次呼出生效");
        }

        // ---- 翻页步长 ----

        private void OnPageStepKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { CommitPageStep(); e.Handled = true; }
        }

        private void OnPageStepCommitted(object sender, RoutedEventArgs e) { CommitPageStep(); }

        private void CommitPageStep()
        {
            if (!_loaded) return;
            int step;
            if (!int.TryParse(PageStepBox.Text.Trim(), out step) || step < 1 || step > 20)
            {
                PageStepBox.Text = _config.PageStep.ToString();
                return;
            }
            if (step == _config.PageStep) return;
            _config.PageStep = step;
            _config.Save();
        }

        // ---- 应用登记清单 ----

        public sealed class CustomItem
        {
            public string Key;   // 显示名
            public string Value; // 路径
        }

        private void RefreshCustomList()
        {
            var items = new ObservableCollection<CustomItem>();
            foreach (var app in _index.Custom.Load())
            {
                items.Add(new CustomItem { Key = app.Name, Value = app.Path });
            }
            CustomList.ItemsSource = items;
            CustomEmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SetHint(CustomHint, "共 " + items.Count + " 条");
        }

        private void OnRemoveCustom(object sender, RoutedEventArgs e)
        {
            var item = CustomList.SelectedItem as CustomItem;
            if (item == null)
            {
                SetHint(CustomHint, "先在列表中选中一条登记");
                return;
            }
            if (_index.Custom.Remove(item.Value))
            {
                _index.RescanAsync();
                RefreshCustomList();
                SetHint(CustomHint, "已移除：" + item.Key);
            }
            else
            {
                SetHint(CustomHint, "移除失败（可能已被移除）");
            }
        }

        private void OnOpenCustomFolder(object sender, RoutedEventArgs e)
        {
            var item = CustomList.SelectedItem as CustomItem;
            var path = item == null ? null : item.Value;
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
            {
                SetHint(CustomHint, "目标不存在");
                return;
            }
            try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\""); }
            catch (Exception ex) { SetHint(CustomHint, "打开失败：" + ex.Message); }
        }

        // ---- AI 模型（M4 AI 批：清单服务端拉取，选择写回 ai-local.json，点击即生效）----

        private void OnAiModelsRefresh(object sender, RoutedEventArgs e)
        {
            RefreshAiModels();
        }

        private void RefreshAiModels()
        {
            if (!_loaded) return;
            var status = AiClient.Status();
            if (!status.Available)
            {
                _aiFetchSeq++; // 作废进行中的拉取
                _aiPopulating = true;
                AiModelBox.ItemsSource = null;
                AiModelBox.IsEnabled = false;
                _aiPopulating = false;
                SetHint(AiHint, "AI 未配置：" + status.Reason + "（配置文件 ai-local.json 由部署放置于程序目录）");
                return;
            }
            AiModelBox.IsEnabled = true;
            var seq = ++_aiFetchSeq;
            _aiCurrentModel = AiClient.CurrentModel();
            SetHint(AiHint, "正在从服务地址获取模型列表…");
            AiClient.ListModelsAsync().ContinueWith(delegate(Task<AiClient.ModelListResult> t)
            {
                if (seq != _aiFetchSeq || !IsLoaded) return; // 窗口已关或有更新的一次拉取
                PopulateAiModels(t.Result);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void PopulateAiModels(AiClient.ModelListResult result)
        {
            var models = new List<string>(result.Models);
            // 当前 model 必须可见可选（不在清单 = 服务端已下线，仍保留兜底）
            if (_aiCurrentModel.Length > 0 && !models.Contains(_aiCurrentModel))
                models.Insert(0, _aiCurrentModel);

            string hint;
            if (result.Error.Length > 0 && result.Models.Count == 0)
            {
                hint = "获取模型列表失败: " + result.Error + "（可点「刷新」重试；不影响 AI 生成，仍用当前模型）";
                if (models.Count == 0)
                {
                    _aiPopulating = true;
                    AiModelBox.ItemsSource = null;
                    _aiPopulating = false;
                    SetHint(AiHint, hint);
                    return;
                }
            }
            else if (result.Error.Length > 0)
            {
                hint = "获取模型列表失败: " + result.Error + "（显示当前模型；不影响 AI 生成）";
            }
            else if (models.Count == 0)
            {
                hint = "服务端未返回任何模型（可点「刷新」重试）";
            }
            else
            {
                hint = "共 " + result.Models.Count + " 个模型，选择即生效";
            }

            _aiPopulating = true;
            try
            {
                AiModelBox.ItemsSource = models;
                AiModelBox.SelectedItem = _aiCurrentModel.Length > 0 && models.Contains(_aiCurrentModel)
                    ? _aiCurrentModel : (models.Count > 0 ? models[0] : null);
            }
            finally { _aiPopulating = false; }
            SetHint(AiHint, hint);
        }

        private void OnAiModelSelected(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded || _aiPopulating) return;
            var model = AiModelBox.SelectedItem as string;
            if (string.IsNullOrEmpty(model) || model == _aiCurrentModel) return;
            var error = AiClient.SelectModel(model);
            if (error != null)
            {
                // 写失败回滚显示（意图 ≠ 实况，Mino 教训）
                _aiPopulating = true;
                try { AiModelBox.SelectedItem = _aiCurrentModel; }
                finally { _aiPopulating = false; }
                SetHint(AiHint, "保存失败: " + error);
                return;
            }
            _aiCurrentModel = model;
            SetHint(AiHint, "已切换模型: " + model + "（下次生成即使用）");
        }

        // ---- 网页搜索（2026-11-19）：开关 + 引擎表（行内编辑即改即存）----

        private const string WebSearchIdleHint =
            "别名规则：主搜索框输入「别名 + 空格」（如 g 后按空格，再输关键词）回车即用该引擎搜索；列表末尾也会出现兜底条目。"
            + "地址里的 %s 会替换为搜索词，不含 %s 则直接打开该页面（适合 DeepSeek 等不支持 URL 带词的站点）。"
            + "另外，输入以 http(s):// 开头的网址可直接回车用浏览器打开，该功能不受本开关控制。";

        /// <summary>引擎行视图模型：单向读引擎字段，改动由事件处理器显式写回（无 INPC 依赖）。</summary>
        public sealed class WebEngineRow
        {
            public WebSearchEngine Engine;
            public bool IsDefault;
            public string Name { get { return Engine.Name; } }
            public string Alias { get { return Engine.Alias; } }
            public string Url { get { return Engine.Url; } }
            public bool Enabled { get { return Engine.Enabled; } }
        }

        private void RefreshWebEngines()
        {
            _webEnginePopulating = true;
            try
            {
                var rows = new List<WebEngineRow>();
                foreach (var engine in _config.WebSearchEngines)
                {
                    rows.Add(new WebEngineRow
                    {
                        Engine = engine,
                        IsDefault = string.Equals(engine.Name, _config.WebSearchDefault, StringComparison.OrdinalIgnoreCase)
                    });
                }
                WebEngineList.ItemsSource = null;
                WebEngineList.ItemsSource = rows;
                WebSearchEnabledCheck.IsChecked = _config.WebSearchEnabled;
            }
            finally { _webEnginePopulating = false; }
            SetHint(WebSearchHint, WebSearchIdleHint);
            SetHint(WebEngineHint, _config.WebSearchEngines.Count == 0
                ? "尚未配置引擎（可点「新增引擎」）"
                : "共 " + _config.WebSearchEngines.Count + " 个引擎，修改即时保存");
        }

        private void OnWebSearchEnabledChanged(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _webEnginePopulating) return;
            var enable = WebSearchEnabledCheck.IsChecked == true;
            _config.WebSearchEnabled = enable;
            _config.SaveWebSearch();
            SetHint(WebSearchHint, enable
                ? "已启用：输入「g 空格 关键词」回车即搜；列表末尾也会出现兜底条目"
                : "已关闭：别名与兜底条目都不再出现（URL 直开仍可用）");
        }

        private void OnWebEngineEnabledChanged(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _webEnginePopulating) return;
            var box = sender as CheckBox;
            var row = box != null ? box.DataContext as WebEngineRow : null;
            if (row == null) return;
            row.Engine.Enabled = box.IsChecked == true;
            _config.SaveWebSearch();
            SetHint(WebEngineHint, (row.Engine.Enabled ? "已启用：" : "已停用：") + row.Engine.Name);
        }

        private void OnWebEngineDefaultChecked(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _webEnginePopulating) return;
            var radio = sender as RadioButton;
            var row = radio != null ? radio.DataContext as WebEngineRow : null;
            if (row == null || row.IsDefault) return;
            _config.WebSearchDefault = row.Engine.Name;
            _config.SaveWebSearch();
            RefreshWebEngines();
            SetHint(WebEngineHint, "默认引擎：" + row.Engine.Name + "（兜底条目里排首位）");
        }

        /// <summary>名称 / 别名 / 地址失焦提交：非法值回滚到旧值并说明原因（意图 ≠ 实况）。</summary>
        private void OnWebEngineFieldCommitted(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            var box = sender as TextBox;
            var row = box != null ? box.DataContext as WebEngineRow : null;
            if (row == null) return;
            var tag = box.Tag as string ?? "";
            var value = (box.Text ?? "").Trim();

            if (tag == "name")
            {
                // 新增空行允许保持为空（等待填写），不报错不保存
                if (value.Length == 0 && row.Name.Length == 0) return;
                if (value.Length == 0) { box.Text = row.Name; SetHint(WebEngineHint, "名称不能为空"); return; }
                if (value == row.Name) { box.Text = value; return; }
                foreach (var other in _config.WebSearchEngines)
                {
                    if (ReferenceEquals(other, row.Engine)) continue;
                    if (string.Equals(other.Name, value, StringComparison.OrdinalIgnoreCase))
                    {
                        box.Text = row.Name;
                        SetHint(WebEngineHint, "名称已存在：" + value);
                        return;
                    }
                }
                var oldName = row.Engine.Name;
                row.Engine.Name = value;
                if (string.Equals(_config.WebSearchDefault, oldName, StringComparison.OrdinalIgnoreCase))
                    _config.WebSearchDefault = value;
                else if (_config.WebSearchDefault.Length == 0)
                    _config.WebSearchDefault = value; // 第一个填好名字的引擎自动成为默认（兜底条目需要默认引擎）
                _config.SaveWebSearch();
                SetHint(WebEngineHint, "名称已更新：" + value);
                return;
            }
            if (tag == "alias")
            {
                if (!WebSearch.IsAliasValid(value))
                {
                    box.Text = row.Alias;
                    SetHint(WebEngineHint, "别名不能包含空格（空格是触发分隔符）");
                    return;
                }
                var conflict = WebSearch.AliasConflict(value, row.Engine, _config.WebSearchEngines);
                if (conflict != null)
                {
                    box.Text = row.Alias;
                    SetHint(WebEngineHint, "别名已被「" + conflict + "」占用");
                    return;
                }
                if (value == row.Alias) return;
                row.Engine.Alias = value;
                _config.SaveWebSearch();
                SetHint(WebEngineHint, value.Length == 0 ? "已清除别名" : "别名已设为 " + value + "（输入后加空格进入搜索态）");
                return;
            }
            if (tag == "url")
            {
                if (value.Length == 0 && row.Url.Length == 0) return; // 新增空行：等待填写
                if (value.Length == 0) { box.Text = row.Url; SetHint(WebEngineHint, "搜索地址不能为空"); return; }
                // %s 换成样例词再校验，避免把占位符当成非法 URL
                if (!WebSearch.IsUrl(value.Replace(WebSearch.Placeholder, "test")))
                {
                    box.Text = row.Url;
                    SetHint(WebEngineHint, "地址必须是完整的 http/https 链接");
                    return;
                }
                if (value == row.Url) return;
                row.Engine.Url = value;
                _config.SaveWebSearch();
                SetHint(WebEngineHint, "搜索地址已更新");
            }
        }

        private void OnWebEngineDelete(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            var button = sender as Button;
            var row = button != null ? button.DataContext as WebEngineRow : null;
            if (row == null) return;
            var name = row.Engine.Name;
            var confirm = MessageBox.Show(this,
                string.IsNullOrEmpty(name) ? "确定删除这个未填写的引擎行？" : "确定删除引擎「" + name + "」？",
                "删除引擎", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            _config.WebSearchEngines.Remove(row.Engine);
            if (string.Equals(_config.WebSearchDefault, name, StringComparison.OrdinalIgnoreCase))
                _config.WebSearchDefault = _config.WebSearchEngines.Count > 0 ? _config.WebSearchEngines[0].Name : "";
            _config.SaveWebSearch();
            RefreshWebEngines();
            SetHint(WebEngineHint, "已删除：" + name);
        }

        private void OnWebEngineAdd(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            // 新增空行（2026-11-19 用户反馈）：不预填任何内容，placeholder 引导填写；
            // 未填完（名称或地址为空）的行不会出现在搜索结果（WebSearch 层按名称/地址有效性过滤）
            var added = new WebSearchEngine { Name = "", Alias = "", Url = "", Enabled = true };
            _config.WebSearchEngines.Add(added);
            _config.SaveWebSearch();
            RefreshWebEngines();
            SetHint(WebEngineHint, "已新增引擎行：请填写名称与搜索地址（填写后即时保存，别名可留空）");
        }

        private void OnClose(object sender, RoutedEventArgs e) { Close(); }

        // ---- 工作流（2026-11-25）：列表 + 编辑区 + 步骤类型专属表单 ----

        private sealed class WorkflowListRow
        {
            public WorkflowDef Def;
            public string Name { get { return Def.Name; } }
            public string StepCount { get { return Def.Steps.Count + " 步"; } }
        }

        private sealed class StepListRow
        {
            // 绑定成员必须是属性（WPF 绑定不认字段，2026-11-25 探针实测徽章/摘要空白）
            public WorkflowStep Step;
            public int Index;
            public string TypeBadge { get; set; }
            public System.Windows.Media.Brush BadgeBackground { get; set; }
            public System.Windows.Media.Brush BadgeForeground { get; set; }
            public string Summary { get; set; }
            public string DelayText { get { return Step.DelaySeconds.ToString(); } }
        }

        /// <summary>应用下拉条目：LaunchPath=启动依据（lnk/exe 原路径），PresetExe=参数档案匹配用（lnk 展开的 exe）。</summary>
        private sealed class AppChoice
        {
            public string Name;
            public string LaunchPath;
            public string PresetExe;
            public string Args;
            public bool IsBrowse;
            public List<string> PinyinVariants; // 构建时一次性展开缓存（2026-11-25 逐键 Expand 全量跑导致输入卡顿）
            public override string ToString() { return Name; }
        }

        private void RefreshWorkflowSection()
        {
            _workflowsPath = WorkflowStore.DefaultPath(
                System.IO.Path.GetDirectoryName(_config.FilePath));
            _workflows = WorkflowStore.Load(_workflowsPath);
            WorkflowEnabledCheck.IsChecked = _config.WorkflowEnabled;
            RefreshWorkflowList();
            SetHint(WorkflowHint, _config.WorkflowEnabled
                ? "已启用：主搜索框输入工作流名即可一键运行（步骤按序点火，延时不校验服务是否就绪）"
                : "已关闭：搜索框不出现工作流条目（编辑不受影响）");
        }

        private void RefreshWorkflowList()
        {
            _workflowPopulating = true;
            try
            {
                var rows = new List<WorkflowListRow>();
                foreach (var def in _workflows) rows.Add(new WorkflowListRow { Def = def });
                WorkflowList.ItemsSource = null;
                WorkflowList.ItemsSource = rows;
                // 保持编辑中的行选中
                for (var i = 0; i < rows.Count; i++)
                    if (rows[i].Def == _editing) { WorkflowList.SelectedIndex = i; break; }
            }
            finally { _workflowPopulating = false; }
            SetHint(WorkflowListHint, _workflows.Count == 0
                ? "尚无工作流（可点「新增工作流」）"
                : "共 " + _workflows.Count + " 个工作流，修改即时保存");
        }

        private void SaveWorkflows()
        {
            try { WorkflowStore.Save(_workflowsPath, _workflows); }
            catch (Exception ex) { SetHint(WorkflowListHint, "保存失败：" + ex.Message); }
        }

        private void OnWorkflowEnabledChanged(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            var enable = WorkflowEnabledCheck.IsChecked == true;
            _config.SaveWorkflowEnabled(enable);
            SetHint(WorkflowHint, enable
                ? "已启用：主搜索框输入工作流名即可一键运行"
                : "已关闭：搜索框不出现工作流条目（编辑不受影响）");
        }

        private void OnWorkflowAdd(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            var name = "新工作流";
            var n = 2;
            while (_workflows.Exists(w => string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase)))
                name = "新工作流" + n++;
            var def = new WorkflowDef { Name = name };
            _workflows.Add(def);
            SaveWorkflows();
            RefreshWorkflowList();
            SelectWorkflow(def);
            SetHint(WorkflowListHint, "已新增：修改名称并添加步骤（修改即时保存）");
        }

        private void OnWorkflowDelete(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            var button = sender as Button;
            var row = button != null ? button.DataContext as WorkflowListRow : null;
            if (row == null) return;
            var confirm = MessageBox.Show(this,
                "确定删除工作流「" + row.Def.Name + "」？该操作不可恢复。",
                "删除工作流", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            _workflows.Remove(row.Def);
            if (_editing == row.Def) CollapseWorkflowEditor();
            SaveWorkflows();
            RefreshWorkflowList();
            SetHint(WorkflowListHint, "已删除：" + row.Def.Name);
        }

        private void OnWorkflowSelected(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded || _workflowPopulating) return;
            var row = WorkflowList.SelectedItem as WorkflowListRow;
            if (row == null) return;
            SelectWorkflow(row.Def);
        }

        private void SelectWorkflow(WorkflowDef def)
        {
            _editing = def;
            _editingStep = null;
            _argsTemplateDirty = false;
            WorkflowEditor.Visibility = Visibility.Visible;
            WorkflowNameBox.Text = def.Name;
            SetHint(WorkflowNameHint, "工作流名即主搜索框的搜索词，须唯一");
            RefreshStepList();
            BuildStepEditor();
        }

        private void CollapseWorkflowEditor()
        {
            _editing = null;
            _editingStep = null;
            WorkflowEditor.Visibility = Visibility.Collapsed;
            StepEditorHost.Content = null;
        }

        private void OnWorkflowEditorDone(object sender, RoutedEventArgs e)
        {
            CollapseWorkflowEditor();
            RefreshWorkflowList();
        }

        private void OnWorkflowNameCommitted(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _editing == null) return;
            var value = WorkflowNameBox.Text.Trim();
            if (value.Length == 0)
            {
                WorkflowNameBox.Text = _editing.Name;
                SetHint(WorkflowNameHint, "名称不能为空");
                return;
            }
            if (_workflows.Exists(w => w != _editing && string.Equals(w.Name, value, StringComparison.OrdinalIgnoreCase)))
            {
                WorkflowNameBox.Text = _editing.Name;
                SetHint(WorkflowNameHint, "名称与其他工作流重复");
                return;
            }
            if (value == _editing.Name) return;
            _editing.Name = value;
            SaveWorkflows();
            RefreshWorkflowList();
            SetHint(WorkflowNameHint, "名称已更新");
        }

        private void OnWorkflowNameKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                OnWorkflowNameCommitted(sender, e);
                WorkflowNameBox.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            }
        }

        private void RefreshStepList()
        {
            _workflowPopulating = true;
            try
            {
                var rows = new List<StepListRow>();
                if (_editing != null)
                {
                    for (var i = 0; i < _editing.Steps.Count; i++) rows.Add(MakeStepRow(_editing.Steps[i], i));
                }
                StepList.ItemsSource = null;
                StepList.ItemsSource = rows;
                for (var i = 0; i < rows.Count; i++)
                    if (rows[i].Step == _editingStep) { StepList.SelectedIndex = i; break; }
            }
            finally { _workflowPopulating = false; }
            SetHint(StepListHint, _editing != null && _editing.Steps.Count == 0
                ? "还没有步骤（点「＋ 添加步骤」）"
                : _editing != null ? "选中步骤行可在下方编辑明细" : "");
        }

        private StepListRow MakeStepRow(WorkflowStep step, int index)
        {
            string badge;
            Brush bg, fg;
            if (step.Type == WorkflowStepType.Cmd)
            {
                badge = "CMD";
                bg = GetBrush("Accent.Soft");
                fg = GetBrush("Accent");
            }
            else if (step.Type == WorkflowStepType.Path)
            {
                // 徽章语义 = 打开文件夹/网址（explorer 或默认浏览器），不用「路径」避免与执行路径混淆（2026-11-25 用户反馈）
                badge = "文件夹/网址";
                bg = GetBrush("Diff.Add.Bg");
                fg = GetBrush("Text.Success");
            }
            else
            {
                badge = "应用";
                bg = GetBrush("Diff.Gap.Bg");
                fg = GetBrush("Text.Secondary");
            }
            return new StepListRow
            {
                Step = step,
                Index = index,
                TypeBadge = badge,
                BadgeBackground = bg,
                BadgeForeground = fg,
                Summary = step.Summary(),
            };
        }

        private System.Windows.Media.Brush GetBrush(string key)
        {
            return (System.Windows.Media.Brush)FindResource(key);
        }

        private void OnStepSelected(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded || _workflowPopulating) return;
            var row = StepList.SelectedItem as StepListRow;
            _editingStep = row != null ? row.Step : null;
            _argsTemplateDirty = _editingStep != null && _argsTemplateDirty; // 换步骤重置模板脏标记
            if (_editingStep == null) _argsTemplateDirty = false;
            BuildStepEditor();
        }

        private void OnStepAdd(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _editing == null) return;
            StepTypePopup.IsOpen = true;
        }

        private void OnStepTypeApp(object sender, RoutedEventArgs e)
        {
            AddStep(new WorkflowStep { Type = WorkflowStepType.App, ArgsTemplate = "{path}" });
        }

        private void OnStepTypeCmd(object sender, RoutedEventArgs e)
        {
            AddStep(new WorkflowStep { Type = WorkflowStepType.Cmd });
        }

        private void OnStepTypePath(object sender, RoutedEventArgs e)
        {
            AddStep(new WorkflowStep { Type = WorkflowStepType.Path });
        }

        private void AddStep(WorkflowStep step)
        {
            StepTypePopup.IsOpen = false;
            _editing.Steps.Add(step);
            _editingStep = step;
            _argsTemplateDirty = false;
            SaveWorkflows();
            RefreshStepList();
            BuildStepEditor();
            SetHint(StepListHint, "已添加步骤：请在下方表单填写明细");
        }

        private void OnStepDelete(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _editing == null) return;
            var button = sender as Button;
            var row = button != null ? button.DataContext as StepListRow : null;
            if (row == null) return;
            _editing.Steps.RemoveAt(row.Index);
            if (_editingStep == row.Step) { _editingStep = null; StepEditorHost.Content = null; }
            SaveWorkflows();
            RefreshStepList();
        }

        private void OnStepDelayCommitted(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _editing == null) return;
            var box = sender as TextBox;
            var row = box != null ? box.DataContext as StepListRow : null;
            if (row == null) return;
            int seconds;
            if (!int.TryParse(box.Text.Trim(), out seconds) || seconds < 0) seconds = row.Step.DelaySeconds;
            if (seconds > 3600) seconds = 3600;
            if (seconds != row.Step.DelaySeconds)
            {
                row.Step.DelaySeconds = seconds;
                SaveWorkflows();
                SetHint(StepListHint, "延时已更新：" + seconds + "s");
            }
            if (box.Text.Trim() != seconds.ToString()) box.Text = seconds.ToString(); // 非法值回滚
        }

        // ---- 步骤编辑表单（按类型构建）----

        private void BuildStepEditor()
        {
            StepEditorHost.Content = null;
            _argsNoteText = null;
            _argsTemplateBox = null;
            if (_editing == null || _editingStep == null) return;
            var step = _editingStep;
            var panel = new StackPanel();

            if (step.Type == WorkflowStepType.App)
            {
                panel.Children.Add(MakeLabelRow("应用", MakeAppCombo(step), 0));
                panel.Children.Add(MakeLabelRow("打开路径", MakePathPickerRow(step, value =>
                {
                    step.OpenPath = value;
                    SaveWorkflows();
                }), 8));
                var argsBox = new TextBox
                {
                    Height = 26,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    ToolTip = "{path} 会被替换为「打开路径」（含空格自动加引号）；模板不含 {path} 则不传路径"
                };
                argsBox.Text = step.ArgsTemplate;
                _argsTemplateBox = argsBox;
                argsBox.LostFocus += (s, ev) =>
                {
                    step.ArgsTemplate = argsBox.Text;
                    _argsTemplateDirty = true;
                    SaveWorkflows();
                };
                panel.Children.Add(MakeLabelRow("启动参数", argsBox, 8));

                var note = new TextBlock
                {
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = GetBrush("Text.Secondary"),
                    Margin = new Thickness(0, 4, 0, 0),
                    Text = WorkflowArgs.PresetNote(step.Exe)
                };
                _argsNoteText = note;
                panel.Children.Add(note);

                var aiStatus = AiClient.Status();
                if (aiStatus.Available)
                {
                    var aiButton = new Button { Content = "问 AI 该如何启动", Margin = new Thickness(0, 8, 0, 0) };
                    aiButton.Click += (s, ev) => OnAskAiLaunchArgs(aiButton, step, note);
                    panel.Children.Add(aiButton);
                }
                else
                {
                    panel.Children.Add(new TextBlock
                    {
                        FontSize = 12,
                        Foreground = GetBrush("Text.Placeholder"),
                        Margin = new Thickness(0, 8, 0, 0),
                        Text = "配置 AI 后（AI 页）可让 AI 推荐该应用的启动参数"
                    });
                }
            }
            else if (step.Type == WorkflowStepType.Cmd)
            {
                panel.Children.Add(MakeLabelRow("项目目录", MakePathPickerRow(step, value =>
                {
                    step.Dir = value;
                    SaveWorkflows();
                }), 0));
                var commandBox = new TextBox
                {
                    Height = 26,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Text = step.Command,
                    ToolTip = "将在新 CMD 窗口中执行（窗口保持打开，适合 npm run dev 等常驻服务）"
                };
                commandBox.LostFocus += (s, ev) => { step.Command = commandBox.Text; SaveWorkflows(); RefreshStepList(); };
                panel.Children.Add(MakeLabelRow("命令", commandBox, 8));
                // 管理员运行（2026-11-30）：仅 cmd 步骤提供；勾选后 launch 走 ShellExecute runas 触发 UAC。
                // 放在命令输入框正下方（而非说明文字之后）——设置窗右列是 ScrollViewer，工作流页较长，
                // 排在末尾会被窗口底部截住、用户以为没有这个选项（2026-11-30 用户反馈「勾选框在哪里」）。
                // 每步独立进程、权限不传递；勾选的步骤点火时各自弹一次 UAC，取消则该步失败可重试。
                var adminCheck = new CheckBox
                {
                    Content = "以管理员身份运行（运行时弹 UAC）",
                    Margin = new Thickness(80, 6, 0, 0), // 与上方字段内容列左对齐（标签列 80 DIP）
                    ToolTip = "勾选后该 CMD 步骤以管理员权限启动。注意：每个步骤是独立进程，权限不传递给后续步骤。"
                };
                var populatingAdmin = true; // 构造期置 IsChecked 会触发 Checked/Unchecked，守卫避免无谓保存/重入
                adminCheck.Checked += (s, ev) => { if (!_loaded || populatingAdmin) return; step.RunAsAdmin = true; SaveWorkflows(); RefreshStepList(); };
                adminCheck.Unchecked += (s, ev) => { if (!_loaded || populatingAdmin) return; step.RunAsAdmin = false; SaveWorkflows(); RefreshStepList(); };
                adminCheck.IsChecked = step.RunAsAdmin;
                populatingAdmin = false;
                panel.Children.Add(adminCheck);
                panel.Children.Add(new TextBlock
                {
                    FontSize = 12,
                    Foreground = GetBrush("Text.Secondary"),
                    Margin = new Thickness(0, 4, 0, 0),
                    Text = "命令将在指定目录的新 CMD 窗口执行，PyTools 不管理其生命周期。"
                });
            }
            else
            {
                panel.Children.Add(MakeLabelRow("文件夹或网址", MakePathPickerRow(step, value =>
                {
                    step.Target = value;
                    SaveWorkflows();
                    RefreshStepList();
                }), 0));
                panel.Children.Add(new TextBlock
                {
                    FontSize = 12,
                    Foreground = GetBrush("Text.Secondary"),
                    Margin = new Thickness(0, 4, 0, 0),
                    Text = "输入文件夹路径用资源管理器打开，输入 http(s) 网址用默认浏览器打开。"
                });
            }

            StepEditorHost.Content = panel;
        }

        private async void OnAskAiLaunchArgs(Button button, WorkflowStep step, TextBlock note)
        {
            button.IsEnabled = false;
            button.Content = "询问中…";
            try
            {
                var pathKind = "文件夹";
                var path = (step.OpenPath ?? "").Trim();
                if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) pathKind = "网址";
                else if (System.IO.File.Exists(path)) pathKind = "文件";
                var result = await AiClient.SuggestLaunchArgsAsync(
                    System.IO.Path.GetFileNameWithoutExtension(step.Exe), step.Exe, pathKind);
                if (result.Ok)
                {
                    step.ArgsTemplate = result.ArgsTemplate;
                    _argsTemplateDirty = true;
                    SaveWorkflows();
                    if (_argsTemplateBox != null) _argsTemplateBox.Text = result.ArgsTemplate;
                    note.Text = result.Note.Length > 0 ? result.Note : WorkflowArgs.PresetNote(step.Exe);
                    SetHint(StepListHint, "AI 已给出启动参数模板：" + result.ArgsTemplate);
                }
                else
                {
                    SetHint(StepListHint, "AI 未能给出建议：" + result.Error + "（可手动填写参数模板）");
                }
            }
            finally
            {
                button.IsEnabled = true;
                button.Content = "问 AI 该如何启动";
            }
        }

        /// <summary>应用选择框（2026-11-25 用户反馈：两件套「下拉 + 下方筛选框」操作别扭）：
        /// 自绘单输入框 + 实时过滤浮层——输入即按名称/路径/拼音首字母包含匹配并过滤，
        /// 点右侧箭头展开全部，↓↑ 选择、Enter 确认、Esc 关浮层恢复已选文本，「浏览其他程序…」始终兜底可见。
        /// 视觉沿用 ComboBox 隐式样式的令牌与 ComboBoxItem 行样式。</summary>
        private FrameworkElement MakeAppCombo(WorkflowStep step)
        {
            var choices = BuildAppChoices();
            AppChoice committed = null;
            foreach (var c in choices)
                if (!c.IsBrowse && string.Equals(c.LaunchPath, step.Exe, StringComparison.OrdinalIgnoreCase))
                {
                    committed = c;
                    break;
                }

            var root = new Grid { Height = 26 };

            var box = new TextBox
            {
                Padding = new Thickness(8, 0, 26, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "输入名称 / 路径 / 拼音首字母筛选；↓↑ 选择，Enter 确认，Esc 恢复"
            };
            var hint = new TextBlock
            {
                Text = "搜索并选择应用（名称 / 路径 / 拼音首字母）",
                Foreground = GetBrush("Text.Placeholder"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(17, 0, 0, 0), // 初值；Loaded 后按光标实测 x 重设（PositionHint）
                IsHitTestVisible = false
            };

            // 占位起点运行时测量（2026-11-27 用户约定：光标不紧贴占位首字，间隔 ~5px）。
            // 光标真实 x 无法静态推算——模板 Border + PART_ContentHost Margin(Padding) 与 TextBox
            // 内部 padding 叠加出的实际文本起点比「border+padding」更靠右（历史上 margin
            // 3/9/11/13 DIP 四次硬编码全翻车）——用 GetRectFromCharacterIndex(0) 拿光标位，
            // 加光标宽（≈1 DIP）+ 2.5 DIP 间隔（200% DPI 下即 5px），任意 DPI 恒成立。
            void PositionHint()
            {
                box.Dispatcher.BeginInvoke(new Action(() =>
                {
                    var r0 = box.GetRectFromCharacterIndex(0);
                    hint.Margin = new Thickness(r0.X + 3.5, 0, 0, 0);
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            box.Loaded += (s, e) => PositionHint();

            // 右侧箭头：透明热区 + 自绘箭头（沿用 ComboBox 模板同款视觉）
            var arrowHot = new Border
            {
                Width = 26,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand
            };
            var arrow = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M0,0 L4,4 L8,0"),
                Stroke = GetBrush("Text.Secondary"),
                StrokeThickness = 1.3,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 9, 1),
                IsHitTestVisible = false
            };

            // 浮层：仿 ComboBox 下拉（同样的外边距 / 令牌 / 阴影），行用 ComboBoxItem 吃既有行样式
            var listPanel = new StackPanel();
            var scroll = new ScrollViewer
            {
                Margin = new Thickness(3),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = listPanel
            };
            var dropBorder = new Border
            {
                Background = GetBrush("Bg.Input"),
                BorderBrush = GetBrush("Border.Input"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                MaxHeight = 232,
                SnapsToDevicePixels = true,
                Child = scroll,
                Effect = TryFindResource("Fx.WindowShadow") as System.Windows.Media.Effects.Effect
            };
            dropBorder.SetBinding(FrameworkElement.MinWidthProperty,
                new System.Windows.Data.Binding("ActualWidth") { Source = root });
            var dropHost = new Grid { Margin = new Thickness(8, 3, 8, 10) };
            dropHost.Children.Add(dropBorder);
            var popup = new Popup
            {
                AllowsTransparency = true,
                Placement = PlacementMode.Bottom,
                PlacementTarget = root,
                VerticalOffset = -3,
                HorizontalOffset = -8,
                StaysOpen = false,
                Focusable = false,
                PopupAnimation = PopupAnimation.None, // 逐键重刷内容，Fade 动画会放大「等一拍才显示」的延迟感（2026-11-25 用户反馈卡顿）
                Child = dropHost
            };

            bool suppressRestore = false;  // 提交路径主动关浮层：Closed 处理器不回滚文本（Closed 异步触发，提交处置 true、消费处清零）
            bool programmaticText = false; // 程序写文本期间不做过滤/开浮层
            Action<string> setText = value =>
            {
                programmaticText = true;
                try { box.Text = value; }
                finally { programmaticText = false; }
                hint.Visibility = box.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
            };
            setText(committed != null ? committed.Name : "");

            Func<AppChoice, string, bool> matches = (c, q) =>
            {
                if (c.IsBrowse) return true; // 浏览兜底始终可见
                if (q.Length == 0) return true;
                if (c.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if ((c.PresetExe ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (c.LaunchPath != null && c.LaunchPath.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (c.PinyinVariants != null) // 预缓存（BuildAppChoices 时展开），逐键零拼音开销
                    foreach (var initials in c.PinyinVariants)
                        if (initials.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                return false;
            };

            void Rebuild()
            {
                listPanel.Children.Clear();
                var q = box.Text.Trim();
                const int maxRows = 50; // 渲染上限：无虚拟化的 StackPanel 全量建视觉树逐键重刷会卡（2026-11-25 用户反馈）
                var shown = 0;
                foreach (var c in choices)
                {
                    if (!matches(c, q)) continue;
                    if (shown >= maxRows)
                    {
                        var more = new ComboBoxItem { Focusable = false, IsEnabled = false };
                        more.Content = new TextBlock
                        {
                            Text = "结果过多，仅显示前 " + maxRows + " 条，请继续输入缩小范围",
                            Foreground = GetBrush("Text.Secondary"),
                            FontSize = 11,
                            Margin = new Thickness(10, 4, 10, 4)
                        };
                        listPanel.Children.Add(more);
                        break;
                    }
                    var captured = c;
                    var item = new ComboBoxItem { Tag = captured, Focusable = false };
                    item.Content = MakeAppChoiceRow(captured);
                    // 必须走 Preview：ListBoxItem（ComboBoxItem 基类）按下捕获鼠标、抬起把
                    // MouseLeftButtonUp 标 Handled，普通 += 处理器收不到（2026-11-27 用户反馈点击选不中）
                    item.PreviewMouseLeftButtonUp += (s2, e2) => Commit(captured);
                    listPanel.Children.Add(item);
                    shown++;
                }
                HighlightAt(0);
            }

            void HighlightAt(int index)
            {
                int seen = 0;
                foreach (var child in listPanel.Children)
                {
                    var item = child as ComboBoxItem;
                    if (item == null || !item.IsEnabled) continue; // 跳过「结果过多」禁用提示行，避免高亮移上去
                    item.IsSelected = seen == index;
                    if (item.IsSelected) item.BringIntoView();
                    seen++;
                }
            }

            void MoveHighlight(int delta)
            {
                int count = 0, current = 0;
                foreach (var child in listPanel.Children)
                {
                    var item = child as ComboBoxItem;
                    if (item == null || !item.IsEnabled) continue;
                    if (item.IsSelected) current = count;
                    count++;
                }
                if (count == 0) return;
                int next = Math.Max(0, Math.Min(count - 1, current + delta));
                if (next != current) HighlightAt(next);
            }

            AppChoice SelectedChoice()
            {
                foreach (var child in listPanel.Children)
                {
                    var item = child as ComboBoxItem;
                    if (item != null && item.IsEnabled && item.IsSelected) return item.Tag as AppChoice;
                }
                return null;
            }

            void Commit(AppChoice choice)
            {
                if (choice == null) return;
                if (choice.IsBrowse)
                {
                    var dialog = new Microsoft.Win32.OpenFileDialog
                    {
                        Title = "选择程序",
                        Filter = "程序 (*.exe;*.lnk)|*.exe;*.lnk|所有文件 (*.*)|*.*"
                    };
                    if (dialog.ShowDialog(this) == true)
                    {
                        var browsed = MakeChoiceFromFile(dialog.FileName);
                        var list = new List<AppChoice> { browsed };
                        foreach (var c in choices) if (!c.IsBrowse) list.Add(c);
                        list.Add(new AppChoice { Name = "浏览其他程序…", IsBrowse = true });
                        choices = list;
                        committed = browsed;
                        suppressRestore = true;
                        popup.IsOpen = false;
                        setText(browsed.Name);
                        ApplyAppChoice(step, browsed);
                    }
                    else
                    {
                        suppressRestore = true;
                        popup.IsOpen = false;
                    }
                    return;
                }
                committed = choice;
                suppressRestore = true;
                popup.IsOpen = false;
                setText(choice.Name);
                ApplyAppChoice(step, choice);
            }

            void OpenFull()
            {
                setText(""); // 箭头意图是「看全部」：清掉筛选文本，关闭时不提交则恢复已选名
                popup.IsOpen = true;
                Rebuild();
            }

            box.TextChanged += (s, e) =>
            {
                if (programmaticText) return;
                hint.Visibility = box.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
                if (!popup.IsOpen) popup.IsOpen = true;
                Rebuild();
            };
            // 必须走 PreviewKeyDown：TextBoxBase 类处理器把 ↑↓ 标 Handled（光标移动），
            // 普通 KeyDown += 处理器收不到（2026-11-27 用户反馈方向键无效）
            box.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Down)
                {
                    e.Handled = true;
                    if (!popup.IsOpen) { OpenFull(); return; }
                    MoveHighlight(1);
                }
                else if (e.Key == Key.Up)
                {
                    if (popup.IsOpen)
                    {
                        e.Handled = true;
                        MoveHighlight(-1);
                    }
                }
                else if (e.Key == Key.Enter)
                {
                    if (popup.IsOpen)
                    {
                        e.Handled = true;
                        var picked = SelectedChoice();
                        if (picked != null) Commit(picked);
                    }
                }
                else if (e.Key == Key.Escape && popup.IsOpen)
                {
                    e.Handled = true;
                    popup.IsOpen = false; // Closed 处理器恢复已选文本
                }
            };
            arrowHot.MouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                if (popup.IsOpen) popup.IsOpen = false;
                else
                {
                    box.Focus();
                    OpenFull();
                }
            };
            popup.Closed += (s, e) =>
            {
                listPanel.Children.Clear();
                if (suppressRestore)
                {
                    suppressRestore = false;
                    return;
                }
                setText(committed != null ? committed.Name : "");
            };

            root.Children.Add(box);
            root.Children.Add(hint);
            root.Children.Add(arrow);
            root.Children.Add(arrowHot);
            return root;
        }

        /// <summary>应用选择行：名称 + 右侧路径灰色小字（浏览项路径为空）。</summary>
        private FrameworkElement MakeAppChoiceRow(AppChoice c)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            // 名称不设局部前景：继承 ComboBoxItem 行样式（选中变蓝字）
            var name = new TextBlock
            {
                Text = c.Name,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var path = new TextBlock
            {
                Text = c.IsBrowse ? "" : (c.LaunchPath ?? ""),
                Foreground = GetBrush("Text.Secondary"),
                FontSize = 11,
                MaxWidth = 240,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(name, 0);
            Grid.SetColumn(path, 1);
            grid.Children.Add(name);
            grid.Children.Add(path);
            grid.ToolTip = c.IsBrowse ? "弹出文件对话框选择任意程序" : c.LaunchPath;
            return grid;
        }

        private List<AppChoice> BuildAppChoices()
        {
            var result = new List<AppChoice>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in _index.Apps)
            {
                if (entry.IsCommand || string.IsNullOrEmpty(entry.Path)) continue;
                var key = entry.TargetPath.Length > 0 ? entry.TargetPath : entry.Path;
                if (!seen.Add(entry.Name + "|" + key)) continue;
                result.Add(new AppChoice
                {
                    Name = entry.Name,
                    LaunchPath = entry.Path,
                    PresetExe = key,
                    Args = entry.Args ?? "",
                    PinyinVariants = Pinyin.Ready ? Pinyin.Expand(entry.Name) : null
                });
            }
            result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            result.Add(new AppChoice { Name = "浏览其他程序…", IsBrowse = true });
            return result;
        }

        private AppChoice MakeChoiceFromFile(string path)
        {
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                ShellLink.LinkInfo info;
                if (ShellLink.TryResolve(path, out info))
                {
                    return new AppChoice
                    {
                        Name = System.IO.Path.GetFileNameWithoutExtension(path),
                        LaunchPath = path,
                        PresetExe = info.Target,
                        Args = info.Arguments ?? ""
                    };
                }
                return new AppChoice
                {
                    Name = System.IO.Path.GetFileNameWithoutExtension(path),
                    LaunchPath = path,
                    PresetExe = path,
                    Args = ""
                };
            }
            return new AppChoice
            {
                Name = System.IO.Path.GetFileNameWithoutExtension(path),
                LaunchPath = path,
                PresetExe = path,
                Args = ""
            };
        }

        private void ApplyAppChoice(WorkflowStep step, AppChoice choice)
        {
            step.Exe = choice.LaunchPath;
            if (!_argsTemplateDirty)
                step.ArgsTemplate = WorkflowArgs.PresetTemplate(choice.PresetExe, choice.Args);
            SaveWorkflows();
            RefreshStepList();
            if (_argsTemplateBox != null) _argsTemplateBox.Text = step.ArgsTemplate;
            if (_argsNoteText != null) _argsNoteText.Text = WorkflowArgs.PresetNote(choice.PresetExe);
            SetHint(StepListHint, "应用已设置：" + choice.Name);
        }

        /// <summary>「路径 + 浏览」行：文本框 + 文件夹浏览按钮（网址手动输入）。</summary>
        private Grid MakePathPickerRow(WorkflowStep step, Action<string> commit)
        {
            var box = new TextBox
            {
                Height = 26,
                VerticalContentAlignment = VerticalAlignment.Center,
                Text = CurrentPathValue(step)
            };
            box.LostFocus += (s, ev) =>
            {
                if (box.Text != CurrentPathValue(step))
                {
                    commit(box.Text.Trim());
                }
            };
            box.KeyDown += (s, ev) =>
            {
                if (ev.Key == Key.Enter)
                {
                    ev.Handled = true;
                    commit(box.Text.Trim());
                    box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                }
            };
            var browse = new Button { Content = "浏览…", Margin = new Thickness(8, 0, 0, 0) };
            browse.Click += (s, ev) =>
            {
                using (var dialog = new System.Windows.Forms.FolderBrowserDialog())
                {
                    dialog.ShowNewFolderButton = false;
                    var current = box.Text.Trim();
                    if (System.IO.Directory.Exists(current)) dialog.SelectedPath = current;
                    if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    {
                        box.Text = dialog.SelectedPath;
                        commit(dialog.SelectedPath);
                    }
                }
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(box, 0);
            Grid.SetColumn(browse, 1);
            grid.Children.Add(box);
            grid.Children.Add(browse);
            return grid;
        }

        private static string CurrentPathValue(WorkflowStep step)
        {
            if (step.Type == WorkflowStepType.Cmd) return step.Dir;
            if (step.Type == WorkflowStepType.Path) return step.Target;
            return step.OpenPath;
        }

        /// <summary>标签行：左标签 + 右内容（content 内部自行布局）。</summary>
        private Grid MakeLabelRow(string label, FrameworkElement content, double topMargin)
        {
            var grid = new Grid { Margin = new Thickness(0, topMargin, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) }); // 2026-11-25：64 装不下 6 字标签「文件夹或网址」（72+），溢出被输入框盖住
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var text = new TextBlock
            {
                Text = label,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Foreground = GetBrush("Text.Secondary")
            };
            Grid.SetColumn(text, 0);
            Grid.SetColumn(content, 1);
            grid.Children.Add(text);
            grid.Children.Add(content);
            return grid;
        }
    }
}
