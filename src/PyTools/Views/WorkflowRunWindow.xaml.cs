using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PyTools.Core;
using PyTools.Tray;

namespace PyTools.Views
{
    /// <summary>
    /// 工作流运行窗：置顶、可拖拽、失焦不隐藏的独立窗壳。
    /// 引擎事件（含每秒倒计时）驱动整体刷新；失败/未执行节点在暂停相位可点击；
    /// 完成后暂留 5 秒自动关闭；运行中关闭弹确认（收起后台 / 中止）。
    /// </summary>
    public partial class WorkflowRunWindow : Window
    {
        private static readonly Dictionary<string, WorkflowRunWindow> Windows =
            new Dictionary<string, WorkflowRunWindow>(StringComparer.OrdinalIgnoreCase);

        /// <summary>横幅配色种类（XAML DataTrigger 绑定）："" / failed / done。</summary>
        public static readonly DependencyProperty BannerKindProperty =
            DependencyProperty.Register("BannerKind", typeof(string), typeof(WorkflowRunWindow), new PropertyMetadata(""));

        public string BannerKind
        {
            get { return (string)GetValue(BannerKindProperty); }
            set { SetValue(BannerKindProperty, value); }
        }

        private readonly WorkflowEngine _engine;
        private readonly TrayController _tray;
        private DispatcherTimer _autoCloseTimer;
        private bool _backgrounded;          // 收起后台执行：窗隐藏、引擎继续、完成走托盘气泡
        private int _lastDoneCount;

        private Brush _accent, _accentSoft, _success, _error, _secondary, _placeholder, _rowBg, _rowBorder, _rowBorderHover, _delBg;

        public WorkflowRunWindow(WorkflowEngine engine, TrayController tray)
        {
            InitializeComponent();
            _engine = engine;
            _tray = tray;
            TitleText.Text = engine.Def.Name;

            _accent = (Brush)FindResource("Accent");
            _accentSoft = (Brush)FindResource("Accent.Soft");
            _success = (Brush)FindResource("Text.Success");
            _error = (Brush)FindResource("Text.Error");
            _secondary = (Brush)FindResource("Text.Secondary");
            _placeholder = (Brush)FindResource("Text.Placeholder");
            _rowBg = (Brush)FindResource("Bg.Input");
            _rowBorder = (Brush)FindResource("Border.Input");
            _rowBorderHover = (Brush)FindResource("Border.Hover");
            _delBg = (Brush)FindResource("Diff.Del.Bg");

            // 默认落鼠标所在屏工作区右上角（2026-11-30）：左上角与 CMD/PowerShell 默认窗口位置重叠，
            // 命令输出被运行窗挡住不便观察。WPF Left/Top 是 DIP，WorkAreaDip 已按该屏 DPI 折算。
            // 同屏已有运行实例时垂直级联，避免多窗完全重叠。
            var dipWork = ScreenLayout.WorkAreaDip(ScreenLayout.CursorScreen());
            if (!dipWork.IsEmpty)
            {
                var pos = ScreenLayout.TopRightInWork(dipWork, Width, 12, 12, 28, Windows.Count);
                Left = pos.Item1;
                Top = pos.Item2;
            }

            _engine.Changed += OnEngineChanged;
            _engine.Finished += OnEngineFinished;
            var track = (Border)ProgressFill.Parent;
            track.SizeChanged += (s, e) => UpdateProgressFill(_lastDoneCount);
            Closed += (s, e) =>
            {
                WorkflowRunner.Remove(_engine.Def.Name, _engine);
                WorkflowRunWindow.Windows.Remove(_engine.Def.Name);
            };
        }

        /// <summary>
        /// 打开（或激活已有）运行窗并启动流程。同一工作流已有运行实例时只激活、不重复起流程。
        /// </summary>
        public static void Open(WorkflowDef def, string appDir, TrayController tray)
        {
            WorkflowRunWindow existing;
            if (Windows.TryGetValue(def.Name, out existing))
            {
                existing.ShowAndActivate();
                return;
            }
            WorkflowEngine engine;
            if (!WorkflowRunner.TryGetActive(def.Name, out engine))
            {
                engine = new WorkflowEngine(def, appDir);
                WorkflowRunner.Register(def.Name, engine);
            }
            var window = new WorkflowRunWindow(engine, tray);
            Windows[def.Name] = window;
            window.ShowAndActivate();
            if (engine.Phase == WorkflowEngine.RunPhase.Idle) engine.Start();
        }

