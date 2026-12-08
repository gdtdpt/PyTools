using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PyTools.Core;

namespace PyTools.Views
{
    /// <summary>搜索框焦点接口：呼出壳不关心内容视图的具体类型。</summary>
    public interface ISearchFocusable
    {
        void FocusSearch();
    }

    /// <summary>
    /// 剪贴板条目视图模型。缩略图走 getter 懒加载——ListBox 虚拟化下只有已实现的容器会读取绑定，
    /// 100 条历史不会全量解码（配合 ClipboardHistory 内的按 id 缓存，重复读取零成本）。
    /// </summary>
    public sealed class ClipItemVM : INotifyPropertyChanged, IBadgedItem
    {
        private readonly ClipboardHistory _history;
        private string _badge = "";
        private BitmapSource _thumb;
        private bool _thumbTried;

        public ClipItemVM(ClipRecord record, ClipboardHistory history)
        {
            Record = record;
            _history = history;
        }

        public ClipRecord Record { get; private set; }

        public bool IsImage { get { return Record.IsImage; } }
        public bool IsFile { get { return Record.Kind == ClipKind.Files; } }
        public bool IsMissing { get { return Record.IsMissing; } }
        public string Title { get { return Record.Preview; } }
        public string Glyph { get { return Record.Glyph; } }

        /// <summary>文件行图标：按扩展名走 shell 小图标（内存缓存，文件已删除也能出图标）。</summary>
        public BitmapSource FileIcon
        {
            get
            {
                if (!IsFile) return null;
                if (_iconTried) return _icon;
                _iconTried = true;
                try
                {
                    var path = Record.Files != null && Record.Files.Count > 0 ? Record.Files[0].Path : null;
                    _icon = FileIcons.ForPath(path);
                }
                catch { _icon = null; }
                return _icon;
            }
        }

        private BitmapSource _icon;
        private bool _iconTried;

        public string Subtitle
        {
            get
            {
                if (Record.IsImage) EnsureThumb(); // 图片尺寸要等缩略图解码后才知道
                return Record.Subtitle;
            }
        }

        public BitmapSource Thumb
        {
            get { EnsureThumb(); return _thumb; }
        }

        private void EnsureThumb()
        {
            if (_thumbTried) return;
            _thumbTried = true;
            _thumb = _history != null ? _history.GetThumbnail(Record) : null;
            if (_thumb != null) Notify("Subtitle"); // 尺寸回填后刷新副标题
        }

        public string Badge
        {
            get { return _badge; }
            set { if (_badge != value) { _badge = value; Notify("Badge"); } }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void Notify(string name)
        {
            if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>
    /// 剪贴板视图（M3，C2/S9）：过滤、锚定可视区角标、选择回填。
    /// 与应用列表共用呼出壳与令牌，但语义不同：空查询显示全部记录。
    /// </summary>
    public partial class ClipboardView : UserControl, ISearchFocusable
    {
        private readonly List<ClipItemVM> _items = new List<ClipItemVM>();
        private ClipboardHistory _history;
        private ScrollViewer _scroll;
        private HoverSlider _hoverSlider;
        private bool _hintBarShown;
        private bool _resetting;   // ResetForClipboard 期间：几何由呼出壳接管，本视图不请求高度
        private readonly ImeGuard _ime;
        private bool _imePending;   // 输入法组字期间文本变过 → 上屏后补一次过滤

        public ClipboardView()
        {
            InitializeComponent();
            _hoverSlider = HoverSlider.Attach(PART_List, HoverBlock);
            PART_List.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnListScrollChanged));
            PART_List.PreviewMouseLeftButtonUp += OnListClick;
            PART_SearchBox.TextChanged += delegate { OnFilterTextChanged(); };
            // 输入法预输入监视（2026-12-07）：组字期间过滤框里是拼音，照常刷新会把列表刷成拼音命中。
            _ime = ImeGuard.Attach(PART_SearchBox);
            _ime.Ended += OnImeCompositionEnded;
            PreviewKeyDown += OnViewPreviewKeyDown;
            Loaded += delegate
            {
                _scroll = ListBadgeHelper.FindScroll(PART_List);
                // 列表首次布局完成后重算角标（虚拟化容器的位置只有排过版才准确）
                Dispatcher.BeginInvoke(new Action(delegate { RecalcBadges(); }), DispatcherPriority.Loaded);
            };
        }

        /// <summary>条目数变化后请求窗口高度同步（App 订阅：窗口与列表一起变高变矮）。
        /// 剪贴板早先没接这条链，打字过滤时窗口只能靠 SizeToContent 硬跳。
        /// 参数 shrinking = 本次是「变少」：变少必须直切贴合，补间只会在下方留一段空白
        /// （内容已少、窗口还高），与主列表同一条口径（2026-12-03 反馈 3）。</summary>
        public event Action<bool> ContentHeightChanged;

        private void RequestHeightSync(bool shrinking)
        {
            UpdateHintBar();
            if (_resetting || !IsVisible) return;
            var handler = ContentHeightChanged;
            if (handler != null) handler(shrinking);
        }

        /// <summary>过滤框内容变化：输入法组字期间挂起，上屏后补一次（与主搜索同口径）。</summary>
        private void OnFilterTextChanged()
        {
            if (_ime != null && _ime.IsComposing)
            {
                _imePending = true;
                return;
            }
            RefreshList();
        }

        private void OnImeCompositionEnded()
        {
            if (!_imePending) return;
            _imePending = false;
            RefreshList();
        }

        /// <summary>剪辑板历史（App 注入）。</summary>
        public ClipboardHistory History
        {
            get { return _history; }
            set { _history = value; }
        }

        /// <summary>Ctrl+N/P 步进条数（v2.pageStep）。</summary>
        public int PageStep { get; set; }

        /// <summary>选中某条记录（App 负责收起窗口、恢复焦点、写回剪贴板）。</summary>
        public event Action<ClipRecord> SelectRequested;

        public TextBox SearchBox { get { return PART_SearchBox; } }

        public void FocusSearch()
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }

        /// <summary>呼出时重置：清空查询并重建列表（空查询 = 全部记录），滚动归零——每次打开都从最近开始。</summary>
        public void ResetForClipboard()
        {
            _resetting = true;   // 此刻窗口几何由 App 的切视图补间接管，别让本视图再插一脚
            _imePending = false;
            if (_ime != null) _ime.Reset();
            try
            {
                PART_SearchBox.Text = "";
                RefreshList();
            }
            finally { _resetting = false; }
            // 重建 ItemsSource 后虚拟化面板会保留上次的垂直偏移，须显式归零（布局完成后再滚）。
            // ScrollToHome 同时会把选中项带回可视区顶部，与「从最近开始」的语义一致。
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_scroll != null) _scroll.ScrollToHome();
                RecalcBadges();
            }), DispatcherPriority.Loaded);
        }

        /// <summary>历史有新记录时刷新（窗口可见时才刷）。</summary>
        public void OnHistoryChanged()
        {
            if (!IsVisible) return;
            RefreshList();
        }

        // ---- 渲染 ----

        private void RefreshList()
        {
            if (_history == null) return;
            var query = (PART_SearchBox.Text ?? "").Trim();
            _items.Clear();
            foreach (var record in _history.Records)
            {
                if (query.Length > 0 && !Matches(record, query)) continue;
                _items.Add(new ClipItemVM(record, _history));
            }

            PART_List.ItemsSource = null;
            PART_List.ItemsSource = _items;
            SetSelected(_items.Count > 0 ? 0 : -1, scrollIntoView: false);
            RecalcBadges();

            EmptyHint.Text = _history.Records.Count == 0 ? "暂无剪贴板记录" : "没有匹配的记录";
            EmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            // 方向判断用条目数，不量高度：内容刚换时测量链尚未失效完，量回来还是旧高
            var shrinking = _lastItemCount > 0 && _items.Count < _lastItemCount;
            _lastItemCount = _items.Count;
            RequestHeightSync(shrinking);
        }

        /// <summary>上一次渲染出来的条目数（判断变多还是变少）。</summary>
        private int _lastItemCount;

        // ---- 底部提示条（与 SummonView 同一套：底对齐锚窗口下缘，列表让位）----

        private void UpdateHintBar()
        {
            var shown = _items.Count > 0;
            if (shown != _hintBarShown)
            {
                _hintBarShown = shown;
                if (shown)
                {
                    HintBar.Visibility = Visibility.Visible;
                    HintBar.Opacity = 0;
                    MotionFx.Fade(HintBar, 1, MotionFx.Ms("Motion.FadeMs"));
                }
                else
                {
                    HintBar.BeginAnimation(UIElement.OpacityProperty, null);
                    HintBar.Opacity = 1;
                    HintBar.Visibility = Visibility.Collapsed;
                }
            }
            var reserve = 0.0;
            if (_hintBarShown)
            {
                // 同 SummonView：不能优先用 ActualHeight（上一次 Arrange 的旧值，可能是只剩
                // Padding + 边框的 11 DIP 空壳），否则列表让位不足、最后一项被提示条压住。
                HintBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                reserve = HintBar.DesiredSize.Height;
            }
            if (Math.Abs(ListArea.Margin.Bottom - reserve) < 0.5) return;
            ListArea.Margin = new Thickness(0, 0, 0, reserve);
        }

        /// <summary>过滤：文本匹配全文，文件匹配文件名与路径；图片没有可搜文本，不参与匹配（v1 语义）。</summary>
        private static bool Matches(ClipRecord record, string query)
        {
            if (record.Kind == ClipKind.Text)
                return record.Text != null && record.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            if (record.Kind == ClipKind.Files)
            {
                foreach (var file in record.Files)
                {
                    if (file.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    if (file.Path.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }
            return false;
        }

        // ---- 选择与键位 ----

        private void OnViewPreviewKeyDown(object sender, KeyEventArgs e)
        {
            var count = _items.Count;
            var isCtrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

            if (e.Key == Key.Down || (isCtrl && e.Key == Key.J))
            {
                if (count > 0) { bool wrapped; SetSelected(ListNav.Next(SelectedIndex(), count, out wrapped)); e.Handled = true; }
                return;
            }
            if (e.Key == Key.Up || (isCtrl && e.Key == Key.K))
            {
                if (count > 0) { bool wrapped; SetSelected(ListNav.Prev(SelectedIndex(), count, out wrapped)); e.Handled = true; }
                return;
            }
            if (isCtrl && e.Key == Key.N)
            {
                if (count > 0) { SetSelected(Math.Min(SelectedIndex() + Math.Max(1, PageStep), count - 1)); e.Handled = true; }
                return;
            }
            if (isCtrl && e.Key == Key.P)
            {
                if (count > 0) { SetSelected(Math.Max(SelectedIndex() - Math.Max(1, PageStep), 0)); e.Handled = true; }
                return;
            }
            if (e.Key == Key.Enter)
            {
                if (SelectedIndex() >= 0 && count > 0) { ActivateAt(SelectedIndex()); e.Handled = true; }
                return;
            }
            if (isCtrl && (e.Key >= Key.D0 && e.Key <= Key.D9 || e.Key >= Key.NumPad0 && e.Key <= Key.NumPad9))
            {
                // Ctrl+数字 1-0 选中当前可视区第 1-10 条（0 = 第 10 个），仅选中不启动（回车确认），与应用列表同一条规则；
                // 裸数字放行进过滤框（2026-11-24 恢复 v1 语义）
                if (count > 0)
                {
                    var digit = (int)((e.Key >= Key.NumPad0 && e.Key <= Key.NumPad9)
                        ? e.Key - Key.NumPad0
                        : e.Key - Key.D0);
                    var position = digit == 0 ? 9 : digit - 1;
                    var index = ListBadgeHelper.FirstVisibleIndex(PART_List, _scroll, count) + position;
                    if (index < count) SetSelected(index);
                    e.Handled = true;
                }
            }
        }

        private int SelectedIndex()
        {
            var index = PART_List.SelectedIndex;
            return index < 0 ? 0 : index;
        }

        private void SetSelected(int index, bool scrollIntoView = true)
        {
            PART_List.SelectedIndex = index;
            if (scrollIntoView && index >= 0 && index < _items.Count)
            {
                PART_List.ScrollIntoView(_items[index]);
                Dispatcher.BeginInvoke(new Action(delegate { RecalcBadges(); }), DispatcherPriority.Loaded);
            }
        }

        private void ActivateAt(int index)
        {
            if (index < 0 || index >= _items.Count) return;
            var handler = SelectRequested;
            if (handler != null) handler(_items[index].Record);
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

        // ---- 角标 ----

        private void OnListScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_scroll == null) _scroll = ListBadgeHelper.FindScroll(PART_List);
            RecalcBadges();
        }

        private void RecalcBadges()
        {
            ListBadgeHelper.UpdateBadges(_items, ListBadgeHelper.FirstVisibleIndex(PART_List, _scroll, _items.Count));
        }

        // ---- 圆角裁切（与 SummonView 同因：Border.CornerRadius 不裁子内容，搜索栏白底会伸出圆角）----

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            var radius = 8.0;
            if (TryFindResource("Radius.Window") is CornerRadius corner) radius = corner.TopLeft;
            if (radius > 0 && ContentGrid.ActualWidth > 0)
            {
                ContentGrid.Clip = new RectangleGeometry(
                    new Rect(0, 0, ContentGrid.ActualWidth, ContentGrid.ActualHeight), radius, radius);
            }
        }
    }
}
