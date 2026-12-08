using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PyTools.Core;

namespace PyTools.Views
{
    /// <summary>结果条目视图模型：图标异步填充、角标锚定可视区（滚动后对可见行重编号）。</summary>
    public sealed class ItemVM : INotifyPropertyChanged, IBadgedItem
    {
        private string _badge = "";
        private ImageSource _icon; // ImageSource：应用图标是 BitmapImage，路径条目的目录图标是 shell 取来的 BitmapSource

        public AppEntry Entry;
        public string Name { get { return Entry.Name; } }

        /// <summary>副标题：路径条目走「目标路径（可能带路径不存在标注）」，收藏条目同理，其余仍为 TargetPath ?? Path。</summary>
        public string PathText
        {
            get
            {
                if (PathQuery.IsPathEntry(Entry)) return PathQuery.SubtitleOf(Entry);
                if (Favorites.IsFavEntry(Entry)) return Favorites.SubtitleOf(Entry);
                return string.IsNullOrEmpty(Entry.TargetPath) ? Entry.Path : Entry.TargetPath;
            }
        }

        /// <summary>行右侧来源标签：收藏条目显示所属组名（无前缀全局搜索时用于区分应用行）。</summary>
        public string GroupTag
        {
            get
            {
                if (!Favorites.IsKind(Entry, Favorites.KindItem)) return "";
                return Entry.GroupName ?? "";
            }
        }

        public Visibility GroupTagVisible
        {
            get { return GroupTag.Length > 0 && !HideGroupTag ? Visibility.Visible : Visibility.Collapsed; }
        }

        /// <summary>组视图内隐藏来源标签（已经在「收藏夹 · 素材」里了，再标组名是冗余）。</summary>
        public bool HideGroupTag;

        /// <summary>失效条目（仅收藏条目）：整行置灰，不弹窗不打断。</summary>
        public bool IsDeadLink
        {
            get { return Favorites.IsKind(Entry, Favorites.KindItem) && !Favorites.Exists(Entry.Path); }
        }

        /// <summary>置灰行：失效收藏条目，或显式 Disabled（窗口排布的「恢复」无快照时）。</summary>
        public double RowOpacity { get { return IsDeadLink || (Entry != null && Entry.Disabled) ? 0.45 : 1.0; } }

        /// <summary>内置工具矢量图标（按 IconKey 从应用资源取 Themes/Icons.xaml 的 Geometry；一次性，不变化）。</summary>
        public Geometry IconGeometry
        {
            get
            {
                if (Entry == null || Entry.IconKey.Length == 0 || Application.Current == null) return null;
                return Application.Current.TryFindResource(Entry.IconKey) as Geometry;
            }
        }

        /// <summary>首字头像可见性：图片与矢量图标都没有时显示（应用图标异步加载后自动隐藏）。</summary>
        public Visibility FallbackVisible
        {
            get { return Icon == null && IconGeometry == null ? Visibility.Visible : Visibility.Collapsed; }
        }

        /// <summary>首字头像文字：标题首字符（v1 口径 title[0]，中文直接取首字）。</summary>
        public string FallbackLetter
        {
            get { return string.IsNullOrEmpty(Entry.Name) ? "" : Entry.Name.Substring(0, 1); }
        }

        public ImageSource Icon
        {
            get { return _icon; }
            set
            {
                _icon = value;
                if (PropertyChanged != null)
                {
                    PropertyChanged(this, new PropertyChangedEventArgs("Icon"));
                    PropertyChanged(this, new PropertyChangedEventArgs("FallbackVisible")); // 首字头像让位
                }
            }
        }

        public string Badge
        {
            get { return _badge; }
            set { if (_badge != value) { _badge = value; if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs("Badge")); } }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    public partial class SummonView : UserControl, ISearchFocusable
    {
        private readonly List<ItemVM> _items = new List<ItemVM>();
        private readonly DispatcherTimer _toastTimer;
        private readonly DispatcherTimer _focusRetry;     // 抢焦点重试（单实例防重入）
        private readonly List<char> _pendingKeys = new List<char>(); // 焦点未就绪期间缓冲的键入字符（呼出吃字根治）
        private int _generation; // 结果集换代号：过期结果/图标回调作废依据，也是异步取消令牌
        private string _renderedQuery; // 最近一次成功回贴的查询：Enter/方向键前比对，未回贴到当前输入则同步补算
        private ScrollViewer _scroll;
        private bool _actionMode;      // Ctrl+Enter 动作面板：独立浮层 + 自带过滤输入框
        private AppEntry _actionTarget; // 操作模式的目标条目
        private bool _toolListMode;    // 工具列表模式（tools 条目回车进入）：列表只展示内置工具
        private bool _searchMode;      // 引擎别名前缀态（2026-11-19）：输入「别名+空格」进入，不出列表
        private WebSearchEngine _searchEngine;
        private bool _suppressAliasTrigger; // 进入/退出前缀态时改文本不得再次触发别名解析

        public SummonView()
        {
            InitializeComponent();
            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
            _toastTimer.Tick += delegate { _toastTimer.Stop(); HideToast(); };
            _wrapTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
            _wrapTimer.Tick += delegate { WrapHint.Visibility = Visibility.Collapsed; _wrapTimer.Stop(); };
            _focusRetry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _focusRetry.Tick += delegate { FocusSearchTick(); };
            PreviewTextInput += OnViewPreviewTextInput; // 焦点未就绪期缓冲键入（2026-11-27 呼出吃字）
            PART_List.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnListScrollChanged));
            PART_List.PreviewMouseLeftButtonUp += OnListClick;
            SearchBox.TextChanged += delegate { OnSearchTextChanged(); };
            // 输入法预输入监视（2026-12-07）：组字期间挂起刷新，上屏后补一次（见 OnSearchTextChanged）。
            _ime = ImeGuard.Attach(SearchBox);
            _ime.Ended += OnImeCompositionEnded;
            Actions.Invoked += OnActionInvoked;            // 面板选中执行 → 交给 App 层
            Actions.Dismissed += ExitActionModeInternal;    // Esc/Tab 收起 → 退出动作态
            PreviewKeyDown += OnViewPreviewKeyDown;
            PreviewMouseLeftButtonUp += OnViewPreviewMouseUp; // 底部「操作」键帽的鼠标呼出（根级 hit test）
            Loaded += delegate { _scroll = ListBadgeHelper.FindScroll(PART_List); };
            // 悬停滑移块（2026-12-02）：鼠标在哪行，底色块就滑到哪行——替代逐行淡入淡出
            _hoverSlider = HoverSlider.Attach(PART_List, HoverBlock);
        }

        private readonly HoverSlider _hoverSlider;
        private readonly ImeGuard _ime;
        private bool _imePending;   // 组字期间文本变过 → 结束后补一次刷新（只补一次）

        /// <summary>索引（App 注入）。null 时搜索无结果。</summary>
        public AppIndex Index { get; set; }

        /// <summary>Ctrl+N/P 步进条数（v2.pageStep）。</summary>
        public int PageStep { get; set; }

        /// <summary>配置（网页搜索开关与引擎表；App 注入，切实时读，设置改动即时生效）。</summary>
        public AppConfig Config { get; set; }

        /// <summary>工作流清单提供者（App 注入，返回缓存清单；工作流功能 2026-11-25）。</summary>
        public Func<List<WorkflowDef>> WorkflowProvider { get; set; }

        /// <summary>收藏数据（App 注入；保存后由 App 调 OnFavoritesChanged 刷新）。</summary>
        public Favorites Favs { get; set; }

        public event Action<AppEntry> LaunchRequested;

        /// <summary>操作菜单动作请求（App 层执行，成败后回调 view）。</summary>
        public event Action<AppEntry, string> ActionRequested;

        public TextBox SearchBox { get { return PART_SearchBox; } }

        public void FocusSearch()
        {
            RequestSearchFocus(6);
        }

        /// <summary>
        /// 抢键盘焦点到搜索框；失败 50ms 一拍重试（最多 attempts 次），成功即注入缓冲字符。
        /// 呼出瞬间窗口要跨进程完成前台转移，此前到达的字符会被发到呼出前的窗口（Win32 层路由，
        /// 视图内拦不住）或落在窗口根（2026-11-27 用户反馈「呼出后连续输入吃掉第一个字符」）——
        /// 能进视图的字符由 OnViewPreviewTextInput 缓冲，这里负责尽快把焦点钉住并回放缓冲。
        /// </summary>
        private void RequestSearchFocus(int attempts)
        {
            _focusRetry.Stop();
            SearchBox.Focus();
            SearchBox.SelectAll();
            if (SearchBox.IsKeyboardFocused) { FlushPendingKeys(); return; }
            _focusRetryAttempts = attempts;
            _focusRetry.Start();
        }

        private int _focusRetryAttempts;

        private void FocusSearchTick()
        {
            _focusRetry.Stop();
            if (!IsVisible) return; // 视图已切走：放弃（缓冲留给下次 ResetForSummon 清）
            SearchBox.Focus();
            if (SearchBox.IsKeyboardFocused) { FlushPendingKeys(); return; }
            if (--_focusRetryAttempts > 0) _focusRetry.Start();
        }

        /// <summary>焦点就绪后按序注入缓冲字符（呼出间隙到达的键入不再丢失）。</summary>
        private void FlushPendingKeys()
        {
            if (_pendingKeys.Count == 0) return;
            var text = new string(_pendingKeys.ToArray());
            _pendingKeys.Clear();
            SearchBox.AppendText(text);
            SearchBox.CaretIndex = SearchBox.Text.Length;
        }

