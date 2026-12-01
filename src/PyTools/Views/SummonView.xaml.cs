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

        /// <summary>副标题：路径条目走「目标路径（可能带路径不存在标注）」，其余仍为 TargetPath ?? Path。</summary>
        public string PathText
        {
            get
            {
                if (PathQuery.IsPathEntry(Entry)) return PathQuery.SubtitleOf(Entry);
                return string.IsNullOrEmpty(Entry.TargetPath) ? Entry.Path : Entry.TargetPath;
            }
        }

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
            _toastTimer.Tick += delegate { Toast.Visibility = Visibility.Collapsed; _toastTimer.Stop(); };
            _focusRetry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _focusRetry.Tick += delegate { FocusSearchTick(); };
            PreviewTextInput += OnViewPreviewTextInput; // 焦点未就绪期缓冲键入（2026-11-27 呼出吃字）
            PART_List.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnListScrollChanged));
            PART_List.PreviewMouseLeftButtonUp += OnListClick;
            SearchBox.TextChanged += delegate { OnSearchTextChanged(); };
            Actions.Invoked += OnActionInvoked;            // 面板选中执行 → 交给 App 层
            Actions.Dismissed += ExitActionModeInternal;    // Esc/Tab 收起 → 退出动作态
            PreviewKeyDown += OnViewPreviewKeyDown;
            PreviewMouseLeftButtonUp += OnViewPreviewMouseUp; // 底部「操作」键帽的鼠标呼出（根级 hit test）
            Loaded += delegate { _scroll = ListBadgeHelper.FindScroll(PART_List); };
        }

        /// <summary>索引（App 注入）。null 时搜索无结果。</summary>
        public AppIndex Index { get; set; }

        /// <summary>Ctrl+N/P 步进条数（v2.pageStep）。</summary>
        public int PageStep { get; set; }

        /// <summary>配置（网页搜索开关与引擎表；App 注入，切实时读，设置改动即时生效）。</summary>
        public AppConfig Config { get; set; }

        /// <summary>工作流清单提供者（App 注入，返回缓存清单；工作流功能 2026-11-25）。</summary>
        public Func<List<WorkflowDef>> WorkflowProvider { get; set; }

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
            _toastTimer.Stop();
            Toast.Visibility = Visibility.Collapsed;
            ExitActionModeInternal();
            ExitToolListModeInternal();
            ExitSearchModeInternal(false);
            _pendingKeys.Clear(); // 呼出重置：丢弃未注入的缓冲字符（视图切换期间可能残留）
            SearchBox.Text = "";
            SetListVisible(false);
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
            ModeBadge.Visibility = Visibility.Visible;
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
            ModeBadge.Visibility = Visibility.Collapsed;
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

        // ---- 引擎别名前缀态（2026-11-19）：输入「别名 + 空格」进入，回车直接开浏览器 ----

        /// <summary>输入变化统一入口：先试别名前缀，再走普通搜索/工具列表。</summary>
        private void OnSearchTextChanged()
        {
            Bench.KeyInputStart();
            try { OnSearchTextChangedCore(); }
            finally { Bench.KeyInputEnd(SearchBox.Text); }
        }

        private void OnSearchTextChangedCore()
        {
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
            if (_renderedQuery == SearchBox.Text) return;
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
            ModeBadge.Visibility = Visibility.Collapsed;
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
            Toast.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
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
            ApplyResults(_generation, query, ComputeResults(query, Index, workflows, engines, defaultEngine, pinyinEnabled));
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
                try { computed = ComputeResults(query, index, workflows, engines, defaultEngine, pinyinEnabled); }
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

        /// <summary>纯计算（后台线程安全）：绝对路径条目 + URL 直开 + 内置命令 + 工作流 + 应用 + 引擎兜底，顺序与 v1 一致。</summary>
        private static List<AppEntry> ComputeResults(string query, AppIndex index, List<WorkflowDef> workflows,
            List<WebSearchEngine> engines, string defaultEngine, bool pinyinEnabled)
        {
            var list = new List<AppEntry>(64);
            // 绝对路径（2026-11-30，第二版「列表即动作」）：输入磁盘路径时把每个动作摊成一行排在最前——
            // 这是「我要去这个位置」的明确意图，不该被同名应用的模糊命中挤下去
            var pathRows = PathQuery.BuildRows(query);
            list.AddRange(pathRows);
            if (WebSearch.IsUrl(query)) list.Add(WebSearch.BuildUrlEntry(query)); // 不受网页搜索开关控制（2026-11-19 定稿）
            foreach (var command in BuiltinCommands.MatchAll(query)) list.Add(command);
            if (workflows != null)
                foreach (var entry in WorkflowCatalog.BuildEntries(workflows, query, pinyinEnabled)) list.Add(entry);
            if (index != null)
                foreach (var entry in index.Filter(query)) list.Add(entry);
            // 网页搜索引擎兜底：路径输入下整段不出（2026-11-30 用户反馈「输绝对路径不该冒谷歌搜索之类的选项」）。
            // 应用/工作流/命令仍参与——它们按名称精确或包含匹配，路径串几乎不会命中，留着不碍事。
            if (engines != null && pathRows.Count == 0)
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
            if (_actionMode || _toolListMode || _searchMode) return;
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

        private void SetListVisible(bool visible)
        {
            ListArea.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            UpdateHintBar(); // 提示条随列表显隐联动（空态整条隐藏）
            if (!visible)
            {
                PART_List.ItemsSource = null;
                _items.Clear();
                _generation++;
                EmptyHint.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>底部提示条联动：列表可见时显示；「操作」段仅当前选中条目有可用动作时显示
        /// （M4 工具可声明零动作 → 只显示「打开 ↵」）；动作面板打开期间整条隐藏避免重叠。</summary>
        private void UpdateHintBar()
        {
            // 引擎前缀态：列表不可见但提示条要常显（徽章 = 引擎名，左侧动作文案 = 搜索）
            if (_searchMode)
            {
                HintBar.Visibility = Visibility.Visible;
                ModeBadge.Visibility = Visibility.Visible;
                ModeBadgeText.Text = _searchEngine != null ? _searchEngine.Name + " 搜索" : "搜索";
                HintOpenText.Text = "搜索";
                ActionsHint.Visibility = Visibility.Collapsed;
                return;
            }
            var listVisible = !_actionMode && ListArea.Visibility == Visibility.Visible;
            HintBar.Visibility = listVisible ? Visibility.Visible : Visibility.Collapsed;
            if (!listVisible) return;
            if (_toolListMode)
            {
                ModeBadge.Visibility = Visibility.Visible;
                ModeBadgeText.Text = "工具列表";
            }
            else ModeBadge.Visibility = Visibility.Collapsed;
            HintOpenText.Text = "打开";
            var hasActions = false;
            var sel = SelectedIndex();
            if (sel >= 0 && sel < _items.Count) hasActions = AvailableActionCount(_items[sel].Entry) > 0;
            ActionsHint.Visibility = hasActions ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>目标条目可用的动作数（无过滤查询）。动作面板与底部提示条共用同一张动作表，
        /// M4 工具接入时按条目类型裁剪即可，两处自动一致。</summary>
        private static int AvailableActionCount(AppEntry target)
        {
            return BuildAppActions(target).Count;
        }

        /// <summary>应用条目的动作表（v1 createAppActions 七项 + 移除登记，2026-10-30 用户确认）。</summary>
        private static List<ActionItem> BuildAppActions(AppEntry target)
        {
            // 内置命令条目没有应用动作（工具自带动作面板，M4）；提示条据此自动不显示「操作」段。
            // 绝对路径条目也一样：动作已经摊进列表行（2026-11-30 第二版），不再进动作面板。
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
            UpdateHintBar(); // 面板浮于提示条上方，打开期间整条隐藏
            Actions.PageStep = PageStep;
            Actions.Show(RootBorder, items); // 定位/过滤/键位由组件内部负责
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
                if (listVisible && count > 0) { SetSelected(Math.Min(SelectedIndex() + 1, count - 1)); e.Handled = true; }
                return;
            }
            if (e.Key == Key.Up || (isCtrl && e.Key == Key.K))
            {
                if (listVisible && count > 0) { SetSelected(Math.Max(SelectedIndex() - 1, 0)); e.Handled = true; }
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
