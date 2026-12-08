using System;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace PyTools.Core
{
    /// <summary>
    /// 输入法预输入（组字）监视器。
    ///
    /// 问题：中文输入法组字时，TextBox 的 Text 会被**逐键替换**成编码字母（"n"→"ni"→"nih"…），
    /// TextChanged 照常触发。视图若按它过滤，就会拿编码去匹配、列表跟着一路乱跳；
    /// 用户期望「预输入状态不响应，上屏后一次性刷新」。v1（Electron）侧是 composition 期间
    /// 忽略 input 事件的同款适配，v2 迁移时漏掉了。
    ///
    /// 判定通道只有一条：**WPF 的文本合成事件**（2026-12-07 两轮实证）。
    ///
    ///   TextInputStart  → 合成开始（普通打字每个字符也是一次合成，同样会发）
    ///   TextInputUpdate → 组字更新（**只有走 composition 的输入法才发**，内容在 CompositionText）
    ///   TextInput       → 合成完成（上屏 / 取消）
    ///
    /// 注意别用 WM_IME_*：实测给窗口 AddHook 收 WM_IME_STARTCOMPOSITION 收不到
    /// （同一个钩子收自定义 WM_APP 消息正常），WPF 在用户钩子之前就把 IME 消息消化了。
    ///
    /// 已知边界：**不建 composition 的输入法识别不了**。用户自装的「亨利五笔」把每个编码字母
    /// 直接写进文档，WPF 侧只看到「每键一次 start + input、CompositionText 为空」，与普通英文
    /// 打字逐字节相同 —— 宿主没有任何可靠信号可以区分。曾试过按「中文模式 + 追加 ASCII 字母 +
    /// 停手 320ms」猜编码态，代价是**所有输入都延迟、列表在停手后还在弹跳**（2026-12-07 用户
    /// 实测否决）。这类输入法属于实现不规范（编码期间应维持 ITfComposition），由输入法侧修正；
    /// 宿主侧不做时间猜测。
    /// </summary>
    internal sealed class ImeGuard
    {
        /// <summary>自愈上限：起之后这么久还没等到「止」就当止信号丢了（宁可多刷一次，不能永久停摆）。</summary>
        private const int WatchdogMs = 2500;

        private readonly TextBox _box;
        private DispatcherTimer _watchdog;
        private int _stage;             // 合成序号：Preview 侧拿到的「止」要延后一拍执行，期间若又起了新合成则作废

        /// <summary>组字中（收到过合成事件）：视图在此期间不得按 TextBox 文本刷新结果。</summary>
        public bool IsComposing { get; private set; }

        /// <summary>一次合成结束（上屏 / 取消 / 失焦），可以按 TextBox 当前文本刷新一次。</summary>
        public event Action Ended;

        private ImeGuard(TextBox box)
        {
            _box = box;
        }

        public static ImeGuard Attach(TextBox box)
        {
            var guard = new ImeGuard(box);
            // Preview 侧挂：抢在 TextBox 把合成文本写进文档（触发 TextChanged）之前拿到状态。
            TextCompositionManager.AddPreviewTextInputStartHandler(box, guard.OnPreviewTextInputStart);
            TextCompositionManager.AddPreviewTextInputUpdateHandler(box, guard.OnPreviewTextInputUpdate);
            TextCompositionManager.AddPreviewTextInputHandler(box, guard.OnPreviewTextInput);
            box.LostKeyboardFocus += guard.OnLostKeyboardFocus;
            return guard;
        }

        /// <summary>呼出重置 / 切走视图：丢掉可能残留的挂起状态（视图自己会清它的 pending 标志）。</summary>
        public void Reset()
        {
            IsComposing = false;
            StopWatchdog();
        }

        private void OnPreviewTextInputStart(object sender, TextCompositionEventArgs e)
        {
            Begin("start");
        }

        private void OnPreviewTextInputUpdate(object sender, TextCompositionEventArgs e)
        {
            // 组字更新：仍在组字，顺带把自愈计时推后（长拼音不该被判成卡死）。
            if (IsComposing) RestartWatchdog();
            else Begin("update");
        }

        private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            if (!IsComposing) return;
            // 「止」在 Preview 侧到得太早：此刻 TextBox 还没把上屏文本写进文档，紧接着才有 TextChanged。
            // 延后一拍再解除（TextChanged 这拍照旧被挂起），让 Ended 拿到**最终文本**、只补一次刷新。
            var stage = _stage;
            _box.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (_stage == stage) End("commit"); // 期间又起了新合成就作废（连打时不会把下一段的状态清掉）
            }), DispatcherPriority.Normal);
        }

        private void Begin(string source)
        {
            if (!IsComposing) Logger.Debug("ime: 合成开始 src=" + source);
            IsComposing = true;
            _stage++;
            RestartWatchdog();
        }

        private void End(string source)
        {
            if (!IsComposing) return;
            IsComposing = false;
            StopWatchdog();
            Logger.Debug("ime: 合成结束 src=" + source);
            var ended = Ended;
            if (ended != null) ended();
        }

        /// <summary>组字中途切走（Alt+Tab、点别处）可能收不到止信号：直接解除。</summary>
        private void OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            End("blur");
        }

        private void RestartWatchdog()
        {
            if (_watchdog == null)
            {
                _watchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(WatchdogMs) };
                _watchdog.Tick += delegate
                {
                    _watchdog.Stop();
                    if (!IsComposing) return;
                    Logger.Warn("ime: 合成状态超时未解除，强制结束");
                    End("watchdog");
                };
            }
            _watchdog.Stop();
            _watchdog.Start();
        }

        private void StopWatchdog()
        {
            if (_watchdog != null) _watchdog.Stop();
        }
    }
}