        /// <summary>视图根 TextInput 预览：搜索框尚未持有键盘焦点时，字符先缓冲不进框（防半截插入），
        /// 焦点就绪后由 FlushPendingKeys 按序回放。动作面板有自己的输入框，不在此列。</summary>
        private void OnViewPreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            if (_actionMode || SearchBox.IsKeyboardFocusWithin) return;
            e.Handled = true;
            _pendingKeys.AddRange(e.Text);
            RequestSearchFocus(6);
        }

        /// <summary>呼出时重置：清空查询、收起列表、隐藏 toast（呼出即只有输入框，v1 同款）。</summary>
        public void ResetForSummon()
        {
            // 🔴 整个重置期间置 _resetting（2026-12-07 第十三轮）：早先它只包住最后那句
            // SetListVisible(false)，而前面的 SearchBox.Text="" / ExitToolListMode 等都会同步
            // 触发「列表变空」。那时 _resetting 还是 false，于是走了**正常收起路径**——
            // 延迟清列表（DeferCollapse）+ 钉列表高 + 朝「收起态」请求一次高度补间。
            // 表现：从剪贴板/工具按 Esc 回来时，上一轮的搜索结果会在搜索框下面被看到一边缩一边消失
            // （量出来的 collapsed 目标还是错的 313，窗口缩到一半又跳到 121，看着就是闪）。
            // 换视图的几何由 App 统一接管，视图这边一律「立刻清、不请求高度」。
            _resetting = true;
            try
            {
                _toastTimer.Stop();
                _toastSeq++; // 作废在途的淡出收尾
                Toast.BeginAnimation(UIElement.OpacityProperty, null);
                Toast.Opacity = 1;
                MotionFx.SlideY(Toast, 6, 6, 0);
                Toast.Visibility = Visibility.Collapsed;
                MotionFx.SlideXY(ListContent, 0, 0, 0, 0, 0); // 上次呼出被打断的横移残留归零（2026-12-03）
                _wrapTimer.Stop();
                WrapHint.Visibility = Visibility.Collapsed;
                ExitActionModeInternal();
                ExitToolListModeInternal();
                ExitSearchModeInternal(false);
                if (_listMode != SummonListMode.None) ExitModeListInternal();
                if (_favGroup != null) ExitFavoriteGroupInternal();
                _pendingKeys.Clear(); // 呼出重置：丢弃未注入的缓冲字符（视图切换期间可能残留）
                _imePending = false;  // 输入法组字中途被打断（热键再按一次）时别把挂起的刷新带进新一轮
                if (_ime != null) _ime.Reset();
                SearchBox.Text = "";
                SetListVisible(false);
            }
            finally { _resetting = false; }
            _listContext = CurrentListContext(); // 呼出后首屏由窗口高度过渡接管，容器不再单独淡入
        }

        /// <summary>
        /// 壳已真正隐藏（Opacity 已到 0、Hide 已调）后由 App 调用：停掉所有延迟计时器并清空列表。
        /// 必须在**隐藏之后**做——提前清会让窗口在淡出途中突然缩高、跳一下；留到隐藏后则完全不落帧。
        /// 不清就会带进下一次呼出（「呼出先闪一眼上次的列表」，2026-12-03 反馈 6）。
        /// </summary>
        public void PrepareForHide()
        {
            CancelDeferredCollapse();
            if (_pinTimer != null) _pinTimer.Stop();
            _imePending = false; // 切走时挂起的组字刷新作废（否则回到搜索会莫名刷一次）
            if (_ime != null) _ime.Reset();
            CollapseListNow();
            UpdateHintBar();
        }

        /// <summary>Esc / Tab 由 App 转问：操作模式先退回结果列表而非藏窗（Tab 为过渡期兼容）。返回是否已消费。</summary>
        public bool TryExitActionMode()
        {
            if (!_actionMode) return false;
            ExitActionModeInternal();
            RefreshResults();
            return true;
        }

        public void ExitActionMode()
        {
            if (!_actionMode) return;
            ExitActionModeInternal();
            RefreshResults();
        }

        // ---- 工具列表模式（2026-11-06，v1 tools 命令同款：tools 条目回车进入，Esc 分层退出）----

        /// <summary>进入工具列表模式：清空查询、列表展示全部工具、placeholder 与提示条换口径。</summary>
        public void EnterToolListMode()
        {
            ExitSearchModeInternal(false); // 与引擎前缀态互斥
            _toolListMode = true;
            SearchBox.Text = "";
            PART_Placeholder.Text = "过滤工具…";
            RefreshToolList();
            SearchBox.Focus();
        }

        /// <summary>Esc 由 App 转问：工具列表模式先退回普通搜索态。返回是否已消费。</summary>
        public bool TryExitToolListMode()
        {
            if (!_toolListMode) return false;
            ExitToolListModeInternal();
            return true;
        }

        private void ExitToolListModeInternal()
        {
            if (!_toolListMode) return;
            _toolListMode = false;
            PART_Placeholder.Text = "搜索应用…";
            // 回普通搜索态（v1 exitToolListMode 口径）：清空查询并收起列表；
            // 退模式只恢复空态，不保留过滤结果（避免残留半截列表）
            SearchBox.Text = "";
            SetListVisible(false);
        }

        /// <summary>工具列表数据源：BuiltinCommands.FilterToolList（空查询列全部，声明序）。无应用条目，图标全为同步矢量/首字。</summary>
        private void RefreshToolList()
        {
            _generation++;
            _items.Clear();
            foreach (var entry in BuiltinCommands.FilterToolList(SearchBox.Text))
                _items.Add(new ItemVM { Entry = entry });

            PART_List.ItemsSource = null;
            PART_List.ItemsSource = _items;
            SetSelected(_items.Count > 0 ? 0 : -1, scrollIntoView: false);
            UpdateBadges(FirstVisibleIndex());

            EmptyHint.Text = "无匹配工具";
            EmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SetListVisible(true);
        }

        // ---- 收藏夹组视图（2026-12-01，2.4.0 P0）----
        //
        // 进入方式：主搜索出现「打开收藏夹「素材」」行 → ↵（组名已在前面输入过，等于二段式确认）。
        // 组内：单击或 ↵ 打开（目录→资源管理器 / 文件→默认程序），Ctrl+↵ 出动作面板；
        // 列表末尾恒有「修改收藏夹…」行（打开配置窗），有死链时多一条「清理 N 项失效路径」。
        // 显示形式按组的 view 字段切换 list / grid，两套模板都在 XAML 资源里。

        // ---- 专属列表态（2026-12-01，2.4.0 P0.3）：收藏与工作流退场主搜索 ----
        //
        // 主搜索只留应用 / 路径 / 命令 / URL；收藏与工作流的每一行不再混进结果（会串味、也压排名）。
        // 进入：输入「别名 + 空格」（fav␣ / 收藏␣ / wf␣ / 工作流␣）——与引擎别名同款语义，
        // 或回车主搜索里的入口行（浏览收藏夹 / 浏览工作流 / 工作流管理）。
        // 层级：主搜索 → 清单（组列表 / 流程列表）→ 收藏夹条目列表；Esc 逐层退回。

        private SummonListMode _listMode;

        private enum SummonListMode { None, Favorites, Workflows, Windows }

        /// <summary>当前是否处在收藏 / 工作流 / 窗口排布的清单态（不等于组视图：组视图另由 _favGroup 标记）。</summary>
        public bool InModeList { get { return _listMode != SummonListMode.None; } }

        public void EnterFavoritesMode(string filter) { EnterModeList(SummonListMode.Favorites, filter); }

        public void EnterWorkflowsMode(string filter) { EnterModeList(SummonListMode.Workflows, filter); }

        /// <summary>排布目标窗口（呼出前焦点窗口）：App 在 ShowShell 抓前台时推入，EnterWindowsMode 消费。</summary>
        public IntPtr WindowsTarget { get; set; }

        public void EnterWindowsMode(string filter) { EnterModeList(SummonListMode.Windows, filter); }

        private void EnterModeList(SummonListMode mode, string filter)
        {
            ExitToolListModeInternal();
            ExitSearchModeInternal(false);
            _listMode = SummonListMode.None; // 先复位：ExitFavoriteGroupInternal 会按当前模式决定退到哪一层
            if (_favGroup != null) ExitFavoriteGroupInternal();
            _listMode = mode;
            ApplyModeChrome();
            _suppressAliasTrigger = true;
            try
            {
                SearchBox.Text = filter ?? "";
                SearchBox.CaretIndex = SearchBox.Text.Length;
            }
            finally { _suppressAliasTrigger = false; }
            RefreshModeList();
            RequestSearchFocus(6);
        }

        /// <summary>Esc 由 App 转问：清单态退回普通搜索。返回是否已消费。</summary>
        public bool TryExitModeList()
        {
            if (_listMode == SummonListMode.None) return false;
            ExitModeListInternal();
            return true;
        }

        private void ExitModeListInternal()
        {
            if (_listMode == SummonListMode.None) return;
            _listMode = SummonListMode.None;
            PART_Placeholder.Text = "搜索应用…";
            _suppressAliasTrigger = true;
            try { SearchBox.Text = ""; } finally { _suppressAliasTrigger = false; }
            SetListVisible(false);
        }

        private void ApplyModeChrome()
        {
            if (_listMode == SummonListMode.Favorites)
            {
                PART_Placeholder.Text = "过滤收藏夹…";
            }
            else if (_listMode == SummonListMode.Workflows)
            {
                PART_Placeholder.Text = "过滤工作流…";
            }
            else if (_listMode == SummonListMode.Windows)
            {
                // 信息行的去向（2026-12-01 验收反馈）：目标窗口说明进 placeholder，清单里全是实动作；
                // 空过滤时可见，打字即隐藏（覆盖式 placeholder 口径）
                PART_Placeholder.Text = WindowArrange.InfoLine(WindowsTarget);
            }
        }

        /// <summary>清单态行表：收藏 → 新建行 + 组（可过滤）；工作流 → 管理行 + 流程（可过滤）。</summary>
        private void RefreshModeList()
        {
            if (_listMode == SummonListMode.None) return;
            _generation++; // 作废在途的普通搜索结果
            var query = SearchBox.Text;
            _renderedQuery = query;

            List<AppEntry> rows;
            if (_listMode == SummonListMode.Favorites)
            {
                rows = Favorites.BuildGroupRows(Favs, query);
            }
            else if (_listMode == SummonListMode.Windows)
            {
                rows = WindowArrange.BuildRows(WindowsTarget, query);
            }
            else
            {
                List<WorkflowDef> workflows;
                List<WebSearchEngine> engines;
                string defaultEngine;
                bool pinyinEnabled;
                CaptureFilterInputs(out workflows, out engines, out defaultEngine, out pinyinEnabled);
                rows = WorkflowCatalog.BuildModeRows(workflows, query, pinyinEnabled);
            }

            _items.Clear();
            foreach (var entry in rows) _items.Add(new ItemVM { Entry = entry });
            PART_List.ItemsSource = null;
            PART_List.ItemsSource = _items;
            SetSelected(_items.Count > 0 ? 0 : -1, scrollIntoView: false);
            UpdateBadges(FirstVisibleIndex());

            var emptyFavorites = Favs == null || Favs.Groups.Count == 0;
            EmptyHint.Text = _listMode == SummonListMode.Favorites
                ? (emptyFavorites ? "还没有收藏夹 — 用「新建收藏夹」建一个，再把文件拖进去" : "无匹配收藏夹")
                : _listMode == SummonListMode.Windows ? "无匹配动作"
                : "无匹配工作流";
            EmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SetListVisible(true);

            foreach (var vm in _items) if (vm.Icon == null) vm.Icon = FavoriteIcon(vm.Entry);
        }

        private FavoriteGroup _favGroup;

        /// <summary>当前所在的收藏夹（null = 普通搜索态）。</summary>
        public FavoriteGroup CurrentFavoriteGroup { get { return _favGroup; } }

        /// <summary>进入收藏夹组视图（filter 可带入，实现「素材 图标」一步到位）。</summary>
        public void EnterFavoriteGroup(FavoriteGroup group, string filter)
        {
            if (group == null) return;
            Logger.Info("fav enter begin " + group.Name);
            ExitToolListModeInternal();
            ExitSearchModeInternal(false);
            _favGroup = group;
            PART_Placeholder.Text = "过滤「" + group.Name + "」…";
            _suppressAliasTrigger = true;
            try { SearchBox.Text = filter ?? ""; } finally { _suppressAliasTrigger = false; }
            RefreshFavoriteGroup();
            RequestSearchFocus(6);
            Logger.Info("fav enter done " + group.Name + " rows=" + _items.Count);
        }

        /// <summary>Esc 由 App 转问：组视图先退回普通搜索态。返回是否已消费。</summary>
        public bool TryExitFavoriteGroup()
        {
            if (_favGroup == null) return false;
            ExitFavoriteGroupInternal();
            return true;
        }

        public void ExitFavoriteGroup()
        {
            if (_favGroup != null) ExitFavoriteGroupInternal();
        }

        private void ExitFavoriteGroupInternal()
        {
            _favGroup = null;
            if (_listMode == SummonListMode.Favorites)
            {
                // 从组列表进来的：Esc 退回组列表（不是退回空搜索框）
                ApplyModeChrome();
                _suppressAliasTrigger = true;
                try { SearchBox.Text = ""; } finally { _suppressAliasTrigger = false; }
                RefreshModeList();
                return;
            }
            PART_Placeholder.Text = "搜索应用…";
            _suppressAliasTrigger = true;
            try { SearchBox.Text = ""; } finally { _suppressAliasTrigger = false; }
            SetListVisible(false);
        }

        /// <summary>收藏数据变更（配置窗保存 / 清理死链）后由 App 通知刷新。</summary>
        public void OnFavoritesChanged()
        {
            if (_favGroup != null)
            {
                var again = Favs != null ? Favs.Find(_favGroup.Name) : null;
                if (again == null) { ExitFavoriteGroupInternal(); return; }
                _favGroup = again;
                SetModeBadge("收藏夹 · " + again.Name);
                RefreshFavoriteGroup();
                return;
            }
            if (_listMode == SummonListMode.Favorites) { RefreshModeList(); return; } // 清单态：组的增删要立刻反映
            if (IsVisible) RefreshResults();
        }

        private void RefreshFavoriteGroup()
        {
            if (_favGroup == null) return;
            _generation++; // 作废在途的普通搜索结果
            var query = SearchBox.Text;
            _renderedQuery = query;
            var rows = Favorites.BuildItemRows(_favGroup, query);
            _items.Clear();
            foreach (var entry in rows) _items.Add(new ItemVM { Entry = entry, HideGroupTag = true });
            PART_List.ItemsSource = null;
            PART_List.ItemsSource = _items;
            SetSelected(_items.Count > 0 ? 0 : -1, scrollIntoView: false);
            UpdateBadges(FirstVisibleIndex());

            EmptyHint.Text = _favGroup.Items.Count == 0 ? "收藏夹是空的 — 选「修改收藏夹」把文件拖进来" : "无匹配条目";
            EmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SetListVisible(true);

            // 图标：收藏条目一律同步取（同路径行——IconCache 的 in-flight 竞争会让首屏图标空着）
            foreach (var vm in _items)
            {
                if (vm.Icon != null) continue;
                vm.Icon = FavoriteIcon(vm.Entry);
            }
        }

        /// <summary>收藏条目图标：目录取文件夹图标，存在的文件按真实路径取 32×32；失效条目返回 null（走首字头像）。</summary>
        private static ImageSource FavoriteIcon(AppEntry entry)
        {
            if (!Favorites.IsKind(entry, Favorites.KindItem)) return null;
            var path = entry.Path;
            try
            {
                if (Directory.Exists(path)) return FileIcons.Folder();
                if (File.Exists(path)) return FileIcons.ForFileLarge(path);
            }
            catch { }
            return null;
        }

        // ---- 引擎别名前缀态（2026-11-19）：输入「别名 + 空格」进入，回车直接开浏览器 ----

        /// <summary>输入变化统一入口：先试别名前缀，再走普通搜索/工具列表。</summary>
        private void OnSearchTextChanged()
        {
            // 输入法预输入（组字）期间不响应（2026-12-07 用户反馈）：组字时 TextBox 的 Text 会被
            // 逐键换成拼音字母，照常过滤就会拿拼音去匹配、列表一路乱跳；v1（Electron）侧是
            // composition 期间忽略 input 的同款适配。结束后由 OnImeCompositionEnded 补一次刷新。
            // 只判真正的合成状态：不建 composition 的输入法（亨利五笔）识别不了，那属于输入法侧
            // 问题（2026-12-07 用户决定自行修输入法），这里不做「按停手时间猜编码」的兜底——
            // 试过 320ms 静默窗，代价是所有输入都延迟、列表停手后还在弹跳，体验不可接受。
            if (_ime != null && _ime.IsComposing)
            {
                _imePending = true;
                return;
            }
            Bench.KeyInputStart();
            try { OnSearchTextChangedCore(); }
            finally { Bench.KeyInputEnd(SearchBox.Text); }
        }

        /// <summary>组字结束：按最终文本补一次正常刷新（中途可能逐键触发了多次 TextChanged，只算一次）。</summary>
        private void OnImeCompositionEnded()
        {
            if (!_imePending) return;
            _imePending = false;
            // 键处理路径（EnsureResultsFresh）可能已经同步补算过当前文本，别再重复刷一次。
            if (_renderedQuery == SearchBox.Text) return;
            OnSearchTextChanged();
        }

        private void OnSearchTextChangedCore()
        {
            if (_favGroup != null) { RefreshResults(); return; } // 组视图：组内过滤量小，同步刷新
            if (_listMode != SummonListMode.None) { RefreshModeList(); return; } // 清单态：过滤量同样小
            if (!_suppressAliasTrigger && !_searchMode && !_toolListMode && !_actionMode)
            {
                // 收藏 / 工作流专属状态（2026-12-01）：与引擎别名同款——「别名 + 空格」即进入。
                // 先于引擎判定：两边别名不相交，但先判能少走一次引擎表遍历。
                string modeRest;
                if (Favorites.TryMatchModeAlias(SearchBox.Text, out modeRest)) { EnterFavoritesMode(modeRest); return; }
                if (WorkflowCatalog.TryMatchModeAlias(SearchBox.Text, out modeRest)) { EnterWorkflowsMode(modeRest); return; }
                if (WindowArrange.TryMatchModeAlias(SearchBox.Text, out modeRest)) { EnterWindowsMode(modeRest); return; }
            }
            if (!_suppressAliasTrigger && !_searchMode && !_toolListMode && !_actionMode
                && Config != null && Config.WebSearchEnabled)
            {
                WebSearchEngine engine;
                string rest;
                if (WebSearch.TryMatchAlias(SearchBox.Text, Config.WebSearchEngines, out engine, out rest))
                {
                    EnterSearchMode(engine, rest);
                    return;
                }
            }
            // 键入路径：每键直接投后台计算（代号取消兜底过期结果），列表即时跟手——
            // 曾用 50ms 防抖合并连打中间帧，但 2.1.1 是每键即时刷新，防抖把列表响应系统性
            // 推迟反而被感知为「卡」（2026-11-27 用户对比 2.1.1 反馈），异步化后防抖已无必要。
            if (_searchMode || _toolListMode || SearchBox.Text.Length == 0)
            {
                RefreshResults(); // 模式切换/清空立即走同步（收列表不能等，计算量也小）
                return;
            }
            RefreshResultsAsync();
        }

        // ---- 键处理前置刷新（2026-11-27）：替代防抖冲刷 ----

        /// <summary>
        /// 键处理（Enter/方向键/Ctrl+数字）前调用：后台结果尚未回贴到当前输入时同步补算，
        /// 保证这些基于 _items 的操作永远面向最新列表。已回贴则零开销直接过。
        /// </summary>
        private void EnsureResultsFresh()
        {
            if (_actionMode || _toolListMode || _searchMode) return;
            if (_favGroup != null || _listMode != SummonListMode.None || _renderedQuery == SearchBox.Text) return;
            RefreshResults(); // 同步补算；代号 ++ 会作废在途的后台结果
        }

        /// <summary>进入引擎前缀态：搜索框只留查询词、徽章显示引擎名、不出结果列表。</summary>
        private void EnterSearchMode(WebSearchEngine engine, string query)
        {
            if (engine == null) return;
            ExitToolListModeInternal();
            _searchMode = true;
            _searchEngine = engine;
            PART_Placeholder.Text = engine.Name + " 搜索…";
            _suppressAliasTrigger = true;
            try
            {
                SearchBox.Text = query ?? "";
                SearchBox.CaretIndex = SearchBox.Text.Length;
            }
            finally { _suppressAliasTrigger = false; }
            SetListVisible(false);
            UpdateHintBar();
            // 模式切换会重排内容（列表收起/重建 ItemsSource），焦点可能丢给窗口本身 → 显式收回输入框。
            // 启动路径下窗口可能尚未完成激活，Focus() 拿不到键盘焦点 → 用短定时器补几拍。
            RequestSearchFocus(6);
        }

        /// <summary>Esc 由 App 转问：前缀态退回普通搜索态（查询词留在框里，按普通搜索重刷）。返回是否已消费。</summary>
        public bool TryExitSearchMode()
        {
            if (!_searchMode) return false;
            ExitSearchModeInternal(true);
            return true;
        }

        private void ExitSearchModeInternal(bool keepQuery)
        {
            if (!_searchMode) return;
            _searchMode = false;
            _searchEngine = null;
            PART_Placeholder.Text = "搜索应用…";
            HintOpenText.Text = "打开";
            _suppressAliasTrigger = true;
            try { if (!keepQuery) SearchBox.Text = ""; }
            finally { _suppressAliasTrigger = false; }
            if (keepQuery) RefreshResults();
            else SetListVisible(false);
        }

        /// <summary>前缀态回车：拼 URL 交给 App 打开（web-open）；模板非法/查询为空只 toast 不收窗。</summary>
        private void ExecuteSearchFromTag()
        {
            if (_searchEngine == null) return;
            var query = SearchBox.Text.Trim();
            var template = _searchEngine.Url ?? "";
            if (query.Length == 0 && template.IndexOf(WebSearch.Placeholder, StringComparison.Ordinal) >= 0)
            {
                ShowToast("请输入搜索内容");
                return;
            }
            string url, error;
            if (!WebSearch.TryBuildUrl(_searchEngine, query, out url, out error))
            {
                ShowToast(error);
                return;
            }
            var handler = LaunchRequested;
            if (handler == null) return;
            handler(new AppEntry
            {
                Name = _searchEngine.Name + " 搜索",
                IsCommand = true,
                CommandId = "web-open",
                CommandArg = url
            });
        }

        private void ExitActionModeInternal()
        {
            if (!_actionMode) return;
            _actionMode = false;
            _actionTarget = null;
            Actions.Hide();
            SearchBox.Focus(); // 焦点回主搜索框（面板有自己的输入框，主框全程未被复用）
            UpdateHintBar(); // 恢复提示条（公开退出路径随后还会 RefreshResults 再联动一次）
        }

        public void ShowToast(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            ToastText.Text = message;
            PlayToastIn();
            _toastTimer.Stop();
            _toastTimer.Start();
        }

        private int _toastSeq; // 淡出期间又来了新 toast：旧动画的收尾不能把新 toast 藏掉

        /// <summary>Toast 淡入：自下 6px 上浮 + 淡入（令牌 Motion.FadeMs / Motion.MoveMs）。
        /// 已经显示在屏上时只换文案，不重播——连续提示不该闪。</summary>
        private void PlayToastIn()
        {
            _toastSeq++;
            if (Toast.Visibility == Visibility.Visible && Toast.Opacity > 0.99) return;
            Toast.Visibility = Visibility.Visible;
            Toast.BeginAnimation(UIElement.OpacityProperty, null);
            Toast.Opacity = 0;
            MotionFx.SlideY(Toast, 6, 0, MotionFx.MoveMs("Motion.MoveMs"));
            MotionFx.Fade(Toast, 1, MotionFx.Ms("Motion.FadeMs"));
        }

        /// <summary>Toast 淡出后收起（定时到期 / 呼出重置）。</summary>
        private void HideToast()
        {
            if (Toast.Visibility != Visibility.Visible) return;
            var seq = _toastSeq;
            MotionFx.FadeThen(Toast, 0, MotionFx.Ms("Motion.FadeMs"), delegate
            {
                if (seq != _toastSeq) return; // 期间来了新 toast：保持显示
                Toast.BeginAnimation(UIElement.OpacityProperty, null);
                Toast.Opacity = 1;
                MotionFx.SlideY(Toast, 6, 6, 0);
                Toast.Visibility = Visibility.Collapsed;
            });
        }

        private readonly DispatcherTimer _wrapTimer;   // 循环提示的自愈收起（1.6 秒）

        /// <summary>
        /// 上下键循环到列表另一端时的提示（2026-12-01 用户口径：循环要有反馈）。
        /// 用提示条上的临时文字而不是 toast——toast 浮在列表下缘，正好盖住刚跳到的首/末行。
        /// </summary>
        private void ShowWrapNotice(bool atTop)
        {
            WrapHint.Text = atTop ? "已循环到开头" : "已循环到末尾";
            WrapHint.Visibility = Visibility.Visible;
            _wrapTimer.Stop();
            _wrapTimer.Start();
        }

        /// <summary>索引整体替换（重扫完成）时刷新当前结果。</summary>
        public void OnAppsReplaced()
        {
            if (!IsVisible) return;
            if (_actionMode) ExitActionModeInternal(); // 索引整体替换：动作目标可能已失效，先退出动作态
            RefreshResults();
        }

        // ---- 结果渲染 ----

        /// <summary>
        /// 同步刷新（低频路径：Esc 退模式/动作面板收起/索引替换）。键入路径走 RefreshResultsAsync，
        /// 过滤与列表重建不占 UI 线程（2026-11-27 用户反馈输入卡顿的机制性修复）。
        /// </summary>
        private void RefreshResults()
        {
            if (_actionMode) return; // 动作面板开启期间不重刷结果列表（面板内有独立过滤）
            if (_toolListMode) { RefreshToolList(); return; } // 工具列表模式：独立数据源与空态文案
            if (_searchMode) { SetListVisible(false); return; } // 引擎前缀态：不出列表，提示条由 UpdateHintBar 接管
            if (_favGroup != null) { RefreshFavoriteGroup(); return; } // 收藏夹组视图：独立数据源
            if (_listMode != SummonListMode.None) { RefreshModeList(); return; } // 收藏 / 工作流清单态
            var query = SearchBox.Text;
            if (string.IsNullOrWhiteSpace(query))
            {
                _renderedQuery = SearchBox.Text; // 空态已收列表：标记「已回贴到当前输入」
                SetListVisible(false);
                return;
            }
            _generation++;
            List<WorkflowDef> workflows;
            List<WebSearchEngine> engines;
            string defaultEngine;
            bool pinyinEnabled;
            CaptureFilterInputs(out workflows, out engines, out defaultEngine, out pinyinEnabled);
            ApplyResults(_generation, query, ComputeResults(query, Index, workflows, engines, defaultEngine, pinyinEnabled, Favs));
        }

        /// <summary>
        /// 键入路径（每键触发）：投后台线程计算，完成后回 UI 线程贴列表。
        /// 代号取消：计算期间的新键入会递增 _generation，过期结果在 ApplyResults 门口直接丢弃——
        /// 新输入自动作废旧搜索，无需真杀线程。UI 线程每键只剩投递开销，输入不再被搜索阻塞。
        /// </summary>
        private void RefreshResultsAsync()
        {
            var query = SearchBox.Text;
            var index = Index;
            List<WorkflowDef> workflows;
            List<WebSearchEngine> engines;
            string defaultEngine;
            bool pinyinEnabled;
            CaptureFilterInputs(out workflows, out engines, out defaultEngine, out pinyinEnabled);
            _generation++;
            var generation = _generation;
            Task.Run(delegate
            {
                List<AppEntry> computed = null;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try { computed = ComputeResults(query, index, workflows, engines, defaultEngine, pinyinEnabled, Favs); }
                catch (Exception ex) { Logger.Error("async filter failed: " + ex.Message); }
                sw.Stop();
                Logger.Debug("filter '" + query + "' gen=" + generation + " computed=" + sw.ElapsedMilliseconds + "ms");
                // 回贴挂 Background 优先级（低于 Render）：必须让字符+光标先把键入帧画完再重建列表——
                // 曾用 _ui.Post（Normal，高于 Render）插队，把光标更新挤到下一帧，用户看到
                // 「字母已上屏、光标慢半拍」的拆帧（2026-11-27 用户反馈）
                Dispatcher.BeginInvoke(new Action(delegate { ApplyResults(generation, query, computed); }),
                    System.Windows.Threading.DispatcherPriority.Background);
            });
        }

        /// <summary>UI 线程内捕获过滤输入快照（配置集合引用 + 工作流清单缓存），后台线程只读快照。</summary>
        private void CaptureFilterInputs(out List<WorkflowDef> workflows, out List<WebSearchEngine> engines,
            out string defaultEngine, out bool pinyinEnabled)
        {
            workflows = (Config != null && Config.WorkflowEnabled && WorkflowProvider != null) ? WorkflowProvider() : null;
            engines = (Config != null && Config.WebSearchEnabled) ? Config.WebSearchEngines : null;
            defaultEngine = Config != null ? Config.WebSearchDefault : null;
            // 拼音开关与 AppIndex.Filter 同语义（PinyinSearch && 表就绪）：关闭时工作流匹配
            // 也不触碰拼音表——2.2.0 曾绕过开关，首次在 UI 线程同步加载全字表（比 2.1.1 卡的主因之一）
            pinyinEnabled = Index != null ? Index.PinyinEnabled : (Config != null && Config.PinyinSearch);
        }

        /// <summary>
        /// 纯计算（后台线程安全）：钉死行（路径 / 收藏入口 / URL / 命令 / 工作流入口）+ 应用打分 + 引擎兜底。
        /// 2026-12-01（2.4.0-dev4）：收藏与工作流退场主搜索，只留一行入口；应用按匹配度排名（见 <see cref="MatchScore"/>）。
        /// </summary>
        private static List<AppEntry> ComputeResults(string query, AppIndex index, List<WorkflowDef> workflows,
            List<WebSearchEngine> engines, string defaultEngine, bool pinyinEnabled, Favorites favorites)
        {
            var list = new List<AppEntry>(64);
            // 绝对路径（2026-11-30，第二版「列表即动作」）：输入磁盘路径时把每个动作摊成一行排在最前——
            // 这是「我要去这个位置」的明确意图，不该被同名应用的模糊命中挤下去
            var pathRows = PathQuery.BuildRows(query);
            list.AddRange(pathRows);
            // 钉死的收藏行（2026-12-01）：建库查询（收藏 / favorites）、组名 + 空格（明确要进这个组）
            if (favorites != null) list.AddRange(Favorites.BuildPinnedRows(query, favorites));
            if (WebSearch.IsUrl(query)) list.Add(WebSearch.BuildUrlEntry(query)); // 不受网页搜索开关控制（2026-11-19 定稿）
            // 工作流（2.4.0 P0.3）：退场主搜索，只在整串就是别名（wf / workflow / 工作流）时出
            // 「浏览工作流」入口行；「工作流管理」与内置命令同名，故跳过内置那条，避免出现两行一样的。
            var workflowEntry = workflows != null && WorkflowCatalog.IsEntryQuery(query);
            foreach (var command in BuiltinCommands.MatchAll(query))
                if (!(workflowEntry && string.Equals(command.CommandId, WorkflowCatalog.ManageId, StringComparison.OrdinalIgnoreCase)))
                    list.Add(command);
            if (workflowEntry)
            {
                list.Add(WorkflowCatalog.BuildBrowseRow(workflows));
                list.Add(WorkflowCatalog.BuildManageRow());
            }
            // 窗口排布（2026-12-01 P0）：同样只在整串就是别名（win / 窗口）时出一行入口
            if (WindowArrange.IsEntryQuery(query)) list.Add(WindowArrange.BuildEntryRow());

            // 打分池：只剩应用（收藏与工作流都已退场主搜索）
            if (index != null)
                foreach (var hit in MatchScore.Sort(index.Filter(query))) list.Add(hit.Entry);

            // 网页搜索引擎兜底：路径输入下整段不出（2026-11-30 用户反馈「输绝对路径不该冒谷歌搜索之类的选项」）；
            // 入口查询（fav / wf / win …）同理——那时用户要的是进专属状态。
            if (engines != null && pathRows.Count == 0
                && !Favorites.IsEntryQuery(query) && !WorkflowCatalog.IsEntryQuery(query)
                && !WindowArrange.IsEntryQuery(query))
                foreach (var entry in WebSearch.BuildFallbackEntries(engines, defaultEngine, query)) list.Add(entry);
            return list;
        }

        /// <summary>回贴前比较：条目序列与现有列表完全一致时跳过重建（输到第 N 个字母结果已收敛的场景收益最大）。</summary>
        private bool SameEntries(List<AppEntry> computed)
        {
            if (_items.Count != computed.Count) return false;
            for (var i = 0; i < computed.Count; i++)
            {
                var old = _items[i].Entry;
                var cur = computed[i];
                if (!string.Equals(old.Name, cur.Name, StringComparison.Ordinal)) return false;
                if (!string.Equals(old.Path, cur.Path, StringComparison.Ordinal)) return false;
                if (!string.Equals(old.TargetPath, cur.TargetPath, StringComparison.Ordinal)) return false;
                if (!string.Equals(old.CommandArg, cur.CommandArg, StringComparison.Ordinal)) return false;
            }
            return true;
        }

        /// <summary>回贴结果（UI 线程）：代号不匹配（期间有新键入/操作）直接丢弃；模式已切也不覆盖。</summary>
        private void ApplyResults(int generation, string query, List<AppEntry> computed)
        {
            if (generation != _generation) return; // 已被更新的输入作废（异步取消的核心闸口）
            if (_actionMode || _toolListMode || _searchMode || _listMode != SummonListMode.None) return;
            if (computed == null) return; // 后台计算异常：保持现有列表
            _renderedQuery = query; // 已回贴到该查询（EnsureResultsFresh 的比对基准）
            var benchSw = Bench.Enabled ? Stopwatch.StartNew() : null;
            if (SameEntries(computed)) { BenchKeyApply(benchSw, query); return; } // 结果集没变：不重建（重建全列表容器会挤压渲染帧，光标拆帧的帮凶）
            _items.Clear();
            foreach (var entry in computed) _items.Add(new ItemVM { Entry = entry });
            PART_List.ItemsSource = null;
            PART_List.ItemsSource = _items;
            SetSelected(_items.Count > 0 ? 0 : -1, scrollIntoView: false);
            UpdateBadges(FirstVisibleIndex());

            EmptyHint.Text = Index != null && Index.Scanning && Index.Apps.Count == 0
                ? "正在扫描应用…"
                : "无匹配应用";
            EmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SetListVisible(true);

            // 图标：内存命中即用，未命中后台加载（换代校验防止旧结果回调污染新列表）
            var iconGeneration = _generation;
            foreach (var vm in _items)
            {
                if (vm.Icon != null) continue;
                // 路径条目：图标一律同步取（目录 = 文件夹图标，「打开文件」= 按真实文件读 32×32 大图标）。
                // 不走 IconCache 异步链：那条链有「同路径已在加载时新条目等不到回调」的竞争，
                // 调用链（呼出 → 预填 → 重贴结果）恰好会把首次请求挂在旧条目上，图标就永远空着。
                if (PathQuery.IsPathEntry(vm.Entry))
                {
                    vm.Icon = PathQuery.IsFolderRow(vm.Entry)
                        ? FileIcons.Folder()
                        : FileIcons.ForFileLarge(vm.Entry.IconPath);
                    continue;
                }
                // 收藏条目同口径同步取（目录 = 文件夹图标，文件 = 真实路径 32×32）
                if (Favorites.IsFavEntry(vm.Entry))
                {
                    vm.Icon = FavoriteIcon(vm.Entry);
                    continue;
                }
                var cached = Index != null ? Index.Icons.GetCached(vm.Entry.IconPath) : null;
                if (cached != null) { vm.Icon = cached; continue; }
                if (Index == null || vm.Entry.IconPath.Length == 0) continue;
                var captured = vm;
                Index.Icons.LoadAsync(vm.Entry.IconPath, delegate(string path, BitmapImage image)
                {
                    // 同样挂 Background：图标回调不该插队渲染帧（与列表回贴同一理由）
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (iconGeneration == _generation && image != null) captured.Icon = image;
                    }), System.Windows.Threading.DispatcherPriority.Background);
                });
            }
            BenchKeyApply(benchSw, query);
        }

        /// <summary>bench 回贴段打点（含端到端墙钟）。</summary>
        private void BenchKeyApply(Stopwatch sw, string query)
        {
            if (sw == null) return;
            sw.Stop();
            Bench.KeyApply(sw.Elapsed.TotalMilliseconds, query,
                (Stopwatch.GetTimestamp() - Bench.DispatchTicks) * 1000.0 / Stopwatch.Frequency);
        }

        private bool _listVisible;

        /// <summary>ResetForSummon 期间为 true：列表立即清、不发窗口高度补间（换视图的几何由 App 统一接管）。</summary>
        private bool _resetting;

        /// <summary>
        /// 列表显隐 + 清单上下文切换的统一入口。
        /// 显隐变化后请求一次窗口高度补间：窗口高度由 App 动（顶边锚定），
        /// 提示条底对齐锚在窗口底边，所以补间全程可见——「先隐藏再显示」是旧版把提示条
        /// 排进内容流、被窗口下缘裁掉的假象（2026-12-02 第三轮验收反馈）。
        /// 收起方向延迟清内容（DeferCollapse）：内容跟着窗口一起缩，而不是先空掉再缩。
        /// </summary>
        private void SetListVisible(bool visible)
        {
            var wasVisible = _listVisible;
            _listVisible = visible;

            // 整体重置（呼出 / 切视图）时必须立刻清：之前这里也走「延迟收起」，结果窗口已经
            // 重新显示、旧列表还挂着两百多毫秒才消失——用户看到的就是「呼出时先带出上次的结果
            // 再消失」「剪贴板退出时列表退回上一个结果再消失」（2026-12-03 反馈 3 / 6）。
            // 延迟收起只对「窗口不动、列表在页面内收缩」有意义（ESC 从清单退回搜索）。
            if (_resetting)
            {
                CancelDeferredCollapse();
                if (visible) { ListArea.Visibility = Visibility.Visible; _lastItemCount = _items.Count; }
                else CollapseListNow();
                UpdateHintBar();
                _tweenTargetCollapsed = !visible;
                return;
            }

            // 改内容之前先让 App 把窗口高度冻在「旧值」：窗口平时是 SizeToContent=Height，
            // 列表一出现/一换层，WPF 就会在下一个布局里把窗口直接撑到目标高——补间根本拿不到起点
            // （实测 from==to，看起来就是直切/闪一下）。冻结必须是同步的，否则已来不及。
            //
            // 两种形态：
            //  · structural = 显隐变化，或换了一层清单（搜索 ↔ 收藏/工作流/窗口清单 ↔ 组）——
            //    大动效（Motion.ListMs），列表整体展开/收缩；
            //  · filter = 同一层内条目数变了（打字过滤）——短动效（Motion.FilterMs）。
            var structural = visible != wasVisible || (visible && CurrentListContext() != _listContext);
            var ms = structural ? MotionFx.MoveMs("Motion.ListMs") : MotionFx.MoveMs("Motion.FilterMs");

            if (!visible)
            {
                if (wasVisible)
                {
                    DeferCollapse();
                    // 收缩期间**提示条必须保持原样**：内容还挂在窗口里，若此刻就把提示条按新上下文
                    // （普通搜索 = 无徽章）改掉，看到的就是「列表项滞留、可背景/徽章已经走了」
                    // —— 2026-12-03 反馈 1 的「ESC 退出时列表项滞留一闪」。
                    // 统一由 DeferCollapse 的收尾（CollapseListNow 之后）换口径。
                    _tweenTargetCollapsed = true;
                    if (ms > 0)
                    {
                        var will0 = ListHeightWillChange;
                        if (will0 != null) will0();
                        PinListAreaHeight();
                    }
                    RequestHeightTween(ms, true);
                    return;
                }
                UpdateHintBar();
                return;
            }

            CancelDeferredCollapse();
            ListArea.Visibility = Visibility.Visible;
            PlayListContextTransition(); // 清单上下文变化才播（模式内过滤直切）
            UpdateHintBar();             // 提示条显隐 + 给列表留出底部空间
            _tweenTargetCollapsed = false;

            // 同一层内条目变少：**直切**，不做高度补间。
            // 补间期间列表已按新内容排好、窗口还停在旧高，中间那段大片空白就是
            // 「项目已经变少了、下面空一块，过一会儿才缩」（2026-12-03 反馈 3）。
            ApplyListGeometry(structural, ms);
        }

        /// <summary>落地一次列表区/窗口几何变化。</summary>
        private void ApplyListGeometry(bool structural, double ms)
        {
            // 上一轮补间可能还钉着列表高，先解除：钉着旧自然高去交回 SizeToContent，窗口会按
            // 那个旧高重排，表现就是「结果已经变少、列表却不变短」（2026-12-04 第八轮实测）。
            if (_pinTimer != null) _pinTimer.Stop();
            UnpinListAreaHeight();

            if (!structural && ms > 0)
            {
                // 方向直接用条目数判断，不去量高度：数据刚换时 ListContent 的测量链还没失效完，
                // Measure 会原样返回旧的自然高（实测 items=0 仍量回 480）。
                var shrinking = _lastItemCount > 0 && _items.Count < _lastItemCount;
                _lastItemCount = _items.Count;
                if (shrinking)
                {
                    var direct = ListHeightChanged;
                    if (direct != null) direct(0, 0); // 0 = 交回自动尺寸（立即贴合新内容）
                    return;
                }
            }

            // 展开方向（列表出现 / 变多）：冻结旧高再补到自然高，列表被窗口下缘逐帧裁出。
            _lastItemCount = _items.Count;
            if (ms > 0)
            {
                var will = ListHeightWillChange;
                if (will != null) will();
                PinListAreaHeight();
            }
            RequestHeightTween(ms, false);
        }

        /// <summary>
        /// 补间期间把列表区钉在自然高。窗口比内容矮时，星号行会把 ListBox 压扁 → 内部滚动条
        /// 闪一下就消失（逐帧截图能看到右侧竖条）。钉高后超出部分由 ListArea 的 ClipToBounds 裁掉，
        /// 与内层滚动条无关；补间结束后解除钉高，交回自然排布。
        /// </summary>
        private DispatcherTimer _pinTimer;

        private void PinListAreaHeight()
        {
            if (MotionFx.MoveMs("Motion.ListMs") <= 0) return; // 无补间（简洁模式）：不需要钉
            UnpinListAreaHeight(); // 上一轮可能还钉着旧高，先解除再量（显式 Height 会压过 Measure）
            var h = MeasureListAreaHeight();
            _lastListHeight = h;
            if (h > 0) ListArea.Height = h;
            if (_pinTimer == null)
            {
                _pinTimer = new DispatcherTimer(DispatcherPriority.Background);
                _pinTimer.Tick += delegate { _pinTimer.Stop(); UnpinListAreaHeight(); };
            }
            _pinTimer.Stop();
            _pinTimer.Interval = TimeSpan.FromMilliseconds(MotionFx.MoveMs("Motion.ListMs") + 60);
            _pinTimer.Start();
        }

        /// <summary>列表区自然高（扣掉 Margin：Height 不含外边距，DesiredSize 含）。</summary>
        /// <summary>列表区自然高（扣掉 Margin：Height 不含外边距，DesiredSize 含）。
        /// 必须连子链一起失效：只 InvalidateMeasure(ListArea) 时，内层 ListContent 的测量仍有效、
        /// 可用尺寸也没变 → WPF 直接复用上一次的 DesiredSize（实测数据已清空仍量回 480）。</summary>
        private double MeasureListAreaHeight()
        {
            var w = ListArea.ActualWidth > 0 ? ListArea.ActualWidth : 600;
            PART_List.InvalidateMeasure();
            ListContent.InvalidateMeasure();
            ListArea.InvalidateMeasure();
            ListArea.Measure(new Size(w, double.PositiveInfinity));
            var h = ListArea.DesiredSize.Height - ListArea.Margin.Bottom;
            return h > 0 ? h : 0;
        }

        private void UnpinListAreaHeight()
        {
            ListArea.ClearValue(FrameworkElement.HeightProperty);
        }

        /// <summary>窗口高度补间请求：显隐变化前冻结旧高（App 订阅），变化后量自然高再补（App 订阅）。</summary>
        public event Action ListHeightWillChange;

        /// <summary>窗口高度补间请求（App 订阅）：参数 = 内容自然高（已含阴影呼吸区边距）+ 补间时长。
        /// 时长由视图给：换层 200ms、同层过滤 110ms（Motion.FilterMs），App 不再猜。</summary>
        public event Action<double, double> ListHeightChanged;

        private int _heightReqSeq;

        /// <summary>本次高度请求的方向：true = 列表正在收（终点按「列表已收」量）。</summary>
        private bool _tweenTargetCollapsed;

        /// <summary>延后一拍请求高度补间：此刻列表数据刚换、布局还没跑，立刻量会拿到半截高度。</summary>
        private void RequestHeightTween(double ms, bool collapsed)
        {
            _tweenTargetCollapsed = collapsed;
            var seq = ++_heightReqSeq;
            if (ms <= 0)
            {
                // 简洁模式 / 系统关闭动画：不冻结也不补，直接交回自动尺寸
                var direct = ListHeightChanged;
                if (direct != null) direct(0, 0);
                return;
            }
            // 同步测量再交给 App：数据此刻已经填好，Measure 是同步的（实测 0.1~0.2ms）。
            // 早先用 BeginInvoke(Loaded) 延后一拍，200% DPI 下渲染帧排队会把补间起点推后 ~60ms。
            var handler = ListHeightChanged;
            if (handler == null) return;
            var h = collapsed ? MeasureCollapsedHeight() : MeasureNaturalHeight();
            Logger.Debug("height req fire seq=" + seq + " natural=" + h.ToString("F1")
                + " ms=" + ms + (collapsed ? " (collapsed)" : ""));
            handler(h, ms);
        }

        /// <summary>列表区上一次的目标自然高（判断同层过滤是变多还是变少）。</summary>
        private double _lastListHeight;

        /// <summary>上一次渲染出来的条目数（同层过滤的方向判断：变少就直切）。</summary>
        private int _lastItemCount;

        /// <summary>
        /// 内容自然高，即窗口高度补间的终点。
        /// 不能读 ActualHeight——它此刻被旧窗口高钳着；用无限高重新 Measure 一次：
        /// 星号行在无限约束下按内容自然排布，列表与提示条让位留白都会算进去。
        /// 注意：FrameworkElement.DesiredSize 本身已含 Margin（阴影呼吸区 36+40），不能再加一次。
        /// 量完立刻作废这次测量，让下一次布局回到窗口真实约束。
        /// </summary>
        private double MeasureNaturalHeight()
        {
            var w = ActualWidth > 0 ? ActualWidth : 600;
            InvalidateSizeChain();
            // 直接量 ContentGrid：UserControl 的模板层（ContentPresenter）会把同一 tick 内的
            // 第二次无限高测量整个吞掉——量完还是上一次的 DesiredSize（2026-12-07 实测：
            // 收起方向 629.2 不变、Grid 自己的 DesiredSize 却已经是 43）。
            var inner = Math.Max(0, w - Margin.Left - Margin.Right
                                    - RootBorder.BorderThickness.Left - RootBorder.BorderThickness.Right);
            ContentGrid.Measure(new Size(inner, double.PositiveInfinity));
            var total = ContentGrid.DesiredSize.Height
                        + RootBorder.BorderThickness.Top + RootBorder.BorderThickness.Bottom
                        + Margin.Top + Margin.Bottom;
            Logger.Debug("measure natural: total=" + total.ToString("F1")
                + " grid=" + ContentGrid.DesiredSize.Height.ToString("F1")
                + " list=" + ListArea.DesiredSize.Height.ToString("F1") + "/" + ListArea.ActualHeight.ToString("F1")
                + "/" + ListArea.Visibility
                + " content=" + ListContent.DesiredSize.Height.ToString("F1")
                + " box=" + PART_List.DesiredSize.Height.ToString("F1")
                + " bar=" + HintBar.DesiredSize.Height.ToString("F1") + "/" + HintBar.Visibility
                + " reserve=" + ListArea.Margin.Bottom.ToString("F1")
                + " items=" + (PART_List.Items.Count)
                + " pin=" + ListArea.Height.ToString("F1"));
            InvalidateSizeChain(); // 量完整条链作废：下一次窗口布局回到真实约束，别拿无限高那次的缓存去排
            return total;
        }

        /// <summary>
        /// 把「测量缓存」整条链作废，再交回去量。
        ///
        /// 🔴 只 `InvalidateMeasure()` 自己是不够的（2026-12-07 实测）：它只把自己标脏，子链里
        /// 那些「约束没变」的元素会把上一次的 DesiredSize 原样交回。日志实证——收起方向
        /// （ListArea/HintBar 都已 Collapsed、子元素 DesiredSize 已经是 0）量回来仍是展开时的
        /// 629.2，`ContentGrid.DesiredSize` 停在 551.2 不动。窗口随后按这个缓存值重排，
        /// 高度就永久偏短/偏长，表现是「列表最后一项被提示条压住 / 露一截空白」。
        /// 口径与 `MeasureListAreaHeight` 一致：那条链早就因为同样的坑连子链一起失效了。
        /// </summary>
        private void InvalidateSizeChain()
        {
            RootBorder.InvalidateMeasure();
            ContentGrid.InvalidateMeasure();
            ListContent.InvalidateMeasure();
            ListArea.InvalidateMeasure();
            PART_List.InvalidateMeasure();
            HintBar.InvalidateMeasure();
            InvalidateMeasure();
        }

        /// <summary>给 App 的空闲复核算一次内容自然高（含阴影呼吸区）。量完缓存已作废，不影响后续布局。</summary>
        public double ProbeNaturalHeight()
        {
            return MeasureNaturalHeight();
        }

        /// <summary>
        /// 收起方向的终点高：必须按「列表已收、提示条已隐」的形态量，
        /// 否则此刻内容还挂着（延迟收就是为了让它跟着窗口一起缩），量到的是高个子自身。
        /// 三行 Visibility 的来回切换都在同一个同步块里，不会落帧。
        /// </summary>
        private double MeasureCollapsedHeight()
        {
            var listVis = ListArea.Visibility;
            var barVis = HintBar.Visibility;
            ListArea.Visibility = Visibility.Collapsed;
            HintBar.Visibility = Visibility.Collapsed;
            try { return MeasureNaturalHeight(); }
            finally
            {
                ListArea.Visibility = listVis;
                HintBar.Visibility = barVis;
                // 还原之后缓存里存的还是「收起态」的 DesiredSize：不作废的话，窗口交回
                // SizeToContent 时会拿它重排，窗口就停在收起高度（2026-12-07 同上一条）。
                InvalidateSizeChain();
            }
        }

        private DispatcherTimer _collapseTimer;

        /// <summary>有一笔「收缩完成后要清列表」的待办（见 CommitPendingCollapse）。</summary>
        private bool _pendingCollapse;

        /// <summary>
        /// 收起时延后清内容：让列表跟着窗口一起缩，缩完再收。立刻清会露出
        /// 「空列表 + 还很高的窗口」的一帧（逐帧截图实测），看着就是内容先消失、窗口再缩。
        /// <para>
        /// 真正落地由 App 的高度补间结束回调触发 `CommitPendingCollapse()`——时序精确，
        /// 而且**必须早于**交回 SizeToContent：交回那一刻窗口按内容自然高重排，
        /// 列表还没清就会把窗口又撑回去（实测一帧 313 DIP 的回弹，正是「退出时列表滞留一闪」）。
        /// </para>
        /// </summary>
        private void DeferCollapse()
        {
            if (MotionFx.MoveMs("Motion.ListMs") <= 0) { CollapseListNow(); return; }
            _pendingCollapse = true;
            if (_collapseTimer == null)
            {
                _collapseTimer = new DispatcherTimer(DispatcherPriority.Background);
                _collapseTimer.Tick += delegate { _collapseTimer.Stop(); CommitPendingCollapse(); };
            }
            _collapseTimer.Stop();
            // 兜底：补间没跑起来（窗口不可见 / 被打断）时不能让内容永久挂着
            _collapseTimer.Interval = TimeSpan.FromMilliseconds(MotionFx.MoveMs("Motion.ListMs") + 80);
            _collapseTimer.Start();
        }

        /// <summary>App 的高度补间落定（或即将交回自动尺寸）时调用：把待清列表真正清掉。</summary>
        public void CommitPendingCollapse()
        {
            if (!_pendingCollapse) return;
            CancelDeferredCollapse();
            CollapseListNow();
            UpdateHintBar(); // 列表真收了：提示条随之隐藏 / 换回普通搜索口径
        }

        private void CancelDeferredCollapse()
        {
            _pendingCollapse = false;
            if (_collapseTimer != null) _collapseTimer.Stop();
        }

        /// <summary>立刻收起列表（清空数据，提示条随之隐藏）。</summary>
        private void CollapseListNow()
        {
            ListArea.Visibility = Visibility.Collapsed;
            ListArea.BeginAnimation(FrameworkElement.HeightProperty, null);
            UnpinListAreaHeight();
            _lastListHeight = 0;
            _lastItemCount = 0;
            if (_hoverSlider != null) _hoverSlider.Reset();
            if (PART_List.ItemsSource == null && _items.Count == 0) return;
            PART_List.ItemsSource = null;
            _items.Clear();
            _generation++;
            EmptyHint.Visibility = Visibility.Collapsed;
        }

        // ---- 清单上下文转场（2026-12-02 动效条目 4 / 7）----
        //
        // 只在「换了一层清单」时播：主搜索 ↔ 收藏/工作流/窗口清单 ↔ 工具列表 ↔ 收藏夹组。
        // 同一层内的打字过滤一律直切——每键都淡一次会变成闪烁。

        private string _listContext = "search";

        private string CurrentListContext()
        {
            if (_favGroup != null) return "group";
            if (_toolListMode) return "tools";
            if (_listMode != SummonListMode.None) return "mode:" + _listMode;
            return "search";
        }

        /// <summary>换了一层清单就播一次滑移（只动位置，不改透明度）。返回本次是否真的换了上下文。</summary>
        private bool PlayListContextTransition()
        {
            var ctx = CurrentListContext();
            if (ctx == _listContext) return false;
            var prev = _listContext;
            _listContext = ctx;
            if (_hoverSlider != null) _hoverSlider.Reset(); // 换层后旧位置的悬停块不能留着
            var ms = MotionFx.MoveMs("Motion.ListMs");
            if (ms <= 0) return true; // 简洁模式 / 系统关闭动画：直切（但仍算一次上下文切换）

            // **只有「进组 / 退组」是空间上的层级变化**，才做横向推进。
            // 其余清单切换（搜索 ↔ 收藏/工作流/窗口清单 ↔ 工具列表）只靠窗口高度展开，
            // 内容不再上下窜——早先这里统一 dy=10，与高度补间叠加，用户看到的就是
            // 「进入清单时列表项向下弹一下」（2026-12-03 反馈 1）。
            if (ctx != "group" && prev != "group") return true;

            var dx = ctx == "group" ? 48 : -48; // 24 在 200% DPI 下几乎看不出方向（连续两轮反馈）
            // 只动位置，不叠透明度：淡入会把整块内容冲淡，反而把「推动」的方向感吃掉了
            MotionFx.SlideXY(ListContent, dx, 0, 0, 0, ms);
            return true;
        }

        /// <summary>底部提示条联动：列表可见时显示；「操作」段仅当前选中条目有可用动作时显示
        /// （M4 工具可声明零动作 → 只显示「打开 ↵」）。
        /// 动作面板打开期间**不再整条隐藏**（2026-12-02 第三轮验收反馈：提示条没有消失的必要）——
        /// 面板贴到提示条上缘，自己盖住右侧「操作」那一段。</summary>
        private void UpdateHintBar()
        {
            // 引擎前缀态：列表不可见但提示条要常显（徽章 = 引擎名，左侧动作文案 = 搜索）
            if (_searchMode)
            {
                SetHintBarShown(true);
                SetModeBadge(_searchEngine != null ? _searchEngine.Name + " 搜索" : "搜索");
                HintOpenText.Text = "搜索";
                ActionsHint.Visibility = Visibility.Collapsed;
                return;
            }
            var listVisible = ListArea.Visibility == Visibility.Visible;
            SetHintBarShown(listVisible);
            if (!listVisible) return;
            if (_toolListMode)
            {
                SetModeBadge("工具列表");
            }
            else if (_favGroup != null)
            {
                SetModeBadge("收藏夹 · " + _favGroup.Name);
            }
            else if (_listMode == SummonListMode.Favorites)
            {
                SetModeBadge("收藏夹");
            }
            else if (_listMode == SummonListMode.Workflows)
            {
                SetModeBadge("工作流");
            }
            else if (_listMode == SummonListMode.Windows)
            {
                SetModeBadge("窗口");
            }
            else SetModeBadge(null);
            HintOpenText.Text = "打开";
            var hasActions = false;
            var sel = SelectedIndex();
            if (sel >= 0 && sel < _items.Count) hasActions = AvailableActionCount(_items[sel].Entry) > 0;
            ActionsHint.Visibility = hasActions ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---- 清单徽章（2026-12-02 第三轮验收反馈）----
        //
        // 徽章出现 / 换文案时按宽度展开（文字被逐字「擦」出来），右边的「打开 ↵」跟着平滑右移——
        // 此前是瞬间改 Visibility + Text，宽度一跳，观感就是提示条在闪。

        private string _badgeText;

        private void SetModeBadge(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                _badgeText = null;
                ModeBadge.BeginAnimation(FrameworkElement.WidthProperty, null);
                ModeBadge.Width = double.NaN;
                ModeBadge.Visibility = Visibility.Collapsed;
                return;
            }
            var shown = ModeBadge.Visibility == Visibility.Visible;
            if (shown && text == _badgeText) return;

            var from = shown ? Math.Max(0, ModeBadge.ActualWidth) : 0;
            ModeBadgeText.Text = text;
            _badgeText = text;
            ModeBadge.Visibility = Visibility.Visible;
            ModeBadge.BeginAnimation(FrameworkElement.WidthProperty, null);

            var ms = MotionFx.MoveMs("Motion.MoveMs");
            var to = BadgeNaturalWidth();
            if (ms <= 0 || to <= 0) { ModeBadge.Width = double.NaN; return; }
            ModeBadge.Width = to;
            var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = MotionFx.Ease };
            anim.Completed += delegate
            {
                if (_badgeText != text) return; // 期间又换了文案：交给下一次补间收尾
                ModeBadge.BeginAnimation(FrameworkElement.WidthProperty, null);
                ModeBadge.Width = double.NaN;   // 交回自然宽，字体/缩放变化不残留
            };
            ModeBadge.BeginAnimation(FrameworkElement.WidthProperty, anim);
            MotionFx.Fade(ModeBadge, 1, MotionFx.Ms("Motion.FadeMs"));
        }

        /// <summary>徽章自然宽 = 文字实测宽 + 左右 Padding（6,1）。</summary>
        private double BadgeNaturalWidth()
        {
            ModeBadgeText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var pad = ModeBadge.Padding;
            return Math.Ceiling(ModeBadgeText.DesiredSize.Width + pad.Left + pad.Right + ModeBadge.BorderThickness.Left);
        }

        /// <summary>提示条显隐（2026-12-02 动效条目 9）：从隐到显淡入，收起直切。
        /// 只做整条——内部的「操作」段随选中行有无动作频繁切换，加动效会每次都闪。</summary>
        private bool _hintBarShown;

        private void SetHintBarShown(bool shown)
        {
            if (shown == _hintBarShown) return;
            _hintBarShown = shown;
            if (!shown)
            {
                HintBar.BeginAnimation(UIElement.OpacityProperty, null);
                HintBar.Opacity = 1;
                HintBar.Visibility = Visibility.Collapsed;
                UpdateBarReserve();
                return;
            }
            HintBar.Visibility = Visibility.Visible;
            HintBar.Opacity = 0;
            MotionFx.Fade(HintBar, 1, MotionFx.Ms("Motion.FadeMs"));
            UpdateBarReserve();
        }

        /// <summary>给列表留出提示条的高度：提示条是底对齐浮层，不占内容流，列表得自己让位，
        /// 否则最后一行会压在提示条下面（2026-12-02 第三轮改版）。</summary>
        private void UpdateBarReserve()
        {
            var reserve = 0.0;
            if (_hintBarShown)
            {
                // 🔴 只能用「无限高实测」的 DesiredSize，不能优先取 ActualHeight（2026-12-07 实测）。
                // ActualHeight 是上一次 Arrange 的结果：提示条刚从 Collapsed 变可见、或内容刚换时，
                // 它可能还停在「只有 Padding 5+5 + 上边框 1」的 11 DIP 空壳值，而真实高是 28.2。
                // 列表于是只让出 11 → 最后一行被提示条压住 17 DIP，窗口也跟着矮 17 DIP，
                // 而且这个错误留白会一直留着（只在提示条显隐时重算），表现就是用户截图里的
                // 「列表最后一项显示不全」。
                HintBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                reserve = HintBar.DesiredSize.Height;
            }
            if (Math.Abs(ListArea.Margin.Bottom - reserve) < 0.5) return;
            ListArea.Margin = new Thickness(0, 0, 0, reserve);
        }

        /// <summary>目标条目可用的动作数（无过滤查询）。动作面板与底部提示条共用同一张动作表，
        /// M4 工具接入时按条目类型裁剪即可，两处自动一致。</summary>
        private int AvailableActionCount(AppEntry target)
        {
            return BuildAppActions(target).Count;
        }

        /// <summary>应用条目的动作表（v1 createAppActions 七项 + 移除登记，2026-10-30 用户确认）。</summary>
        private List<ActionItem> BuildAppActions(AppEntry target)
        {
            // 内置命令条目没有应用动作（工具自带动作面板，M4）；提示条据此自动不显示「操作」段。
            // 绝对路径条目也一样：动作已经摊进列表行（2026-11-30 第二版），不再进动作面板。
            // 收藏条目例外：给「在资源管理器中显示 / 复制路径 / 从收藏移除」，且不提供任何「新窗口打开」。
            // 收藏组行（2026-12-01，清单态）：改配置窗 + 死链清理（死链数由组现算）。
            if (target != null && Favorites.IsFavEntry(target))
            {
                var group = Favs != null ? Favs.Find(target.GroupName) : null;
                return Favorites.BuildActions(target, group != null ? Favorites.CountDead(group) : 0);
            }
            if (target == null || target.IsCommand) return new List<ActionItem>();

            var items = new List<ActionItem>
            {
                new ActionItem("open",           "打开应用",               "O"),
                new ActionItem("show-folder",    "打开所在目录",           "F"),
                new ActionItem("copy-name",      "复制应用名",             "N"),
                new ActionItem("copy-path",      "复制应用路径",           "P"),
                new ActionItem("copy-dir",       "复制应用目录路径",       "D"),
                new ActionItem("cmd",            "在 CMD 打开目录",        "T"),
                new ActionItem("powershell",     "在 PowerShell 打开目录", "S")
            };
            // 管理员运行（2026-11-30）：仅 cmd.exe / powershell.exe 两个应用条目提供——
            // 这两个是系统自带的常用提权终端，普通应用提权需求可后续按需扩展。
            // 按解析后的真实 exe 名判定（lnk 展开 → TargetPath），避免快捷方式漏判。
            // 位置紧跟「打开应用」：两个启动动作相邻，便于对比选择。
            if (AppLauncher.IsElevatableTerminal(target))
                items.Insert(1, new ActionItem("run-admin", "以管理员身份运行", "A"));
            // 第 8 项仅登记条目显示（v1 无手动移除出口，本项补体验缺口）
            if (target != null && target.IsCustom) items.Add(new ActionItem("remove-custom", "移除登记", "R"));
            return items;
        }

        /// <summary>鼠标点底部「操作 Ctrl+Enter」键帽 = 键盘 Ctrl+Enter，呼出动作面板。
        /// 统一在根级隧道事件里做 hit test：直连子元素事件在焦点/捕获场景可能收不到 MouseUp。</summary>
        private void OnViewPreviewMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!ActionsHint.IsVisible) return;
            var src = e.OriginalSource as DependencyObject;
            while (src != null && !ReferenceEquals(src, ActionsHint)) src = VisualTreeHelper.GetParent(src);
            if (ReferenceEquals(src, ActionsHint)) OnActionsHintClick(sender, e);
        }

        private void OnActionsHintClick(object sender, MouseButtonEventArgs e)
        {
            if (_actionMode || _items.Count == 0) return;
            EnterActionMode(_items[SelectedIndex()].Entry);
        }

        // ---- 动作模式（Ctrl+Enter 动作面板：独立浮层组件 Views/ActionPanel）----

        private void EnterActionMode(AppEntry target)
        {
            var items = BuildAppActions(target);
            if (items.Count == 0) return; // 无可用动作（如内置命令条目）不弹面板
            _actionMode = true;
            _actionTarget = target;
            UpdateHintBar(); // 提示条不隐藏（第三轮验收反馈），面板改贴它的上缘
            Actions.PageStep = PageStep;
            // 面板右下角对齐提示条本身：底边只留 6px 缝，刚好把右侧「操作 Ctrl+Enter」盖住，
            // 左侧「打开 / 选择」与清单徽章仍露出来（2026-12-02 第三轮验收反馈）。
            Actions.BottomReserve = HintBar.Visibility == Visibility.Visible ? 6 : 0;
            Actions.Show(RootBorder, items); // 定位/过滤/键位由组件内部负责
        }

        /// <summary>探针（--action-panel）：直接呼出动作面板供截图自验（跳过无动作的内置命令行）；
        /// 结果未就绪时短暂重试。</summary>
        public void ShowActionPanelForProbe()
        {
            TryShowActionPanelForProbe(0);
        }

        private void TryShowActionPanelForProbe(int tries)
        {
            for (var i = 0; i < _items.Count; i++)
            {
                var entry = _items[i].Entry;
                if (entry == null || entry.IsCommand) continue;
                if (BuildAppActions(entry).Count == 0) continue;
                SetSelected(i);
                EnterActionMode(entry);
                return;
            }
            if (tries >= 15) return;
            var retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            retry.Tick += delegate { retry.Stop(); TryShowActionPanelForProbe(tries + 1); };
            retry.Start();
        }

        /// <summary>动作面板选中执行：交给 App 层（执行、toast、收起统一在那里处理）。</summary>
        private void OnActionInvoked(string actionId)
        {
            if (!_actionMode) return;
            var handler = ActionRequested;
            if (handler != null) handler(_actionTarget, actionId);
        }

        /// <summary>回车/数字/点击的统一执行入口：列表态一律启动条目（动作面板有独立入口）。</summary>
        private void ActivateAt(int index)
        {
            LaunchAt(index);
        }

        // ---- 选择与键位（L6 全量）----

        private void OnViewPreviewKeyDown(object sender, KeyEventArgs e)
        {
            // Enter/方向键都基于 _items 操作：后台结果未回贴到当前输入时先同步补算（2026-11-27 异步化配套）
            EnsureResultsFresh();

            // 引擎前缀态（2026-11-19）：回车 = 搜索；空输入按 Backspace = 退出（用户确认单次即退）。
            // 其余按键（含数字、方向键、Ctrl+Enter）一律交给输入框——该态没有列表可操作。
            if (_searchMode)
            {
                if (e.Key == Key.Back && SearchBox.Text.Length == 0)
                {
                    ExitSearchModeInternal(false);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Enter)
                {
                    ExecuteSearchFromTag();
                    e.Handled = true;
                    return;
                }
                return;
            }

            // 动作面板态：键位策略集中在面板组件（聚焦在 Popup 内时面板自己也会收到同一份 HandleKey）
            if (_actionMode)
            {
                if (Actions.HandleKey(e)) e.Handled = true;
                return;
            }

            var count = _items.Count;
            var listVisible = ListArea.Visibility == Visibility.Visible;
            var isCtrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

            if (e.Key == Key.Down || (isCtrl && e.Key == Key.J))
            {
                if (listVisible && count > 0)
                {
                    bool wrapped;
                    var next = ListNav.Next(SelectedIndex(), count, out wrapped);
                    SetSelected(next);
                    if (wrapped && count > 1) ShowWrapNotice(next == 0); // 单项列表「回环」等于原地，不必提示
                    e.Handled = true;
                }
                return;
            }
            if (e.Key == Key.Up || (isCtrl && e.Key == Key.K))
            {
                if (listVisible && count > 0)
                {
                    bool wrapped;
                    var next = ListNav.Prev(SelectedIndex(), count, out wrapped);
                    SetSelected(next);
                    if (wrapped && count > 1) ShowWrapNotice(next == 0);
                    e.Handled = true;
                }
                return;
            }
            if (isCtrl && e.Key == Key.N)
            {
                if (listVisible && count > 0) { SetSelected(Math.Min(SelectedIndex() + Math.Max(1, PageStep), count - 1)); e.Handled = true; }
                return;
            }
            if (isCtrl && e.Key == Key.P)
            {
                if (listVisible && count > 0) { SetSelected(Math.Max(SelectedIndex() - Math.Max(1, PageStep), 0)); e.Handled = true; }
                return;
            }
            if (isCtrl && e.Key == Key.Enter)
            {
                // Ctrl+Enter：动作面板开关（此处只负责「开」，关闭由面板的 HandleKey 处理）
                if (listVisible && count > 0) EnterActionMode(_items[SelectedIndex()].Entry);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Enter)
            {
                if (listVisible && SelectedIndex() >= 0) { ActivateAt(SelectedIndex()); e.Handled = true; }
                return;
            }
            if (isCtrl && (e.Key >= Key.D0 && e.Key <= Key.D9 || e.Key >= Key.NumPad0 && e.Key <= Key.NumPad9))
            {
                // Ctrl+数字 1-0 选中当前可视区第 1-10 条（0 = 第 10 个），滚到哪都对可见行生效；
                // 仅选中不启动（回车确认）——恢复 v1 语义，裸数字放行进输入框（2026-11-24，形态二）。
                // 无列表时不消费：Ctrl+数字落空，不干扰其它场景。
                if (listVisible && count > 0)
                {
                    var digit = (int)((e.Key >= Key.NumPad0 && e.Key <= Key.NumPad9)
                        ? e.Key - Key.NumPad0
                        : e.Key - Key.D0);
                    var position = digit == 0 ? 9 : digit - 1;
                    var index = FirstVisibleIndex() + position;
                    if (index < count) SetSelected(index);
                    e.Handled = true;
                }
            }
            // 裸数字不再拦截：一律进搜索框（数字查询 / 网页搜索兜底场景，v1 原语义）
        }

        private int SelectedIndex()
        {
            var index = PART_List.SelectedIndex;
            return index < 0 ? 0 : index;
        }

        private void SetSelected(int index, bool scrollIntoView = true)
        {
            PART_List.SelectedIndex = index;
            UpdateHintBar(); // 选中条目变了，可用动作可能不同 → 「操作」提示段联动
            if (scrollIntoView && index >= 0 && index < _items.Count)
            {
                PART_List.ScrollIntoView(_items[index]);
                // 兜底：ScrollIntoView 引发的滚动若错过 ScrollChanged 时机，
                // 排一次布局后优先级重算角标（键盘步进路径的正确性保证）
                Dispatcher.BeginInvoke(new Action(delegate { UpdateBadges(FirstVisibleIndex()); }),
                    DispatcherPriority.Loaded);
            }
        }

        private void LaunchAt(int index)
        {
            if (index < 0 || index >= _items.Count) return;
            var handler = LaunchRequested;
            if (handler != null) handler(_items[index].Entry);
        }

        private void OnListClick(object sender, MouseButtonEventArgs e)
        {
            var item = e.OriginalSource as DependencyObject;
            while (item != null && !(item is ListBoxItem)) item = VisualTreeHelper.GetParent(item);
            var container = item as ListBoxItem;
            if (container == null) return;
            var index = PART_List.ItemContainerGenerator.IndexFromContainer(container);
            if (index >= 0) { ActivateAt(index); e.Handled = true; }
        }

        // ---- 可视区角标（规则见 ListBadgeHelper，与剪贴板列表共用同一份实现）----

        /// <summary>第一个可见条目的索引（「露出 ≥60%」判定，不按行高估算）。</summary>
        private int FirstVisibleIndex()
        {
            return ListBadgeHelper.FirstVisibleIndex(PART_List, _scroll, _items.Count);
        }

        private void OnListScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_scroll == null) _scroll = ListBadgeHelper.FindScroll(PART_List);
            UpdateBadges(FirstVisibleIndex());
        }

        private void UpdateBadges(int firstVisible)
        {
            ListBadgeHelper.UpdateBadges(_items, firstVisible);
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            // Border.CornerRadius 只圆自身背景，不裁切子内容——搜索栏白底方角会伸出
            // 圆角之外并在窗外投出暗色伪影（实测踩过）。对内容网格施加同半径圆角裁切。
            var radius = 8.0;
            if (TryFindResource("Radius.Window") is CornerRadius corner)
                radius = corner.TopLeft;
            if (radius > 0 && ContentGrid.ActualWidth > 0)
            {
                ContentGrid.Clip = new RectangleGeometry(
                    new Rect(0, 0, ContentGrid.ActualWidth, ContentGrid.ActualHeight), radius, radius);
            }
        }

        /// <summary>bench 驱动轮询用：最近一次成功回贴的查询（同步模型版本直接返回当前输入）。</summary>
        public string BenchRenderedQuery { get { return _renderedQuery; } }
    }

    /// <summary>
    /// 主搜索键入基准（--debug --bench）：模拟逐键输入固定序列，量每键 UI 占用与渲染帧表现。
    /// 指标：inputMs = TextChanged 同步段（UI 线程被键入直接占用的时间）；applyMs = 回贴重建段；
    /// e2eMs = 投递到回贴完成的墙钟；帧统计 = CompositionTarget.Rendering 间隔（平均/最大/掉帧数）。
    /// 仅诊断用，正常启动路径零成本。
    /// </summary>
    public static class Bench
    {
        public static bool Enabled;
        private static readonly List<string> Rows = new List<string>();
        private static readonly List<double> FrameGaps = new List<double>();
        private static long _lastFrameTicks;
        private static int _frames;
        internal static Stopwatch InputSw;
        internal static long DispatchTicks;

        /// <summary>键入同步段打点：TextChanged 入口调用。</summary>
        public static void KeyInputStart()
        {
            if (!Enabled) return;
            InputSw = Stopwatch.StartNew();
        }

        /// <summary>键入同步段结束打点：测得 inputMs；applyMs/e2eMs 由异步回贴路径补记（同步模型不做）。</summary>
        public static void KeyInputEnd(string query)
        {
            if (!Enabled) return;
            var inputMs = InputSw != null ? InputSw.Elapsed.TotalMilliseconds : 0;
            InputSw = null;
            var e2eMs = DispatchTicks != 0 ? (Stopwatch.GetTimestamp() - DispatchTicks) * 1000.0 / Stopwatch.Frequency : inputMs;
            Rows.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "  {0,-12} input={1,8:F2}ms apply={2,8:F2}ms e2e={3,8:F2}ms", query, inputMs, -1d, e2eMs));
            _lastQuery = query;
        }

        private static string _lastQuery;

        /// <summary>异步回贴段打点：ApplyResults 主体耗时，回填到末行对应键。</summary>
        public static void KeyApply(double applyMs, string query, double e2eMs)
        {
            if (!Enabled) return;
            if (Rows.Count == 0 || _lastQuery != query) return;
            var idx = Rows.Count - 1;
            var inputMs = Extract(Rows[idx], "input");
            Rows[idx] = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "  {0,-12} input={1,8:F2}ms apply={2,8:F2}ms e2e={3,8:F2}ms", query, inputMs, applyMs, e2eMs);
        }

        private static double Extract(string row, string tag)
        {
            var i = row.IndexOf(tag + "=", StringComparison.Ordinal);
            if (i < 0) return -1;
            var start = i + tag.Length + 1;
            var end = row.IndexOf("ms", start);
            double v;
            return end > start && double.TryParse(row.Substring(start, end - start),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) ? v : -1;
        }

        public static void FrameWatchStart()
        {
            FrameGaps.Clear(); _frames = 0; _lastFrameTicks = 0;
            CompositionTarget.Rendering += OnFrame;
            _watchStart = Stopwatch.GetTimestamp();
        }

        private static long _watchStart;
        private static double _windowMs;

        public static void FrameWatchStop()
        {
            CompositionTarget.Rendering -= OnFrame;
            _windowMs = (Stopwatch.GetTimestamp() - _watchStart) * 1000.0 / Stopwatch.Frequency;
        }

        private static void OnFrame(object sender, EventArgs e)
        {
            var t = Stopwatch.GetTimestamp();
            if (_lastFrameTicks != 0) { FrameGaps.Add((t - _lastFrameTicks) * 1000.0 / Stopwatch.Frequency); _frames++; }
            _lastFrameTicks = t;
        }

        /// <summary>驱动：等首帧稳定 → 帧观测开 → 逐键输入序列（键间空拍）→ 帧观测停 → 报告 → done。</summary>
        public static void Run(SummonView view, string label, string reportPath, Action done)
        {
            Idle(view, 6, delegate
            {
                FrameWatchStart();
                var seq = new[] { "p", "py", "pyt", "w", "wo", "wor", "work", "workflow" };
                RunSeq(view, seq, 0, label, reportPath, done);
            });
        }

        private static void RunSeq(SummonView view, string[] seq, int i, string label, string reportPath, Action done)
        {
            if (i >= seq.Length)
            {
                FrameWatchStop();
                Idle(view, 3, delegate { WriteReport(label, reportPath); if (done != null) done(); });
                return;
            }
            var query = seq[i];
            DispatchTicks = Stopwatch.GetTimestamp();
            view.SearchBox.Text = query; // 触发 TextChanged 全链路
            WaitRendered(view, query, delegate { Idle(view, 3, delegate { RunSeq(view, seq, i + 1, label, reportPath, done); }); });
        }

        /// <summary>等回贴到 query（同步模型立即成立；异步模型最多等 1s）。</summary>
        private static void WaitRendered(SummonView view, string query, Action done)
        {
            if (view.BenchRenderedQuery == query) { done(); return; }
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
            var sw = Stopwatch.StartNew();
            timer.Tick += delegate
            {
                if (view.BenchRenderedQuery == query || sw.ElapsedMilliseconds > 1000)
                {
                    timer.Stop();
                    done();
                }
            };
            timer.Start();
        }

        private static void Idle(SummonView view, int shots, Action done)
        {
            if (shots <= 0) { done(); return; }
            view.Dispatcher.BeginInvoke(new Action(delegate { Idle(view, shots - 1, done); }),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        private static void WriteReport(string label, string reportPath)
        {
            double avg = 0, max = 0, over = 0;
            foreach (var g in FrameGaps) { avg += g; if (g > max) max = g; if (g > 16.7) over++; }
            if (FrameGaps.Count > 0) avg /= FrameGaps.Count;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            var lines = new List<string>
            {
                "bench: " + label,
                "frames: window=" + _windowMs.ToString("F0", ci) + "ms count=" + _frames
                    + " avg=" + avg.ToString("F2", ci) + "ms max=" + max.ToString("F2", ci) + "ms over16.7=" + over,
                "keys:",
            };
            lines.AddRange(Rows);
            try { File.WriteAllLines(reportPath, lines, System.Text.Encoding.UTF8); }
            catch { /* 尽力而为 */ }
        }
    }
}
