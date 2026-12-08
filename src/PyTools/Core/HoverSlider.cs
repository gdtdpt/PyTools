using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PyTools.Core
{
    /// <summary>
    /// 列表悬停滑移块（2026-12-02 用户验收反馈：逐行淡入淡出在行间移动时像闪烁）。
    ///
    /// 做法：列表上方叠一块圆角底色（XAML 里的 Canvas + Border，IsHitTestVisible=False），
    /// 鼠标移到哪一行就把它滑到哪一行，行与行之间只动位置、不重新淡入淡出。
    ///
    /// 三条实现约定：
    /// ① 只动 Canvas.Top / Height（Canvas 是浮层，改尺寸不影响列表自身布局）；
    /// ② 行自己的悬停层必须关掉（ItemContainerStyle 里 MotionFx.SuppressHoverRow=True），
    ///    否则两层底色叠加，颜色变深还会抖；
    /// ③ **不因「鼠标停在选中行」而隐藏**：块在 ListBox 之下、行的选中底色是不透明的，
    ///    选中行自己就把块盖住了。早先那版在这里 Hide/Place 反复切，跨过选中行必闪一下
    ///    （2026-12-02 第三轮验收反馈的第二个闪烁源）。
    /// </summary>
    internal sealed class HoverSlider
    {
        private readonly ListBox _list;
        private readonly FrameworkElement _block;
        private int _index = -1;
        private bool _shown;

        private HoverSlider(ListBox list, FrameworkElement block)
        {
            _list = list;
            _block = block;
            _block.Visibility = Visibility.Collapsed;
            _block.Opacity = 0;
            _list.MouseMove += OnMouseMove;
            _list.MouseLeave += OnMouseLeave;
            _list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrollChanged));
            _list.ItemContainerGenerator.StatusChanged += OnGeneratorStatusChanged;
        }

        public static HoverSlider Attach(ListBox list, FrameworkElement block)
        {
            if (list == null || block == null) return null;
            return new HoverSlider(list, block);
        }

        /// <summary>清空（换清单 / 收起列表时调用）：块立刻消失，别停在旧位置盖住新内容。</summary>
        public void Reset()
        {
            _index = -1;
            _shown = false;
            if (_block == null) return;
            _block.BeginAnimation(UIElement.OpacityProperty, null);
            _block.BeginAnimation(Canvas.TopProperty, null);
            _block.BeginAnimation(FrameworkElement.HeightProperty, null);
            _block.Opacity = 0;
            _block.Visibility = Visibility.Collapsed;
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            var src = e.OriginalSource as DependencyObject;
            if (src == null) return; // 命不中可视元素（滚动条/空白）：保持原位
            var item = ItemsControl.ContainerFromElement(_list, src) as ListBoxItem;
            // 拿不到行 = 鼠标落在行间空隙 / 列表内边距 / 滚动条上。
            // 这里**绝不能 Hide**：行→空隙→下一行 的移动会变成「淡出再淡入」，正是用户说的
            // 「鼠标在两项之间来回移动时高亮消失再显示」（2026-12-03 第三次反馈）。保持原位即可。
            if (item == null) return;
            var index = _list.ItemContainerGenerator.IndexFromContainer(item);
            if (index < 0) return;
            if (index == _index) return; // 同一行内移动：不做任何事，避免每像素都重算
            _index = index;
            Place(item, true);
        }

        private void OnMouseLeave(object sender, MouseEventArgs e)
        {
            _index = -1;
            Hide();
        }

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (!_shown || _index < 0) return;
            var item = ContainerAt(_index);
            if (item == null) { Hide(); return; }
            var rect = RectOf(item);
            if (rect.Bottom <= 0 || rect.Top >= _list.ActualHeight) { Hide(); return; } // 滚出可视区
            Place(item, false); // 滚动跟手：直设，不做补间（否则块会滞后于内容）
        }

        /// <summary>
        /// 容器重建完成：鼠标没动也要把块挪到鼠标当前所在行。
        /// <para>
        /// 🔴 这个回调是在**布局过程中**触发的（`VirtualizingStackPanel.MeasureOverrideImpl` →
        /// `ItemContainerGenerator.BatchGenerator.Dispose` → `SetStatus(ContainersGenerated)`），
        /// 所以：① `InputHitTest` 在布局中途可能返回 null（鼠标落在列表空白/空隙/滚动条上就会），
        /// 早先直接把 null 丢给 `ContainerFromElement` → `ArgumentNullException` 从 `MeasureOverride` 里抛出，
        /// 就是用户报的「非首次呼出后进列表有机率崩溃」（dev5 期间 4 次全部命中此处）；
        /// ② 补间/显隐动画要在布局结束后再起，不在测量期间改子元素几何。
        /// </para>
        /// </summary>
        private void OnGeneratorStatusChanged(object sender, EventArgs e)
        {
            if (_list.ItemContainerGenerator.Status != GeneratorStatus.ContainersGenerated) return;
            if (!_list.IsMouseOver) { Hide(); return; }
            var list = _list;
            list.Dispatcher.BeginInvoke(new Action(delegate
            {
                // 一拍的等待期里数据可能又换了一轮：状态和命中都要重新确认
                if (list.ItemContainerGenerator.Status != GeneratorStatus.ContainersGenerated) return;
                if (!list.IsMouseOver) { Hide(); return; }
                var hit = list.InputHitTest(Mouse.GetPosition(list)) as DependencyObject;
                if (hit == null) { Hide(); return; } // 鼠标不在任何行上（列表空白区）
                var item = ItemsControl.ContainerFromElement(list, hit) as ListBoxItem;
                if (item == null) { Hide(); return; }
                var index = list.ItemContainerGenerator.IndexFromContainer(item);
                if (index < 0) { Hide(); return; }
                _index = index;
                Place(item, false);
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private ListBoxItem ContainerAt(int index)
        {
            if (index < 0 || index >= _list.Items.Count) return null;
            return _list.ItemContainerGenerator.ContainerFromIndex(index) as ListBoxItem;
        }

        /// <summary>行底色的实际矩形（模板里的 Bd；没有就退回落容器矩形）。</summary>
        private Rect RectOf(ListBoxItem item)
        {
            var bd = item.Template != null ? item.Template.FindName("Bd", item) as FrameworkElement : null;
            var fe = bd != null && bd.ActualWidth > 0 ? (FrameworkElement)bd : item;
            var p = fe.TranslatePoint(new Point(0, 0), _list);
            return new Rect(p.X, p.Y, Math.Max(0, fe.ActualWidth), Math.Max(0, fe.ActualHeight));
        }

        private void Place(ListBoxItem item, bool animate)
        {
            var rect = RectOf(item);
            if (rect.Width <= 0 || rect.Height <= 0) { Hide(); return; }
            Canvas.SetLeft(_block, rect.X);
            _block.Width = rect.Width;

            var fadeMs = MotionFx.Ms("Motion.HoverMs");
            if (!_shown)
            {
                // 首次出现（或从淡出途中回来）：直接落位再淡入，别从上一行的位置飞过来。
                // MotionFx.Fade 现在从当前有效值起跑，所以「淡出到一半又被移进来」也是平滑回升。
                _block.BeginAnimation(Canvas.TopProperty, null);
                _block.BeginAnimation(FrameworkElement.HeightProperty, null);
                Canvas.SetTop(_block, rect.Y);
                _block.Height = rect.Height;
                _block.Visibility = Visibility.Visible;
                MotionFx.Fade(_block, 1, fadeMs);
                _shown = true;
                return;
            }

            // 已显示：**只移动位置，不碰透明度**。
            // 早先每次移动都调 Fade(1)，而 Fade 又会先撤动画把 Opacity 打回基值 0 →
            // 每跨过一行就重新淡入一次，看到的就是闪烁（2026-12-03 修）。
            var moveMs = MotionFx.MoveMs("Motion.HoverMs"); // 位移类：Reduce Motion 下归零 = 直切
            if (!animate || moveMs <= 0)
            {
                _block.BeginAnimation(Canvas.TopProperty, null);
                _block.BeginAnimation(FrameworkElement.HeightProperty, null);
                Canvas.SetTop(_block, rect.Y);
                _block.Height = rect.Height;
                return;
            }
            var fromTop = Canvas.GetTop(_block);
            var fromHeight = _block.Height;
            if (double.IsNaN(fromTop)) fromTop = rect.Y;
            if (double.IsNaN(fromHeight)) fromHeight = rect.Height;
            if (Math.Abs(fromTop - rect.Y) < 0.5 && Math.Abs(fromHeight - rect.Height) < 0.5) return;
            var duration = TimeSpan.FromMilliseconds(moveMs);
            var ease = MotionFx.Ease;
            _block.BeginAnimation(Canvas.TopProperty,
                new DoubleAnimation(fromTop, rect.Y, duration) { EasingFunction = ease });
            _block.BeginAnimation(FrameworkElement.HeightProperty,
                new DoubleAnimation(fromHeight, rect.Height, duration) { EasingFunction = ease });
        }

        private void Hide()
        {
            if (!_shown) return;
            _shown = false;
            _index = -1;
            MotionFx.Fade(_block, 0, MotionFx.Ms("Motion.HoverMs"));
        }
    }
}
