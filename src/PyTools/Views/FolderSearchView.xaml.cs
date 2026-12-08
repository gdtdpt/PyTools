using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PyTools.Core;

namespace PyTools.Views
{
    /// <summary>
    /// 资源管理器「当前目录快搜」视图（2026-11-30）。
    ///
    /// 输入法：输入框只负责收字符，过滤全部丢到线程池，结果按代号回贴——旧查询的结果回来时直接丢弃，
    /// 保证「新输入永远压过旧搜索」，输入过程不被搜索拖慢。
    /// </summary>
    public partial class FolderSearchView : System.Windows.Controls.UserControl, ISearchFocusable
    {
        /// <summary>回车打开某项时触发（路径 + 是否强制新开窗口：Ctrl+Enter 走新窗口，其余在来源窗口原地跳转）。</summary>
        public event Action<string, bool> ItemActivated;

        /// <summary>Esc 触发（视图内拦下来，窗口据此收起）。与主呼出窗同一分层语义。</summary>
        public event Action DismissRequested;

        /// <summary>
        /// 结果区高度上限（DIP），由窗口在落位时注入（工作区高 − 阴影边距 − 头部高）。
        /// 超出时列表内部滚动，而不是让窗口顶出工作区。
        /// </summary>
        public double MaxBodyHeight { get; set; }

        /// <summary>
        /// 结果区可能的最大自然高（提示条 + 列表上限）：窗口据此一次定到够用的高度。
        /// 之后过滤、增删条目都只改内容高度，窗口尺寸不再变。
        /// </summary>
        public double BodyCeiling
        {
            get
            {
                var footer = Metric(ref _footerHeight, PART_Footer);
                var cap = PART_List.MaxHeight;
                if (double.IsNaN(cap) || cap <= 0) cap = 360;
                return footer + cap;
            }
        }

        /// <summary>Ctrl+N/P 与 PgUp/PgDn 的步进条数（与主搜索的翻页手感一致）。</summary>
        private const int PageStep = 8;

        private string _dir = "";
        private bool _pinyin;
        private List<FolderItem> _all;                 // 当前目录全部条目（后台枚举结果）
        private readonly List<FolderItemVM> _shown = new List<FolderItemVM>();
        private readonly Dictionary<string, FolderItemVM> _vmCache = new Dictionary<string, FolderItemVM>();
        private int _loadToken;                        // 目录装载代号：换目录/重新呼出时作废旧枚举
        private int _filterGeneration;                 // 过滤代号：新输入作废旧查询
        private bool _listVisible;
        private HoverSlider _hoverSlider;              // 悬停滑移块（2026-12-07 对齐主列表）

        public FolderSearchView()
        {
            InitializeComponent();

            PART_Input.TextChanged += delegate { ScheduleFilter(); };
            PART_Input.PreviewKeyDown += OnPreviewKeyDown;
            PART_List.PreviewKeyDown += OnPreviewKeyDown;
            PART_List.MouseLeftButtonUp += delegate { ActivateSelected(false); };
            PART_List.ItemsSource = _shown;
            _hoverSlider = HoverSlider.Attach(PART_List, HoverBlock);
        }