        /// <summary>托盘气泡点击：唤回后台运行的运行窗（取第一个隐藏的实例）。</summary>
        public static void RevealBackgrounded()
        {
            foreach (var window in Windows.Values)
            {
                if (!window.IsVisible)
                {
                    window.ShowAndActivate();
                    return;
                }
            }
        }

        /// <summary>是否还有运行中的实例（退出确认/诊断用）。</summary>
        public static bool HasRunning
        {
            get
            {
                foreach (var window in Windows.Values)
                    if (window._engine.Phase == WorkflowEngine.RunPhase.Running) return true;
                return false;
            }
        }

        private void ShowAndActivate()
        {
            _backgrounded = false;
            Show();
            Activate();
            Topmost = true;
        }

        // ---- 引擎事件 ----

        private void OnEngineChanged()
        {
            RefreshAll();
        }

        private void OnEngineFinished(WorkflowEngine engine)
        {
            if (_backgrounded)
            {
                if (_tray != null)
                {
                    if (engine.Phase == WorkflowEngine.RunPhase.Completed)
                        _tray.ShowBubble("工作流已完成", "「" + engine.Def.Name + "」的全部步骤已执行完毕，点击查看详情。");
                    else
                        _tray.ShowBubble("工作流失败", "「" + engine.Def.Name + "」：" + engine.LastError + "，点击查看详情。");
                }
                return;
            }
            if (engine.Phase == WorkflowEngine.RunPhase.Completed)
            {
                if (_autoCloseTimer == null)
                {
                    _autoCloseTimer = new DispatcherTimer(DispatcherPriority.Background)
                    {
                        Interval = TimeSpan.FromSeconds(5)
                    };
                    _autoCloseTimer.Tick += (s, e) => { _autoCloseTimer.Stop(); Close(); };
                }
                _autoCloseTimer.Start();
            }
        }

        // ---- 刷新 ----

        private void RefreshAll()
        {
            var phase = _engine.Phase;

            // 横幅
            string bannerKind = "", bannerText = "";
            if (phase == WorkflowEngine.RunPhase.Failed)
            {
                bannerKind = "failed";
                bannerText = "步骤 " + (_engine.FailedIndex + 1) + " 失败：" + _engine.LastError
                    + "\n点击红色节点重试（成功后恢复自动执行）；点击未执行节点单步执行（只点火该步）。";
            }
            else if (phase == WorkflowEngine.RunPhase.Completed)
            {
                bannerKind = "done";
                bannerText = _backgrounded
                    ? "流程已完成（窗口在后台）"
                    : "流程已完成，窗口将在 5s 后自动收起";
            }
            else if (phase == WorkflowEngine.RunPhase.PausedManual)
            {
                bannerKind = "";
                bannerText = "已暂停：点击未执行节点单步执行（只点火该步，之后停下）。";
            }
            BannerKind = bannerKind;
            Banner.Visibility = bannerText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            BannerText.Text = bannerText;

            // 相位角标
            PhaseChip.Text = phase == WorkflowEngine.RunPhase.Running ? "运行中"
                : phase == WorkflowEngine.RunPhase.Failed ? "已中止"
                : phase == WorkflowEngine.RunPhase.Completed ? "已完成"
                : phase == WorkflowEngine.RunPhase.PausedManual ? "已暂停"
                : "";
            PhaseChip.Foreground = phase == WorkflowEngine.RunPhase.Failed ? _error
                : phase == WorkflowEngine.RunPhase.Completed ? _success
                : _secondary;

            // 步骤行
            var manual = phase == WorkflowEngine.RunPhase.Failed || phase == WorkflowEngine.RunPhase.PausedManual;
            var rows = new List<StepRow>();
            for (var i = 0; i < _engine.Def.Steps.Count; i++)
            {
                rows.Add(BuildRow(i, manual));
            }
            StepsList.ItemsSource = rows;

            // 进度
            var done = rows.Count(r => r.State == WorkflowEngine.StepStatus.Done);
            _lastDoneCount = done;
            ProgressText.Text = "步骤 " + Math.Min(done + 1, _engine.Def.Steps.Count) + " / " + _engine.Def.Steps.Count
                + "（已完成 " + done + "）";
            CountdownText.Text = (phase == WorkflowEngine.RunPhase.Running && _engine.Countdown > 0)
                ? "倒计时 " + _engine.Countdown + "s" : "";
            UpdateProgressFill(done);
        }

