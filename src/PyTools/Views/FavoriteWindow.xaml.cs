using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PyTools.Core;

namespace PyTools.Views
{
    /// <summary>
    /// 收藏夹配置窗（2026-12-01，2.4.0 P0）。
    ///
    /// 草稿-保存：窗里的所有编辑（改名、拖入、删条目、改别名、切换显示形式）只改内存副本，
    /// 点「保存」才写回 collections.json 并通知主搜索刷新；「取消」/Esc 丢弃。
    /// 同一个收藏夹不重复开窗（再次触发只激活已有窗）。
    /// </summary>
    public partial class FavoriteWindow : Window
    {
        /// <summary>
        /// 草稿条目（行内只读 + 标题可原地改名）。
        ///
        /// 标题口径（2026-12-01 用户确认）：默认就是目录名 / 文件名，不去猜「别名」这个概念；
        /// 点标题进编辑态，正好用来覆盖默认名。所以别名留空 = 跟随文件/目录重命名，不是「没设置」。、
        /// </summary>
        public sealed class DraftItem : INotifyPropertyChanged
        {
            private string _alias = "";
            private string _editText = "";
            private bool _editing;

            /// <summary>路径必须是属性：WPF 绑定不认公开字段（踩过——路径列静默空白）。</summary>
            public string Path { get; set; }

            public string AddedAt { get; set; }
            public bool IsDirectory { get; set; }
            public bool Dead { get; set; }

            /// <summary>行首图标（目录走文件夹图标，文件走真实图标；失效条目按扩展名兜底）。</summary>
            public ImageSource Icon { get; set; }

            /// <summary>默认标题 = 路径的目录名 / 文件名。</summary>
            public string DefaultTitle { get { return Favorites.NameOfPath(Path); } }

            /// <summary>显示标题：别名非空则用别名，否则跟随默认标题。</summary>
            public string Title { get { return string.IsNullOrEmpty(_alias) ? DefaultTitle : _alias; } }

            /// <summary>副标题：完整路径；失效条目在**前面**标原因——路径长时后半截会被省略号吃掉，标在尾部等于看不见。</summary>
            public string PathText { get { return Dead ? "路径不存在 · " + Path : Path; } }

            public string Alias
            {
                get { return _alias; }
                set
                {
                    var text = value ?? "";
                    if (_alias == text) return;
                    _alias = text;
                    Raise("Alias");
                    Raise("Title");
                }
            }

            /// <summary>
            /// 编辑框里的草稿文本：进编辑态时预填当前标题（别名或目录/文件名），
            /// 提交时才写回 <see cref="Alias"/>——输入过程中不改数据，Esc 天然就是「什么都没发生」。
            /// </summary>
            public string EditText
            {
                get { return _editText; }
                set
                {
                    var text = value ?? "";
                    if (_editText == text) return;
                    _editText = text;
                    Raise("EditText");
                }
            }

            /// <summary>是否处于改名态：标题在文本与输入框之间切换。</summary>
            public bool Editing
            {
                get { return _editing; }
                set
                {
                    if (_editing == value) return;
                    _editing = value;
                    Raise("Editing");
                    Raise("TitleVisible");
                    Raise("EditorVisible");
                }
            }

            public Visibility TitleVisible
            {
                get { return _editing ? Visibility.Collapsed : Visibility.Visible; }
            }

            public Visibility EditorVisible
            {
                get { return _editing ? Visibility.Visible : Visibility.Collapsed; }
            }

            private void Raise(string name)
            {
                if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs(name));
            }

            public event PropertyChangedEventHandler PropertyChanged;
        }

        private static readonly Dictionary<string, FavoriteWindow> OpenWindows =
            new Dictionary<string, FavoriteWindow>(StringComparer.OrdinalIgnoreCase);

        private readonly Favorites _store;
        private readonly FavoriteGroup _target;   // null = 新建
        private readonly bool _isNew;
        private readonly Action<FavoriteGroup> _onSaved;
        private readonly ObservableCollection<DraftItem> _items = new ObservableCollection<DraftItem>();