        /// <summary>装载一个目录：清空输入、后台枚举当前层，枚举完成后按需补过滤。</summary>
        public void Load(string dir, bool pinyinEnabled)
        {
            _dir = dir ?? "";
            _pinyin = pinyinEnabled;
            _all = null;
            _vmCache.Clear();
            _filterGeneration++;      // 作废进行中的过滤
            var token = ++_loadToken; // 本次装载的代号
            if (_hoverSlider != null) _hoverSlider.Reset(); // 换目录：旧位置的悬停块不能留着

            // 🔴 上一轮的条目必须**真的清掉**，只把结果区折叠起来不够（2026-12-08 第 22 轮）：
            // `_shown` 是 `PART_List.ItemsSource`，收起时只是 `PART_Body.Height = 0` + Collapsed，
            // 容器和条目一直挂在可视树上。下次呼出若 body 因任何原因短暂可见（布局重算、高度补间第一帧），
            // 屏幕上就会先露出上一轮的列表再消失 —— 用户原话「还是会有上一轮的列表残留闪一下」。
            // 清空是 O(n) 的列表操作，几千条也在一帧内完成，且此时窗口还不可见。
            _shown.Clear();
            PART_List.SelectedIndex = -1;

            PART_DirLabel.Text = _dir;
            PART_DirLabel.ToolTip = _dir;
            PART_Input.Text = "";   // 触发 TextChanged → 空查询 → 收起列表
            SetListVisible(false, true); // 换目录直接收，不补间：窗口本身也要跟着回折叠态
            PART_Input.Focus();

            Task.Run(delegate { return FolderSearch.Load(_dir, _pinyin); })
                .ContinueWith(delegate(Task<List<FolderItem>> task)
                {
                    var items = task.Result ?? new List<FolderItem>();
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        // 只认「最后一次装载」的结果：期间换过目录或重新呼出就丢弃
                        if (token != _loadToken) return;
                        _all = items;
                        if (PART_Input.Text.Trim().Length > 0) ScheduleFilter(); // 枚举期间用户已经打字
                    }), DispatcherPriority.Background);
                });
        }

        public void FocusSearch()
        {
            PART_Input.Focus();
            Keyboard.Focus(PART_Input);
        }

        /// <summary>
        /// 诊断用：头部（输入框那块）底边相对根 Border 底边的偏移（DIP）。
        /// `0` = 输入框钉在窗口底部不动；正数 = 内容比窗口高、头部被顶出窗口下边缘（看起来「跳下去」）；
        /// 负数 = 窗口比内容高、头部浮起来（看起来「弹上去」）。用户报告的「输入框弹跳 / 闪烁」就是它不为 0。
        /// </summary>
        public double HeaderBottomOffset()
        {
            var p = PART_Header.TranslatePoint(new Point(0, PART_Header.ActualHeight), RootBorder);
            return p.Y - RootBorder.ActualHeight;
        }

        /// <summary>结果区当前高度（DIP），诊断用。</summary>
        public double BodyHeight { get { return CurrentBodyHeight(); } }

        /// <summary>直接写入查询词（截图自验 / 脚本驱动用），会照常触发一次过滤。</summary>
        public void SetQuery(string query)
        {
            PART_Input.Text = query ?? "";
            PART_Input.CaretIndex = PART_Input.Text.Length;
        }

        // ---- 过滤 ----

        private void ScheduleFilter()
        {
            var query = PART_Input.Text ?? "";
            var generation = ++_filterGeneration;

            if (query.Trim().Length == 0)
            {
                _shown.Clear();
                // ItemsSource 是同一个 List 实例，需要显式刷新
                PART_List.Items.Refresh();
                SetListVisible(false);
                return;
            }

            var all = _all;
            if (all == null)
            {
                // 枚举还没回来：先显示空壳，等枚举完成会重新调度
                _shown.Clear();
                PART_List.Items.Refresh();
                ShowEmptyHint(false);      // 先定内容形态，SetListVisible 才能量到正确自然高
                SetListVisible(true);
                return;
            }

            var pinyin = _pinyin;
            Task.Run(delegate { return FolderSearch.Filter(all, query, pinyin); })
                .ContinueWith(delegate(Task<List<FolderItem>> task)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (generation != _filterGeneration) return; // 已有更新的输入，丢弃本次结果
                        ApplyResult(task.Result);
                    }), DispatcherPriority.Background);
                });
        }

        private void ApplyResult(List<FolderItem> items)
        {
            _shown.Clear();
            if (items != null)
            {
                foreach (var item in items)
                {
                    FolderItemVM vm;
                    if (!_vmCache.TryGetValue(item.FullPath, out vm))
                    {
                        vm = new FolderItemVM(item);
                        _vmCache[item.FullPath] = vm;
                    }
                    _shown.Add(vm);
                }
            }

            PART_List.Items.Refresh();
            ShowEmptyHint(_shown.Count == 0);
            SetListVisible(true);
            PART_List.SelectedIndex = _shown.Count > 0 ? 0 : -1;
            if (_shown.Count > 0) PART_List.ScrollIntoView(_shown[0]);
        }

        /// <summary>
        /// 结果区显隐（2026-12-07 第十六轮补动效）。
        ///
        /// 这里只写「结果区自身高度」，窗口尺寸不动：呼出时窗口已经一次定到
        /// 「头部 + 结果区上限」，内容比窗口矮时多出来的是顶部透明区。
        /// 补间期间内部一律 Auto 排布、超出部分由 `ClipToBounds` 裁掉，不能压扁 ListBox。
        ///
        /// 方向分流与主搜索同口径：变长补间、变矮直切（补间收缩会让条目从贴着输入框那一侧
        /// 被一点点吃掉，观感比直切差）。
        /// </summary>
        private void SetListVisible(bool visible, bool immediate = false)
        {
            _listVisible = visible;
            if (!visible) PART_List.SelectedIndex = -1;
            ApplyHeaderShape(visible);

            if (!visible)
            {
                CollapseBody(immediate);
                return;
            }

            PART_Footer.Visibility = Visibility.Visible;
            ExpandBodyTo(MeasureBodyHeight());
        }

        /// <summary>
        /// 收起结果区（清空查询 / 换目录）：**一律直切**，不做收缩补间
        /// （条目会从贴着输入框那一侧被逐帧吃掉，看起来像输入框在吞内容）。
        /// </summary>
        private void CollapseBody(bool immediate)
        {
            var from = CurrentBodyHeight();
            PART_Footer.Visibility = Visibility.Collapsed;
            if (_hoverSlider != null) _hoverSlider.Reset();

            MotionFx.StopDrive(PART_Body);
            PART_Body.Visibility = Visibility.Collapsed;
            SetBodyHeight(0);
            Logger.Debug(string.Format("fs body collapse from={0:0.0}", from));
        }

        private void ExpandBodyTo(double target)
        {
            PART_Body.Visibility = Visibility.Visible;
            var from = CurrentBodyHeight();
            // 上限：窗口高不能顶出工作区，超出的部分交给列表内部滚动
            if (MaxBodyHeight > 0 && target > MaxBodyHeight) target = MaxBodyHeight;

            // 首次出现（窗口还停在只有输入框的高）算结构变化，后续过滤按更短的节奏
            var ms = AnimateBody ? MotionFx.MoveMs(from <= 0.5 ? "Motion.ListMs" : "Motion.FilterMs") : 0;
            Logger.Debug(string.Format("fs body expand from={0:0.0} target={1:0.0} ms={2:0} animate={3}",
                from, target, ms, AnimateBody));
            if (target <= 0 || ms <= 0 || target <= from + 0.5)
            {
                // 变矮 / 首次无法测量 / 简洁模式：直切（理由见 SetListVisible 注释）
                MotionFx.StopDrive(PART_Body);
                SetBodyHeight(target);
                return;
            }
            MotionFx.Drive(PART_Body, from, target, ms,
                delegate(double h) { SetBodyHeight(h); },
                delegate { SetBodyHeight(target); });
        }

        /// <summary>
        /// 写结果区高度。**只动内容，不动窗口**。
        ///
        /// 🔴 2026-12-08 第 21 轮定稿：过滤期间绝不再改窗口尺寸。分层窗口（AllowsTransparency）
        /// 每改一次尺寸都要重建整块 redirection surface，实测单次 15~55ms；这段时间画面上还是
        /// 旧表面，而窗口已经按新高度重排了 —— 底边锚定的内容就会在窗口里上下滑一下再归位。
        /// 用户第 20 轮报「整窗闪烁」（窗口比内容高的那些帧露透明底）之后，第 21 轮报「不闪了，
        /// 但列表高度变化时输入框还在上下移动」，就是这一条：探针实测窗口底边全程恒定 ±1 物理像素、
        /// 头部偏移恒 −1.0 DIP，几何是对的，动的是渲染。
        /// </summary>
        private void SetBodyHeight(double h)
        {
            var clamped = MaxBodyHeight > 0 && h > MaxBodyHeight ? MaxBodyHeight : Math.Max(0, h);
            PART_Body.Height = clamped;
        }

        /// <summary>当前高度：补间中读设定值（`ActualHeight` 要等下一次 Arrange，会滞后一帧）；
        /// 交回 Auto 时读渲染高。</summary>
        private double CurrentBodyHeight()
        {
            return double.IsNaN(PART_Body.Height) ? PART_Body.ActualHeight : PART_Body.Height;
        }

        /// <summary>窗口没显示（`Load` 阶段、自验预载）时不补间，免得在不可见时跑一遍动画。</summary>
        private bool AnimateBody { get { return IsVisible; } }

        /// <summary>
        /// 单个条目的行高（含 `Layout.ItemMargin` 的上下外边距）。
        /// 🔴 `RowBaseHeight` 与 XAML DataTemplate 里 `<Grid Height="36">` 必须同步改。
        /// </summary>
        private const double RowBaseHeight = 36;

        private double _rowHeight = -1;      // 懒算：36 + ItemMargin 垂直和
        private double _footerHeight = -1;   // 键位提示条自然高（与列表内容无关，可缓存）
        private double _emptyHintHeight = -1;

        /// <summary>
        /// 结果区高度（DIP）—— **算出来的，不是量出来的**。
        ///
        /// 🔴 别用「临时 Height=Auto + Measure(∞)」去量 `PART_Body`（dev17 的错法，2026-12-08 实测推翻）：
        /// 列表开了虚拟化（`VirtualizingStackPanel` + `Recycling`），无限高约束下它只按**当前已实现的
        /// 那一段**报 DesiredSize —— 上一轮有几行、这一轮就还报几行。表现为同一个查询两次进窗高度不同：
        /// 实测敲 `p` 得 803、退格再敲 `p` 得 403、1 条结果的 `py` 反而不缩（停在 803）。
        /// 用户看到的就是「有时候列表显示不全、有时候一大片空白」（2026-12-08 反馈截图）。
        ///
        /// 行数与行高都是确定的，直接乘出来最稳：`min(条数 × 行高 + 列表内边距, 列表上限) + 提示条高`。
        /// 只有「提示条 / 空提示」这两个从不虚拟化的元素才去 Measure，且各量一次就缓存。
        /// </summary>
        private double MeasureBodyHeight()
        {
            var footer = Metric(ref _footerHeight, PART_Footer);
            double listH;
            if (_shown.Count == 0)
            {
                listH = Metric(ref _emptyHintHeight, PART_EmptyHint);
            }
            else
            {
                var padV = PART_List.Padding.Top + PART_List.Padding.Bottom;
                var cap = PART_List.MaxHeight;
                if (double.IsNaN(cap) || cap <= 0) cap = 360;
                listH = Math.Min(_shown.Count * RowHeight() + padV, cap);
            }
            var total = footer + listH;
            Logger.Debug(string.Format("fs body metric count={0} footer={1:0.0} list={2:0.0} total={3:0.0}",
                _shown.Count, footer, listH, total));
            return total;
        }

        private double RowHeight()
        {
            if (_rowHeight > 0) return _rowHeight;
            var extra = 4.0; // Layout.ItemMargin = 8,2,8,2 的兜底
            var token = TryFindResource("Layout.ItemMargin") as Thickness?;
            if (token.HasValue) extra = token.Value.Top + token.Value.Bottom;
            _rowHeight = RowBaseHeight + extra;
            return _rowHeight;
        }

        /// <summary>量一个「高度与列表内容无关」的元素并缓存。收起态看不见的元素先临时显形再还原。</summary>
        private static double Metric(ref double cache, FrameworkElement fe)
        {
            if (cache > 0) return cache;
            var hidden = fe.Visibility != Visibility.Visible;
            if (hidden) fe.Visibility = Visibility.Visible;
            fe.InvalidateMeasure();
            fe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var h = fe.DesiredSize.Height; // DesiredSize 已含 Margin
            if (hidden) fe.Visibility = Visibility.Collapsed;
            if (h > 0) cache = h;
            return h;
        }

        /// <summary>
        /// 头部面板的圆角/分隔线随列表状态切换。
        /// 布局是「提示条 → 列表 → 输入框 + 目录」（窗口贴屏幕底部，输入框钉在底下），
        /// 所以头部在窗口最**下**方：列表展开时只圆下面两角、顶边留给分隔线；
        /// 收起时它是窗口唯一可见的面板，四角都要圆、且不能留分隔线。
        /// 提示条在窗口最上方，只用上面两角。
        ///
        /// 🔴 顶分隔线只在展开时出现，**必须用内边距把它抵掉**（上内边距 10 → 9）：
        /// 否则展开时头部凭空高 1 DIP，内容贴窗口底边排、输入框会随每次展开/收起上下挪 1 DIP
        /// （2026-12-08 用户报「输入框上下弹跳」的同源问题之一）。
        /// </summary>
        private void ApplyHeaderShape(bool listVisible)
        {
            var radius = 8.0; // 与主题 Radius.Window 一致，取不到资源时兜底
            var token = TryFindResource("Radius.Window") as CornerRadius?;
            if (token.HasValue) radius = token.Value.TopLeft;

            PART_Header.CornerRadius = listVisible
                ? new CornerRadius(0, 0, radius, radius)
                : new CornerRadius(radius);
            PART_Header.BorderThickness = listVisible ? new Thickness(0, 1, 0, 0) : new Thickness(0);
            PART_Header.Padding = listVisible ? new Thickness(14, 9, 14, 10) : new Thickness(14, 10, 14, 10);
            PART_Footer.CornerRadius = new CornerRadius(radius, radius, 0, 0);
        }

        private void ShowEmptyHint(bool show)
        {
            PART_EmptyHint.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            PART_List.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        }

        // ---- 键位（与主搜索同口径：↑↓ / Ctrl+J K 逐步，Ctrl+N P / PgUp PgDn 翻页，↵ 打开，Esc 收起）----

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            var isCtrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

            if (e.Key == Key.Down || (isCtrl && e.Key == Key.J))
            {
                MoveSelection(1);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Up || (isCtrl && e.Key == Key.K))
            {
                MoveSelection(-1);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.PageDown || (isCtrl && e.Key == Key.N))
            {
                MoveSelection(PageStep);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.PageUp || (isCtrl && e.Key == Key.P))
            {
                MoveSelection(-PageStep);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Enter)
            {
                // Ctrl+Enter：不进当前资源管理器窗口，强制新开一个（想并排看两个目录时用）
                ActivateSelected(isCtrl);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                // 视图自己先收：不依赖窗口级隧道事件（焦点在列表/输入框时都要生效）
                var dismiss = DismissRequested;
                if (dismiss != null) dismiss();
                e.Handled = true;
            }
        }

        private void MoveSelection(int delta)
        {
            if (!_listVisible || _shown.Count == 0) return;
            var index = PART_List.SelectedIndex + delta;
            if (index < 0) index = 0;
            if (index >= _shown.Count) index = _shown.Count - 1;
            PART_List.SelectedIndex = index;
            PART_List.ScrollIntoView(PART_List.SelectedItem);
        }

        private void ActivateSelected(bool forceNewWindow)
        {
            var vm = PART_List.SelectedItem as FolderItemVM;
            if (vm == null) return;
            var handler = ItemActivated;
            if (handler != null) handler(vm.Source.FullPath, forceNewWindow);
        }
    }

    /// <summary>列表项视图模型。图标走 getter 懒加载——虚拟化下只有真正渲染的项才会取图标。</summary>
    public sealed class FolderItemVM
    {
        private bool _iconLoaded;
        private BitmapSource _icon;

        public FolderItemVM(FolderItem source)
        {
            Source = source;
        }

        public FolderItem Source { get; private set; }
        public string Name { get { return Source.Name; } }
        public string Detail { get { return Source.Detail; } }

        public BitmapSource Icon
        {
            get
            {
                if (!_iconLoaded)
                {
                    _iconLoaded = true;
                    try
                    {
                        _icon = Source.IsDirectory
                            ? FileIcons.Folder()
                            : FileIcons.ForFile(Source.FullPath);
                    }
                    catch { _icon = null; }
                }
                return _icon;
            }
        }
    }
}
