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

        public FolderSearchView()
        {
            InitializeComponent();

            PART_Input.TextChanged += delegate { ScheduleFilter(); };
            PART_Input.PreviewKeyDown += OnPreviewKeyDown;
            PART_List.PreviewKeyDown += OnPreviewKeyDown;
            PART_List.MouseLeftButtonUp += delegate { ActivateSelected(false); };
            PART_List.ItemsSource = _shown;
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

            PART_DirLabel.Text = _dir;
            PART_DirLabel.ToolTip = _dir;
            PART_Input.Text = "";   // 触发 TextChanged → 空查询 → 收起列表
            SetListVisible(false);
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
                SetListVisible(true);
                ShowEmptyHint(false);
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
            SetListVisible(true);
            ShowEmptyHint(_shown.Count == 0);
            PART_List.SelectedIndex = _shown.Count > 0 ? 0 : -1;
            if (_shown.Count > 0) PART_List.ScrollIntoView(_shown[0]);
        }

        private void SetListVisible(bool visible)
        {
            _listVisible = visible;
            PART_ListArea.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            PART_Footer.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible) PART_List.SelectedIndex = -1;
            ApplyHeaderShape(visible);
        }

        /// <summary>
        /// 头部面板的圆角/下边框随列表状态切换：
        /// 列表收起时它是窗口唯一可见的面板，四角都要圆、且不能留下分隔线；
        /// 列表展开时它只负责顶部两角，底边留给列表与页脚衔接。
        /// </summary>
        private void ApplyHeaderShape(bool listVisible)
        {
            var radius = 8.0; // 与主题 Radius.Window 一致，取不到资源时兜底
            var token = TryFindResource("Radius.Window") as CornerRadius?;
            if (token.HasValue) radius = token.Value.TopLeft;

            PART_Header.CornerRadius = listVisible
                ? new CornerRadius(radius, radius, 0, 0)
                : new CornerRadius(radius);
            PART_Header.BorderThickness = listVisible ? new Thickness(0, 0, 0, 1) : new Thickness(0);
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