        private readonly string _initialSnapshot;
        private bool _saved;

        /// <summary>打开（或激活已开的）配置窗。group 为 null 时新建；保存成功后回调 onSaved。</summary>
        public static void Open(Favorites store, FavoriteGroup group, Action<FavoriteGroup> onSaved)
        {
            if (store == null) return;
            var key = group == null ? "<new>" : "g:" + group.Name;
            FavoriteWindow existing;
            if (OpenWindows.TryGetValue(key, out existing))
            {
                try
                {
                    if (existing.IsLoaded)
                    {
                        existing.Activate();
                        existing.Topmost = true;
                        existing.NameBox.Focus();
                        existing.NameBox.SelectAll();
                        return;
                    }
                }
                catch { }
                OpenWindows.Remove(key);
            }

            var window = new FavoriteWindow(store, group, onSaved);
            OpenWindows[key] = window;
            window.Closed += delegate { OpenWindows.Remove(key); };
            window.Show();
            window.Activate();
            window.Topmost = true;   // Show 之后再钉一次（同 WorkflowRunWindow 的口径）
            window.NameBox.Focus();
            window.NameBox.SelectAll();
        }

        private FavoriteWindow(Favorites store, FavoriteGroup group, Action<FavoriteGroup> onSaved)
        {
            InitializeComponent();
            _store = store;
            _target = group;
            _onSaved = onSaved;
            _isNew = group == null;
            HoverSlider.Attach(ItemList, HoverBlock); // 悬停滑移块（2026-12-02）

            TitleText.Text = _isNew ? "新建收藏夹" : "修改收藏夹";

            var name = _isNew ? NextDefaultName() : group.Name;
            var view = _isNew ? "list" : group.View;
            NameBox.Text = name;
            ViewGrid.IsChecked = string.Equals(view, "grid", StringComparison.OrdinalIgnoreCase);
            ViewList.IsChecked = ViewGrid.IsChecked != true;

            if (!_isNew)
                foreach (var item in group.Items) _items.Add(ToDraft(item));

            ItemList.ItemsSource = _items;
            UpdateEmptyState();
            _initialSnapshot = Snapshot();
        }

        /// <summary>新建时的默认名：避开已有组名（名称不能带空格，所以用数字后缀）。</summary>
        private string NextDefaultName()
        {
            const string baseName = "新收藏夹";
            if (_store.Find(baseName) == null) return baseName;
            for (var i = 2; i < 100; i++)
            {
                var candidate = baseName + i;
                if (_store.Find(candidate) == null) return candidate;
            }
            return baseName + DateTime.Now.ToString("HHmmss");
        }

        private static DraftItem ToDraft(FavoriteItem item)
        {
            bool isDir = false;
            bool exists = false;
            try
            {
                isDir = Directory.Exists(item.Path);
                exists = isDir || File.Exists(item.Path);
            }
            catch { }
            return new DraftItem
            {
                Path = item.Path,
                Alias = item.Alias,
                AddedAt = item.AddedAt,
                IsDirectory = isDir,
                Dead = !exists,
                Icon = IconOf(item.Path, isDir)
            };
        }

        /// <summary>行首图标：目录取文件夹图标；文件取真实图标（exe/lnk 读文件自身，其余按扩展名）。</summary>
        private static ImageSource IconOf(string path, bool isDirectory)
        {
            try { return isDirectory ? FileIcons.Folder() : FileIcons.ForFileLarge(path); }
            catch { return null; }
        }


        // ---- 拖入 ----