        private void UpdateProgressFill(int done)
        {
            var track = ProgressFill.Parent as Border;
            if (track == null || track.ActualWidth <= 0) return;
            var pct = _engine.Def.Steps.Count == 0 ? 0.0 : (double)done / _engine.Def.Steps.Count;
            ProgressFill.Width = Math.Max(0, track.ActualWidth * pct);
            if (_engine.Phase == WorkflowEngine.RunPhase.Completed) ProgressFill.Width = track.ActualWidth;
        }

        private StepRow BuildRow(int index, bool manual)
        {
            var status = _engine.Status[index];
            var step = _engine.Def.Steps[index];
            var row = new StepRow { Index = index, State = status, Summary = (index + 1) + " · " + step.Summary() };

            if (status == WorkflowEngine.StepStatus.Done)
            {
                row.Mark = "✓"; row.MarkColor = _success;
                row.RowBackground = _rowBg; row.RowBorder = _rowBorder;
                row.StatusText = "已完成"; row.StatusColor = _success;
                row.Detail = ""; row.RowCursor = Cursors.Arrow;
            }
            else if (status == WorkflowEngine.StepStatus.Running)
            {
                row.Mark = "⟳"; row.MarkColor = _accent;
                row.RowBackground = _accentSoft; row.RowBorder = _accent;
                row.StatusText = "运行中"; row.StatusColor = _accent;
                row.Detail = _engine.Countdown > 0
                    ? "已点火，" + _engine.Countdown + "s 后执行下一步"
                    : "已点火";
                row.RowCursor = Cursors.Arrow;
            }
            else if (status == WorkflowEngine.StepStatus.Failed)
            {
                row.Mark = "✕"; row.MarkColor = _error;
                row.RowBackground = _delBg; row.RowBorder = _error;
                row.StatusText = "失败"; row.StatusColor = _error;
                row.Detail = manual ? "点击重试本步" : "";
                row.RowCursor = manual ? Cursors.Hand : Cursors.Arrow;
            }
            else // Pending
            {
                row.Mark = "○"; row.MarkColor = _placeholder;
                row.RowBackground = _rowBg;
                row.RowBorder = manual ? _rowBorderHover : _rowBorder;
                row.StatusText = manual ? "未执行" : "等待";
                row.StatusColor = _secondary;
                row.Detail = manual ? "点击单步执行" : "";
                row.RowCursor = manual ? Cursors.Hand : Cursors.Arrow;
            }
            row.DetailVisible = row.Detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            return row;
        }
        // ---- 交互 ----

        private void OnStepClick(object sender, MouseButtonEventArgs e)
        {
            var border = sender as Border;
            if (border == null) return;
            var row = border.DataContext as StepRow;
            if (row == null) return;
            var phase = _engine.Phase;
            if (phase == WorkflowEngine.RunPhase.Running || phase == WorkflowEngine.RunPhase.Completed) return;

            if (row.State == WorkflowEngine.StepStatus.Failed)
            {
                _engine.RetryStep(row.Index); // 成功后恢复自动
            }
            else if (row.State == WorkflowEngine.StepStatus.Pending)
            {
                _engine.StepSingle(row.Index); // 只点火该步，之后停下
            }
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            RequestClose();
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                RequestClose();
            }
        }

        private void OnDragMoveArea(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { } // 双击等场景可能抛异常，忽略
            }
        }

        private void RequestClose()
        {
            if (_engine.Phase == WorkflowEngine.RunPhase.Running)
            {
                var result = MessageBox.Show(
                    this,
                    "工作流「" + _engine.Def.Name + "」正在运行。\n\n" +
                    "是 —— 收起窗口并后台继续执行（完成/失败时托盘气泡报告）\n" +
                    "否 —— 中止流程并关闭窗口",
                    "工作流运行中",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question,
                    MessageBoxResult.Yes);
                if (result == MessageBoxResult.Yes)
                {
                    _backgrounded = true;
                    Hide();
                    return;
                }
                if (result == MessageBoxResult.No)
                {
                    _engine.Abort();
                    Close();
                    return;
                }
                return; // Esc/关闭对话框 = 取消
            }
            Close();
        }

        /// <summary>步骤行展示模型（每次刷新重建）。绑定成员必须是属性——WPF 绑定不认字段。</summary>
        public sealed class StepRow
        {
            public int Index;
            public WorkflowEngine.StepStatus State;
            public string Summary { get; set; }
            public string Mark { get; set; }
            public Brush MarkColor { get; set; }
            public Brush RowBackground { get; set; }
            public Brush RowBorder { get; set; }
            public Brush StatusColor { get; set; }
            public string StatusText { get; set; }
            public string Detail { get; set; }
            public Visibility DetailVisible { get; set; }
            public Cursor RowCursor { get; set; }
        }
    }
}
