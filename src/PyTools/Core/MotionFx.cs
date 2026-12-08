using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PyTools.Core
{
    /// <summary>
    /// 动效执行层（2026-12-02 界面动效优化，见 docs/active-task.md）：令牌读取 + 淡入 / 平移 + 列表行悬停与选中淡入。
    ///
    /// 三条纪律：
    /// ① 动效一律走 Themes/Theme.xaml 令牌，**取到 0 一律直切**（简洁模式把令牌覆盖为 0，走的正是这条路径）；
    /// ② 位移/缩放类（Motion.MoveMs / Motion.PopMs）在系统关闭「显示动画」时归零，纯淡入类保留
    ///    ——对应规范 §5「去掉移动与缩放，只保留约 150ms 淡变」；
    /// ③ 只动 Opacity / RenderTransform，不动会触发重新布局的属性（Width / Height / Margin）。
    /// </summary>
    internal static class MotionFx
    {
        /// <summary>调试/探针开关（--reduce-motion）：强制按「系统关闭动画」处理，免改系统设置即可验收。</summary>
        public static bool ForceReduceMotion;

        /// <summary>系统是否关闭了动画效果（Windows「显示动画」开关）。每次读取，用户改系统设置后无需重启。</summary>
        public static bool ReduceMotion
        {
            get
            {
                if (ForceReduceMotion) return true;
                try { return !SystemParameters.ClientAreaAnimation; }
                catch { return false; }
            }
        }

        /// <summary>纯淡入类令牌（毫秒）。缺令牌返回 0 = 直切。</summary>
        public static double Ms(string key)
        {
            var res = Application.Current != null ? Application.Current.Resources : null;
            if (res == null) return 0;
            var value = res[key];
            return value is double ? (double)value : 0;
        }

        /// <summary>位移/缩放类令牌（毫秒）：Reduce Motion 下一律归零。</summary>
        public static double MoveMs(string key)
        {
            return ReduceMotion ? 0 : Ms(key);
        }

        /// <summary>统一缓动（Theme.xaml 的 Motion.Ease）。取不到时回落三次缓出。</summary>
        public static IEasingFunction Ease
        {
            get
            {
                var res = Application.Current != null ? Application.Current.Resources : null;
                var ease = res != null ? res["Motion.Ease"] as IEasingFunction : null;
                return ease != null ? ease : new CubicEase { EasingMode = EasingMode.EaseOut };
            }
        }

        /// <summary>对称缓动（Theme.xaml 的 Motion.EaseSym，EaseInOut）。窗口几何补间专用：
        /// 快起慢收的曲线会让「顶边上移」在头 1/4 时间就走完大半，看起来像先整体上移再向下长；
        /// 对称曲线两头慢中间快，四面展开的观感才均衡。</summary>
        public static IEasingFunction SymEase
        {
            get
            {
                var res = Application.Current != null ? Application.Current.Resources : null;
                var ease = res != null ? res["Motion.EaseSym"] as IEasingFunction : null;
                return ease != null ? ease : new CubicEase { EasingMode = EasingMode.EaseInOut };
            }
        }

        /// <summary>透明度补间。ms≤0 直切。
        /// 完成时撤掉动画并落成基值——HoldEnd 的动画会一直压着 Opacity，下一次「先设 0 再淡入」会设不进去。
        /// <para>
        /// ⚠ **必须先读当前有效值再撤动画**（2026-12-03 修）：动画期间 `Opacity` 包装属性返回的是动画当前值，
        /// 一旦 `BeginAnimation(null)` 就立刻跳回基值（0）。早先无条件先撤再补间，等于每次调用都「瞬间归零再淡入」——
        /// 悬停块在行间移动时反复调它，看到的就是「高亮消失一下再出现」的闪烁。现在从当前值起跑，中途打断也不跳。
        /// </para></summary>
        public static void Fade(UIElement target, double to, double ms)
        {
            if (target == null) return;
            var from = target.Opacity;           // 含动画的有效值
            target.BeginAnimation(UIElement.OpacityProperty, null);
            target.Opacity = from;               // 把当前位置落成基值，撤动画瞬间不回跳
            if (ms <= 0)
            {
                target.Opacity = to;
                return;
            }
            var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = Ease };
            anim.Completed += delegate
            {
                target.BeginAnimation(UIElement.OpacityProperty, null);
                target.Opacity = to;
            };
            target.BeginAnimation(UIElement.OpacityProperty, anim);
        }

        /// <summary>纵向平移补间（RenderTransform，不触发重新布局）：显式给起点，重复调用可中断重播。ms≤0 直切。</summary>
        public static void SlideY(UIElement target, double fromY, double toY, double ms)
        {
            SlideXY(target, 0, fromY, 0, toY, ms);
        }

        /// <summary>二维平移补间（RenderTransform）：显式给起点，重复调用可中断重播。ms≤0 直切。
        /// <para>
        /// ⚠ **不用 `DoubleAnimation`，改成按渲染帧自己推进**（2026-12-03 逐帧取证）：
        /// 窗口几何补间期间（进组 / 退组同时要改窗口高度），窗口边缘是 60fps（12 步 / 17ms），
        /// 而 WPF 动画时钟只按约 37fps 推进（位移 7 步 / 27ms）——同一个转场里两个速度，
        /// 观感就是「内容在抖，没有上一次顺」。更糟的是 SetWindowPos 自激时（3~4ms 一次整窗重合成）
        /// 动画时钟会被彻底饿死，位移**冻结在起点 190ms 后一帧跳到终点**。
        /// 自己按 Stopwatch 算进度、直接写 RenderTransform，就与渲染帧同步、也不受动画时钟影响。
        /// </para></summary>
        public static void SlideXY(UIElement target, double fromX, double fromY, double toX, double toY, double ms)
        {
            var fe = target as FrameworkElement;
            if (fe == null) return;
            var translate = fe.RenderTransform as TranslateTransform;
            if (translate == null || translate.IsFrozen)
            {
                translate = new TranslateTransform();
                fe.RenderTransform = translate;
            }
            StopSlide(fe); // 同一目标上一段没走完的推进作废
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.X = fromX;
            translate.Y = fromY;
            if (ms <= 0)
            {
                translate.X = toX;
                translate.Y = toY;
                return;
            }
            var job = new SlideJob
            {
                Host = fe,
                Tg = translate,
                FromX = fromX,
                FromY = fromY,
                ToX = toX,
                ToY = toY,
                Ms = ms,
                Ease = Ease
            };
            job.Frame = delegate { StepSlide(job); };
            // 两条驱动取先到者：渲染帧（正常路径）+ 16ms 定时器（窗口不可见时 Rendering 会停，
            // 只靠它会把位移永远停在半路——下次呼出就带着偏移出现）。
            System.Windows.Media.CompositionTarget.Rendering += job.Frame;
            job.Timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            job.Timer.Tick += job.Frame;
            job.Timer.Start();
            SlideJobs[fe] = job;
        }

        /// <summary>取消目标上未完成的平移推进（不写终值，保持当前位移）。</summary>
        public static void StopSlide(UIElement target)
        {
            var fe = target as FrameworkElement;
            if (fe == null) return;
            SlideJob job;
            if (!SlideJobs.TryGetValue(fe, out job)) return;
            SlideJobs.Remove(fe);
            job.Stop();
        }

        private sealed class SlideJob
        {
            public FrameworkElement Host;
            public TranslateTransform Tg;
            public double FromX, FromY, ToX, ToY, Ms;
            public IEasingFunction Ease;
            public System.Diagnostics.Stopwatch Clock;
            public EventHandler Frame;
            public System.Windows.Threading.DispatcherTimer Timer;

            public void Stop()
            {
                if (Frame != null) System.Windows.Media.CompositionTarget.Rendering -= Frame;
                if (Timer != null) { Timer.Stop(); Timer.Tick -= Frame; Timer = null; }
                Frame = null;
            }
        }

        private static readonly Dictionary<FrameworkElement, SlideJob> SlideJobs =
            new Dictionary<FrameworkElement, SlideJob>();

        private static void StepSlide(SlideJob job)
        {
            // 首帧才起表：切层这一刻 UI 线程还要做布局 / 冻结 / 起几何补间（实测 40~55ms），
            // 提前起表的话这段空转会被算进动画时长——第一帧内容已经走到中途，看起来就是「跳一下再走」。
            if (job.Clock == null)
            {
                job.Clock = System.Diagnostics.Stopwatch.StartNew();
                job.Tg.X = job.FromX;
                job.Tg.Y = job.FromY;
                return;
            }
            var p = job.Clock.Elapsed.TotalMilliseconds / job.Ms;
            if (p > 1) p = 1;
            var k = job.Ease != null ? job.Ease.Ease(p) : p;
            job.Tg.X = job.FromX + (job.ToX - job.FromX) * k;
            job.Tg.Y = job.FromY + (job.ToY - job.FromY) * k;
            if (p < 1) return;
            SlideJob live;
            if (SlideJobs.TryGetValue(job.Host, out live) && ReferenceEquals(live, job)) SlideJobs.Remove(job.Host);
            job.Stop();
            job.Tg.X = job.ToX; // 收尾落终值（中途被打断时下面的调用会重新接管）
            job.Tg.Y = job.ToY;
        }

        /// <summary>透明度补间，结束后回调（用于「先淡出、再真正隐藏」）。ms≤0 直切并立即回调。</summary>
        public static void FadeThen(UIElement target, double to, double ms, Action onDone)
        {
            if (target == null) { if (onDone != null) onDone(); return; }
            if (ms <= 0)
            {
                target.BeginAnimation(UIElement.OpacityProperty, null);
                target.Opacity = to;
                if (onDone != null) onDone();
                return;
            }
            var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = Ease };
            anim.Completed += delegate
            {
                target.BeginAnimation(UIElement.OpacityProperty, null); // 撤掉 HoldEnd，基值落成终值
                target.Opacity = to;
                if (onDone != null) onDone();
            };
            target.BeginAnimation(UIElement.OpacityProperty, anim);
        }

        // ================= 通用数值补间（自帧推进） =================

        /// <summary>
        /// 单个 double 值的补间，由调用方决定往哪儿写（高度 / 边距 / 自定义几何）。
        /// <para>
        /// 🔴 **凡是要改窗口尺寸的补间都必须走这里，不要用 `DoubleAnimation`**（2026-12-03 第六轮真根因）：
        /// 动画每帧改动内容高度 → 窗口 `SizeToContent` 跟着重排 → 每帧一次整窗重合成 →
        /// `CompositionTarget.Rendering` 自激成 3~4ms 一次的风暴，WPF 动画时钟被饿死，
        /// `DoubleAnimation` 会冻在起点、最后一帧直接跳到终点。这里按 Stopwatch 自己推进，
        /// 与渲染帧同步，16ms 定时器兜底（窗口不可见时 `Rendering` 会停）。
        /// </para>
        /// <para>host 是去重键：同一 host 上没走完的推进会被这次顶掉（不写旧终值，避免互相打架）。</para>
        /// </summary>
        internal static void Drive(object host, double from, double to, double ms, Action<double> apply, Action onDone = null)
        {
            if (host == null || apply == null) return;
            StopDrive(host);
            if (ms <= 0)
            {
                apply(to);
                if (onDone != null) onDone();
                return;
            }
            var job = new DriveJob
            {
                Host = host,
                From = from,
                To = to,
                Ms = ms,
                Apply = apply,
                Done = onDone,
                Ease = SymEase      // 高度/位移类：两头慢中间快，与窗口四面展开的观感一致
            };
            job.Frame = delegate { StepDrive(job); };
            System.Windows.Media.CompositionTarget.Rendering += job.Frame;
            job.Timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            job.Timer.Tick += job.Frame;
            job.Timer.Start();
            DriveJobs[host] = job;
        }

        /// <summary>取消 host 上未完成的数值补间（保持当前值，不写终值）。</summary>
        internal static void StopDrive(object host)
        {
            if (host == null) return;
            DriveJob job;
            if (!DriveJobs.TryGetValue(host, out job)) return;
            DriveJobs.Remove(host);
            job.Stop();
        }

        private sealed class DriveJob
        {
            public object Host;
            public double From, To, Ms;
            public Action<double> Apply;
            public Action Done;
            public IEasingFunction Ease;
            public System.Diagnostics.Stopwatch Clock;
            public EventHandler Frame;
            public System.Windows.Threading.DispatcherTimer Timer;

            public void Stop()
            {
                if (Frame != null) System.Windows.Media.CompositionTarget.Rendering -= Frame;
                if (Timer != null) { Timer.Stop(); Timer.Tick -= Frame; Timer = null; }
                Frame = null;
            }
        }

        private static readonly Dictionary<object, DriveJob> DriveJobs = new Dictionary<object, DriveJob>();

        private static void StepDrive(DriveJob job)
        {
            // 已被顶掉 / 取消的补间可能还留着一帧排队回调（`Stop` 之后才轮到 Timer.Tick 出队）→
            // 这一帧必须丢掉：否则会在新补间已经跑到更远处时把旧值写回去。实测表现为窗口高度
            // 回退一帧（`cy=1097 → 1059 → 1099`），屏幕上看就是补间中间抖一下（2026-12-08）。
            DriveJob liveNow;
            if (job.Host == null || !DriveJobs.TryGetValue(job.Host, out liveNow) || !ReferenceEquals(liveNow, job))
                return;

            // 首帧才起表：调用这一刻 UI 线程往往还要做布局（改完条目数立刻测量），
            // 提前起表会把这段空转算进时长，第一帧就已经走到中途。
            if (job.Clock == null)
            {
                job.Clock = System.Diagnostics.Stopwatch.StartNew();
                job.Apply(job.From);
                return;
            }
            var p = job.Clock.Elapsed.TotalMilliseconds / job.Ms;
            if (p > 1) p = 1;
            var k = job.Ease != null ? job.Ease.Ease(p) : p;
            job.Apply(job.From + (job.To - job.From) * k);
            if (p < 1) return;
            DriveJob live;
            if (DriveJobs.TryGetValue(job.Host, out live) && ReferenceEquals(live, job)) DriveJobs.Remove(job.Host);
            job.Stop();
            job.Apply(job.To);
            if (job.Done != null) job.Done();
        }

        // ================= 列表行：悬停 / 选中淡入（附加行为） =================
        //
        // 用法：在 ListBox.ItemContainerStyle 里加一行 <Setter Property="core:MotionFx.RowFade" Value="True"/>，
        //      模板内放两个覆盖层 Border（PART_HoverFx / PART_SelFx，Opacity=0、IsHitTestVisible=False），
        //      选中层必须排在悬停层之后（Z 序在上）——两者同时为 1 时露出的是选中色。
        //
        // 为什么不用 XAML 触发器做：Storyboard 的 Duration 没法绑令牌（Duration 不是 double），
        // 硬写时长会绕过「简洁模式 = 直切」。这里读令牌、按状态补间，令牌为 0 即直切。

        public static readonly DependencyProperty RowFadeProperty = DependencyProperty.RegisterAttached(
            "RowFade", typeof(bool), typeof(MotionFx), new PropertyMetadata(false, OnRowFadeChanged));

        public static void SetRowFade(DependencyObject element, bool value) { element.SetValue(RowFadeProperty, value); }
        public static bool GetRowFade(DependencyObject element) { return (bool)element.GetValue(RowFadeProperty); }

        /// <summary>列表挂了 HoverSlider（悬停块跨行滑移）时置 True：行自己不再做悬停淡入，
        /// 否则「滑移块 + 行底色」两层叠加，颜色变深还会抖。选中淡入不受影响。</summary>
        /// <remarks>
        /// ⚠ 判定必须在**事件发生时**读，不能在 AttachRow 时读：ItemContainerStyle 的 Setter 按声明序
        /// 应用，RowFade 先于 SuppressHoverRow 落地，那时读到的还是 false → 行自己的悬停淡入照样挂上，
        /// 与滑移块两层叠加，正是验收反馈里「行间移动像闪烁」的根因（2026-12-02 第三轮）。
        /// 属性后置为 true 时再把已经亮着的悬停层瞬时灭掉。
        /// </remarks>
        public static readonly DependencyProperty SuppressHoverRowProperty = DependencyProperty.RegisterAttached(
            "SuppressHoverRow", typeof(bool), typeof(MotionFx), new PropertyMetadata(false, OnSuppressHoverChanged));

        public static void SetSuppressHoverRow(DependencyObject element, bool value) { element.SetValue(SuppressHoverRowProperty, value); }
        public static bool GetSuppressHoverRow(DependencyObject element) { return (bool)element.GetValue(SuppressHoverRowProperty); }

        private sealed class RowHooks
        {
            public MouseEventHandler Enter;
            public MouseEventHandler Leave;
            public RoutedEventHandler Selected;
            public RoutedEventHandler Unselected;
            public RoutedEventHandler Loaded;
        }

        private static readonly DependencyProperty RowHooksProperty = DependencyProperty.RegisterAttached(
            "RowHooks", typeof(RowHooks), typeof(MotionFx), new PropertyMetadata(null));

        private static void OnRowFadeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var item = d as ListBoxItem;
            if (item == null) return;
            if ((bool)e.NewValue) AttachRow(item);
            else DetachRow(item);
        }

        /// <summary>后置打开「行不做悬停淡入」：把可能已经亮着的悬停层瞬时灭掉。</summary>
        private static void OnSuppressHoverChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (!(bool)e.NewValue) return;
            var item = d as ListBoxItem;
            if (item != null) SetLayer(item, HoverLayer, false, 0);
        }

        private static void AttachRow(ListBoxItem item)
        {
            if (item.GetValue(RowHooksProperty) != null) return;
            var hooks = new RowHooks();
            // 悬停淡入的开关在**事件发生时**判定（见 SuppressHoverRowProperty 的备注）
            hooks.Enter = delegate { if (!GetSuppressHoverRow(item)) SetLayer(item, HoverLayer, true, Ms("Motion.HoverMs")); };
            hooks.Leave = delegate { if (!GetSuppressHoverRow(item)) SetLayer(item, HoverLayer, false, Ms("Motion.HoverMs")); };
            item.MouseEnter += hooks.Enter;
            item.MouseLeave += hooks.Leave;
            hooks.Selected = delegate { SetLayer(item, SelectedLayer, true, Ms("Motion.SelectMs")); };
            hooks.Unselected = delegate { SetLayer(item, SelectedLayer, false, Ms("Motion.SelectMs")); };
            // 容器生成 / 虚拟化回收复用：按当前真实状态瞬时落位，避免残留上一行的动画值
            hooks.Loaded = delegate { SyncRow(item); };
            item.AddHandler(ListBoxItem.SelectedEvent, hooks.Selected);
            item.AddHandler(ListBoxItem.UnselectedEvent, hooks.Unselected);
            item.Loaded += hooks.Loaded;
            item.SetValue(RowHooksProperty, hooks);
        }

        private static void DetachRow(ListBoxItem item)
        {
            var hooks = item.GetValue(RowHooksProperty) as RowHooks;
            if (hooks == null) return;
            if (hooks.Enter != null) item.MouseEnter -= hooks.Enter;
            if (hooks.Leave != null) item.MouseLeave -= hooks.Leave;
            item.RemoveHandler(ListBoxItem.SelectedEvent, hooks.Selected);
            item.RemoveHandler(ListBoxItem.UnselectedEvent, hooks.Unselected);
            item.Loaded -= hooks.Loaded;
            item.ClearValue(RowHooksProperty);
        }

        private const string HoverLayer = "PART_HoverFx";
        private const string SelectedLayer = "PART_SelFx";

        private static void SyncRow(ListBoxItem item)
        {
            if (!GetSuppressHoverRow(item)) SetLayer(item, HoverLayer, item.IsMouseOver, 0);
            SetLayer(item, SelectedLayer, item.IsSelected, 0);
        }

        private static void SetLayer(ListBoxItem item, string layerName, bool on, double ms)
        {
            var layer = FindLayer(item, layerName);
            if (layer != null)
            {
                Fade(layer, on ? 1 : 0, ms);
                return;
            }
            // 兜底：模板里没有淡入层时直接改底框底色，保持原有的交互反馈（不至于「悬停没反应」）
            var bd = FindLayer(item, "Bd");
            if (bd == null) return;
            bd.Background = on ? TokenBrush(layerName == HoverLayer ? "Bg.ItemHover" : "Bg.ItemSelected") : Brushes.Transparent;
        }

        private static Brush TokenBrush(string key)
        {
            var res = Application.Current != null ? Application.Current.Resources : null;
            return res != null ? res[key] as Brush : null;
        }

        private static Border FindLayer(ListBoxItem item, string name)
        {
            item.ApplyTemplate();
            return item.Template != null ? item.Template.FindName(name, item) as Border : null;
        }
    }
}