        private void OnDragOver(object sender, DragEventArgs e)
        {
            var ok = e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop);
            e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
            DropHighlighter.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
            e.Handled = true;
        }

        private void OnDragLeave(object sender, DragEventArgs e)
        {
            DropHighlighter.Visibility = Visibility.Collapsed;
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            DropHighlighter.Visibility = Visibility.Collapsed;
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths == null) return;

            var added = 0;
            var duplicates = 0;
            var invalid = 0;
            foreach (var raw in paths)
            {
                var path = (raw ?? "").Trim();
                if (path.Length == 0) continue;
                if (IndexOf(path) >= 0) { duplicates++; continue; }
                var draft = new DraftItem { Path = path, AddedAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") };
                try
                {
                    draft.IsDirectory = Directory.Exists(path);
                    draft.Dead = !draft.IsDirectory && !File.Exists(path);
                }
                catch { draft.Dead = true; }
                if (draft.Dead) { invalid++; continue; }
                draft.Icon = IconOf(path, draft.IsDirectory);
                _items.Add(draft);
                added++;
            }

            UpdateEmptyState();
            if (added > 0) ShowError(null);
            else if (duplicates > 0) ShowError("这 " + duplicates + " 项已经在收藏夹里了");
            else if (invalid > 0) ShowError("没有可加入的路径（" + invalid + " 项不存在）");
            e.Handled = true;
        }

        private int IndexOf(string path)
        {
            for (var i = 0; i < _items.Count; i++)
                if (string.Equals(_items[i].Path, path, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        // ---- 行操作 ----

        private void OnRemoveClick(object sender, RoutedEventArgs e)
        {
            var button = sender as FrameworkElement;
            var item = button != null ? button.Tag as DraftItem : null;
            if (item == null) return;
            if (ReferenceEquals(_editing, item)) _editing = null; // 正在改名的行被删：清掉编辑态引用
            _items.Remove(item);
            UpdateEmptyState();
        }

        // ---- 标题原地改名（2026-12-01 用户口径）----

        private DraftItem _editing;   // 正在改名的条目（null = 全在只读态）
        private bool _endingEdit;     // 收尾中：提交/撤销引发的失焦回调要忽略

        /// <summary>点标题进编辑态：输入框顶替标题并预填当前标题，直接全选，用户可整段替换。</summary>
        private void OnTitleClick(object sender, MouseButtonEventArgs e)
        {
            var element = sender as FrameworkElement;
            var item = element != null ? element.DataContext as DraftItem : null;
            if (item == null) return;
            BeginEdit(item);
            e.Handled = true;
        }

        private void BeginEdit(DraftItem item)
        {
            if (item == null) return;
            if (ReferenceEquals(_editing, item)) return;
            if (_editing != null) CommitEdit(_editing); // 换行改名：上一行先落盘，不留两个输入框
            _editing = item;
            item.EditText = item.Title;  // 预填当前标题（别名 / 目录名 / 文件名）
            item.Editing = true;
        }

        /// <summary>输入框显形后抢焦点并全选（同步 Focus 在可视化切换的同一拍里可能拿不到焦点）。</summary>
        private void OnAliasVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            var box = sender as TextBox;
            if (box == null || box.Visibility != Visibility.Visible) return;
            box.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (!box.IsVisible) return;
                box.Focus();
                box.SelectAll();
            }), DispatcherPriority.Input);
        }

        private void OnAliasKeyDown(object sender, KeyEventArgs e)
        {
            var item = DataContextOf(sender);
            if (item == null) return;
            if (e.Key == Key.Enter) { CommitEdit(item); e.Handled = true; }
            else if (e.Key == Key.Escape) { CancelEdit(item); e.Handled = true; }
        }

        /// <summary>失焦保存：点别处、点保存、拖入新文件都算「改完了」。</summary>
        private void OnAliasLostFocus(object sender, RoutedEventArgs e)
        {
            var item = DataContextOf(sender);
            if (item == null || _endingEdit || !item.Editing) return;
            CommitEdit(item);
        }

        private static DraftItem DataContextOf(object sender)
        {
            var element = sender as FrameworkElement;
            return element != null ? element.DataContext as DraftItem : null;
        }

        /// <summary>提交：空值（或与默认名相同）一律回落目录名 / 文件名，别名不存冗余副本。</summary>
        private void CommitEdit(DraftItem item)
        {
            if (item == null) return;
            var text = (item.EditText ?? "").Trim();
            item.Alias = string.Equals(text, item.DefaultTitle, StringComparison.OrdinalIgnoreCase) ? "" : text;
            EndEdit(item);
        }

        /// <summary>Esc 撤销：输入过程从不写数据，退出编辑态即恢复原名。</summary>
        private void CancelEdit(DraftItem item)
        {
            if (item == null) return;
            EndEdit(item);
        }

        private void EndEdit(DraftItem item)
        {
            if (item == null) return;
            _endingEdit = true;
            item.Editing = false;
            _endingEdit = false;
            if (ReferenceEquals(_editing, item)) _editing = null;
        }

        private void UpdateEmptyState()
        {
            EmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            CountText.Text = _items.Count == 0 ? "" : _items.Count + " 项";
        }

        private void OnNameChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (ErrorText != null) ShowError(null); // 改动名称即清掉上次的校验红字
        }

        private void OnViewChanged(object sender, RoutedEventArgs e)
        {
            // 仅记录选择：草稿在保存时统一落到 group.View，窗内列表始终按当前选择显示
        }

        // ---- 保存 / 取消 ----

        private void OnSaveClick(object sender, RoutedEventArgs e)
        {
            if (_editing != null) CommitEdit(_editing); // 还有没落盘的改名：保存前先收尾
            var name = (NameBox.Text ?? "").Trim();
            string error;
            if (!_store.NameAvailable(name, _target, out error)) { ShowError(error); NameBox.Focus(); return; }

            FavoriteGroup group;
            if (_isNew) group = _store.Create(name);
            else
            {
                group = _target;
                group.Name = name;
            }
            group.View = ViewGrid.IsChecked == true ? "grid" : "list";

            group.Items.Clear();
            foreach (var draft in _items)
                group.Items.Add(new FavoriteItem
                {
                    Path = draft.Path,
                    Alias = (draft.Alias ?? "").Trim(),
                    AddedAt = draft.AddedAt
                });

            try { _store.Save(); }
            catch (Exception ex)
            {
                ShowError("保存失败：" + ex.Message);
                Logger.Error("favorites save failed: " + ex.Message);
                return;
            }

            Logger.Info("favorites saved: " + group.Name + " items=" + group.Items.Count + " view=" + group.View);
            _saved = true;
            if (_onSaved != null) _onSaved(group);
            Close();
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                // 改名中按 Esc：只撤销这个名字，不关窗（用户口径 2026-12-01）
                if (_editing != null)
                {
                    CancelEdit(_editing);
                    e.Handled = true;
                    return;
                }
                e.Handled = true;
                Close();
                return;
            }
            // Delete 移除选中条目：焦点在别名输入框时让给文本框自己删字符
            if (e.Key == Key.Delete && ItemList.IsKeyboardFocusWithin
                && !(Keyboard.FocusedElement is System.Windows.Controls.TextBox))
            {
                var selected = ItemList.SelectedItem as DraftItem;
                if (selected != null)
                {
                    _items.Remove(selected);
                    UpdateEmptyState();
                    e.Handled = true;
                }
            }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (_saved) return; // 已保存：正常关闭，不再问
            // 有未保存改动时确认（用户口径：未保存关闭要提示「放弃修改？」）
            if (!IsDirty()) return;
            var result = MessageBox.Show(this, "放弃未保存的修改？", "收藏夹",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (result != MessageBoxResult.Yes) e.Cancel = true;
        }

        /// <summary>草稿快照：名称 + 显示形式 + 条目（顺序敏感，别名与路径一起比）。</summary>
        private string Snapshot()
        {
            var builder = new System.Text.StringBuilder();
            builder.Append((NameBox.Text ?? "").Trim()).Append('|')
                   .Append(ViewGrid.IsChecked == true ? "grid" : "list").Append('|');
            foreach (var item in _items)
                builder.Append((item.Alias ?? "").Trim()).Append('@').Append(item.Path).Append(';');
            return builder.ToString();
        }

        private bool IsDirty()
        {
            return !string.Equals(Snapshot(), _initialSnapshot, StringComparison.Ordinal);
        }

        private void ShowError(string message)
        {
            ErrorText.Text = message ?? "";
            ErrorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void OnDragMoveArea(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            try { DragMove(); }
            catch { } // 鼠标已抬起：拖拽中断，忽略
        }
    }
}
