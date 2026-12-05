using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace ShaoLu.Views
{
    /// <summary>
    /// 扫码对话框：运行时弹出，扫码枪输入或手工输入条码。
    /// 关闭方式：回车 / 制表 / 点「确定」；扫码枪成串输入结束停顿片刻也会自动确认，
    /// 条码里夹带的 \r / \n / \t 结束符会被去掉（相当于回车）。
    /// 弹出时主动把窗口提到前台并让输入框拿到键盘焦点（自动化运行时主窗口常常不在前台，
    /// Windows 会阻止后台程序抢焦点，所以这里先临时置顶一次再取消，并显式调用 SetForegroundWindow）。
    ///
    /// 性能：窗口只创建一次（含 HWND），之后每次扫码只是「显示→隐藏」，
    /// 不再重新解析 XAML、重建窗口与模板——弹窗几乎立刻出现。
    /// 模态行为由 <see cref="ShowAndWait"/> 里的消息帧 + 禁用主窗口模拟，语义与 ShowDialog 一致。
    /// </summary>
    public partial class WindowScanCode : Window
    {
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        /// <summary>扫码枪输入结束后静默多久自动确认（毫秒）。</summary>
        private const int ScanIdleConfirmMs = 350;

        /// <summary>扫码枪常见的结束符：回车、换行、制表符。</summary>
        private static readonly char[] ScannerTerminators = { '\r', '\n', '\t' };

        /// <summary>按键节奏计时（.NET Framework 4.8 没有 Environment.TickCount64，用 Stopwatch）。</summary>
        private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>复用的窗口实例（只在 UI 线程上创建与使用）。</summary>
        private static WindowScanCode _cached;

        /// <summary>程序正在退出：复用窗口也要允许真正关闭（否则关掉主窗口后进程会留着个隐藏窗口不退出）。</summary>
        private static bool _shutdownRequested;

        /// <summary>当前是否已经有一次扫码在等（多线程区域里两个扫码步骤同时跑到时用旧方式各自开窗）。</summary>
        private static bool _scanning;

        private readonly DispatcherTimer _idleTimer;
        private readonly Utils.ScanBurstTracker _burst = new Utils.ScanBurstTracker();
        private bool _pasteSeen;

        /// <summary>本次扫码是否已经收尾（防止回车 / 点按钮 / 自动确认重复触发）</summary>
        private bool _finished;

        /// <summary>true：由 ShowAndWait 的消息帧托管（收尾 = 隐藏并通知）；false：旧的 ShowDialog 路径</summary>
        private bool _reuseMode;

        /// <summary>已挂上状态变化事件的主窗口</summary>
        private Window _hookedOwner;

        /// <summary>子窗口关闭（X / Alt+F4）时在复用模式下不真关，按「取消」结束本次扫码</summary>
        private bool _closingForReuse;

        /// <summary>扫码得到的条码（取消时为 null）</summary>
        public string ScannedCode { get; private set; }

        /// <summary>条码为空、用户确认「跳过这次扫码」（不当作失败）</summary>
        public bool Skipped { get; private set; }

        /// <summary>本次扫码结果；null 表示取消</summary>
        internal ScanCodeResult FinalResult { get; private set; }

        /// <summary>一次扫码结束（复用模式）</summary>
        internal event EventHandler Completed;

        /// <summary>用户配置的「强制置顶」（抢焦点时会临时置顶，之后恢复成这个值）</summary>
        private bool _alwaysOnTop;

        public WindowScanCode()
        {
            InitializeComponent();
            ShowActivated = true;

            _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ScanIdleConfirmMs) };
            _idleTimer.Tick += (_, __) => OnIdleElapsed();

            // 节奏判定走 PreviewTextInput：粘贴不会触发它，天然排除「整段粘贴」被误判成扫码
            CodeBox.PreviewTextInput += CodeBox_PreviewTextInput;
            CodeBox.PreviewKeyDown += CodeBox_PreviewKeyDown;
            CodeBox.TextChanged += CodeBox_TextChanged;
            DataObject.AddPastingHandler(CodeBox, CodeBox_OnPaste);
            Closed += (_, __) => _idleTimer.Stop();

            Activated += (_, __) => FocusCodeBox();
            // Esc：非模态复用模式下 IsCancel 按钮不再自动处理，这里自己兜住
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                e.Handled = true;
                CancelScan();
            };
            Closing += OnClosingForReuse;
        }

        private void OnClosingForReuse(object sender, CancelEventArgs e)
        {
            if (!_reuseMode || _closingForReuse || _shutdownRequested) return;

            // 复用模式的窗口不能真关（关掉就不能再显示）：按「取消」结束本次扫码，只把窗口藏起来
            e.Cancel = true;
            _closingForReuse = true;
            try { Finish(null); }
            finally { _closingForReuse = false; }
        }

        /// <summary>程序退出前调用：允许复用窗口真正关闭，避免主窗口关掉后进程被隐藏窗口挂着不退出。</summary>
        public static void Shutdown()
        {
            _shutdownRequested = true;

            var window = _cached;
            _cached = null;
            if (window == null) return;

            try
            {
                if (window.IsVisible) window.Hide();
                window.Close();
            }
            catch
            {
                // 关闭失败不影响进程退出
            }
        }

        /// <summary>测试用：清掉复用窗口与退出标记，避免用例之间互相影响。</summary>
        internal static void ResetForTests()
        {
            _shutdownRequested = false;
            _scanning = false;
            _cached = null;
        }

        /// <summary>启动时预热：先建好窗口与 HWND，第一次扫码也不用再付解析 XAML / 建窗口的开销。</summary>
        public static void Prewarm()
        {
            if (_shutdownRequested) return;

            try { GetReusableWindow(); }
            catch (Exception ex) { Logger.Warn(ex, "扫码窗口预热失败（不影响扫码）"); }
        }

        private static WindowScanCode GetReusableWindow()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                return dispatcher.Invoke(GetReusableWindow);

            if (_cached != null) return _cached;

            var window = new WindowScanCode();
            new WindowInteropHelper(window).EnsureHandle();   // 先把 HWND 建好
            _cached = window;
            return window;
        }

        /// <summary>
        /// 每次扫码前复位状态：清空输入、停止计时器、重建 owner 绑定与摆放位置。
        /// </summary>
        internal void PrepareForScan(double windowX, double windowY, bool positionRelative, bool alwaysOnTop,
            Window owner, bool reuseMode)
        {
            _reuseMode = reuseMode;
            _finished = false;
            FinalResult = null;
            _pasteSeen = false;
            _idleTimer.Stop();
            _burst.Reset();
            ScannedCode = null;
            Skipped = false;
            CodeBox.Text = string.Empty;
            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;

            ApplyPlacement(windowX, windowY, positionRelative, alwaysOnTop);
            BindOwner(owner);
        }

        /// <summary>把主窗口绑定成 Owner，让它最小化 / 还原时跟着走（复用窗口只挂一次）。</summary>
        private void BindOwner(Window owner)
        {
            if (ReferenceEquals(owner, _hookedOwner))
            {
                Owner = owner;
                return;
            }

            if (_hookedOwner != null) _hookedOwner.StateChanged -= Owner_StateChanged;
            _hookedOwner = owner;
            Owner = owner;
            if (owner != null) owner.StateChanged += Owner_StateChanged;
        }

        /// <summary>每次显示后调一次：把窗口提到前台、输入框拿到焦点。</summary>
        internal void ActivateForInput() => ActivateWindow();

        /// <summary>把窗口提到前台、输入框拿到键盘焦点。</summary>
        private void ActivateWindow()
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();

                if (GetForegroundWindow() == hwnd)
                {
                    if (Topmost != _alwaysOnTop) Topmost = _alwaysOnTop;
                    Activate();
                }
                else
                {
                    // 临时置顶可绕开“后台程序不能抢前台”的限制，随后恢复成用户配置的置顶状态
                    Topmost = true;
                    if (!_alwaysOnTop) Topmost = false;
                    Activate();
                    SetForegroundWindow(hwnd);
                }

                FocusCodeBox();

                // 个别机器上第一次 Activate 会被系统忽略：没真正激活时再抢一次
                if (!IsActive)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            Activate();
                            FocusCodeBox();
                        }
                        catch { }
                    }), DispatcherPriority.Input);
                }
            }
            catch
            {
                // 抢焦点失败不影响输入框可用
            }
        }

        private void FocusCodeBox()
        {
            try
            {
                CodeBox.Focus();
                Keyboard.Focus(CodeBox);
            }
            catch { }
        }

        #region 扫码枪识别与自动确认

        /// <summary>字符输入：按相邻间隔判断这一串是不是扫码枪打进来的。</summary>
        private void CodeBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            string text = e.Text ?? string.Empty;
            if (text.Length == 0) return;

            var (typed, hasTerminator) = SplitTerminators(text);
            if (hasTerminator)
            {
                // 条码和结束符可能是同一批输入（扫码枪一次性送入）：结束符前面那截要留下，
                // 否则整批被丢掉，确认时读到的是空框，条码就丢了
                e.Handled = true;
                string combined = (CodeBox.Text ?? string.Empty) + typed;
                if (combined.Length > 0)
                {
                    CodeBox.Text = combined;
                    Confirm(combined);
                }
                else
                {
                    Confirm();
                }
                return;
            }

            _pasteSeen = false;
            _burst.OnChar(Clock.ElapsedMilliseconds, text.Length);

            // 输入还在继续就重置静默计时；停下来 ScanIdleConfirmMs 后才判断要不要自动确认
            _idleTimer.Stop();
            _idleTimer.Start();
        }

        /// <summary>
        /// 拆出「结束符之前的文本」和「有没有结束符」：CR / LF / Tab 都算结束符，
        /// 一次输入里可能既有条码又有结束符（扫码枪成串送入）。
        /// </summary>
        internal static (string Text, bool HasTerminator) SplitTerminators(string text)
        {
            if (string.IsNullOrEmpty(text)) return (string.Empty, false);

            int cut = text.IndexOfAny(ScannerTerminators);
            return cut < 0 ? (text, false) : (text.Substring(0, cut), true);
        }

        /// <summary>静默计时到点：字符够多、节奏够快（扫码枪），就自动确认关闭。</summary>
        private void OnIdleElapsed()
        {
            _idleTimer.Stop();
            if (_pasteSeen) return;
            if (_burst.LooksLikeScanner())
                Confirm();
        }

        private void CodeBox_OnPaste(object sender, DataObjectPastingEventArgs e)
        {
            // 粘贴不是扫码枪输入：清掉节奏状态，交给回车 / 确定
            _pasteSeen = true;
            _burst.Reset();
            _idleTimer.Stop();
        }

        /// <summary>制表符也当结束符（部分扫码枪把后缀配成 Tab）。</summary>
        private void CodeBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Tab)
            {
                e.Handled = true;
                Confirm();
            }
        }

        /// <summary>输入框里出现 CR / LF / Tab（例如整段粘贴带进来的）时，去掉结束符并确认。</summary>
        private void CodeBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            string raw = CodeBox.Text ?? string.Empty;
            var (code, hasTerminator) = SplitTerminators(raw);
            if (!hasTerminator) return;

            // 结束符之前的才是条码；剩下的内容写回输入框，避免把 \r\n 存进条码
            CodeBox.Text = code;
            Confirm(code);
        }

        #endregion

        private void CodeBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Confirm();
            }
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            Confirm();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => CancelScan();

        /// <summary>
        /// 取消：条码为空时先问一次要不要「跳过扫码这一步」，否则按取消处理（结果为 null）。
        /// </summary>
        private void CancelScan()
        {
            if (_finished) return;

            string value = (CodeBox.Text ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                if (!AskSkipOnEmpty()) return;
                Finish(new ScanCodeResult { Barcode = string.Empty, Skipped = true });
                return;
            }

            Finish(null);
        }

        /// <summary>取值并结束本次扫码（结束符、回车、点「确定」、自动确认都走这里）。</summary>
        private void Confirm(string code = null)
        {
            if (_finished) return;

            string value = (code ?? CodeBox.Text ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                // 条码为空：再弹一次提示；用户确认了就跳过这一步，不报错
                if (!AskSkipOnEmpty()) return;
                Finish(new ScanCodeResult { Barcode = string.Empty, Skipped = true });
                return;
            }

            Finish(new ScanCodeResult { Barcode = value });
        }

        /// <summary>
        /// 收尾：记录结果。复用模式只把窗口藏起来并通知消息帧结束（窗口留着下次用）；
        /// 对话框模式用 DialogResult 关掉窗口。
        /// </summary>
        private void Finish(ScanCodeResult result)
        {
            if (_finished) return;
            _finished = true;
            _idleTimer.Stop();
            _burst.Reset();

            FinalResult = result;
            ScannedCode = result == null ? null : result.Barcode;
            Skipped = result != null && result.Skipped;

            if (_reuseMode)
            {
                Hide();
                Completed?.Invoke(this, EventArgs.Empty);
                return;
            }

            try
            {
                DialogResult = result != null;
            }
            catch
            {
                // 非模态方式打开时没有 DialogResult，直接关闭
                Close();
            }
        }

        /// <summary>
        /// 条码为空时的二次确认：返回 true = 仍然继续（跳过扫码这一步）；
        /// false = 回窗口继续输入。
        /// </summary>
        private bool AskSkipOnEmpty()
        {
            try
            {
                var answer = WPFDevelopers.Controls.MessageBox.Show(
                    Services.LanguageService.GetLocalizedString("ScanCode_EmptyConfirm",
                        "条码是空的。\n\n点「确定」跳过扫码这一步（后面的步骤按没有条码处理，需要条码的步骤会自己报错）；\n点「取消」回去继续输入。"),
                    Services.LanguageService.GetLocalizedString("ScanCode_Title", "扫码"),
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning);

                if (answer == MessageBoxResult.OK) return true;
            }
            catch
            {
                // 弹提示失败时按「不跳过」处理，避免误跳过
            }

            // 回到窗口继续输入（静默计时与扫码节奏都清空，重新扫一次）
            _idleTimer.Stop();
            _burst.Reset();
            _pasteSeen = false;
            FocusCodeBox();
            return false;
        }

        /// <summary>主窗口最小化/还原时，扫码窗口跟着一起最小化/还原。</summary>
        private void Owner_StateChanged(object sender, System.EventArgs e)
        {
            try
            {
                if (Owner == null) return;
                WindowState = Owner.WindowState == WindowState.Minimized
                    ? WindowState.Minimized
                    : WindowState.Normal;
            }
            catch { }
        }

        /// <summary>
        /// 按步骤配置摆放窗口：X / Y 都 >= 0 时按该坐标显示（相对模式按百分比换算），
        /// 否则保持默认的居中显示；alwaysOnTop 决定窗口是否一直置顶。
        /// </summary>
        public void ApplyPlacement(double windowX, double windowY, bool positionRelative, bool alwaysOnTop)
        {
            _alwaysOnTop = alwaysOnTop;

            double left = Utils.ScreenCoordinates.ToPixelX(windowX, positionRelative);
            double top = Utils.ScreenCoordinates.ToPixelY(windowY, positionRelative);
            if (left < 0 || top < 0) return;

            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }

        /// <summary>在 UI 线程弹出扫码对话框并等待结果；窗口被取消/异常关闭时返回 null。</summary>
        public static ScanCodeResult ShowAndWait(Window owner = null) => ShowAndWait(-1, -1, false, false, owner);

        /// <summary>
        /// 按步骤配置的位置 / 置顶弹出扫码窗口并等待结果；取消/异常关闭时返回 null。
        ///
        /// 窗口复用 + 手动模态帧：窗口只创建一次（含 HWND），之后每次扫码只显示一次，
        /// 不再重新解析 XAML / 重建窗口模板（这一步在弹窗路径上要几十毫秒）。
        /// 模态行为等价于 ShowDialog：等待期间主窗口被禁用，结束后恢复。
        /// </summary>
        public static ScanCodeResult ShowAndWait(double windowX, double windowY, bool positionRelative, bool alwaysOnTop,
            Window owner = null)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                return dispatcher.Invoke(() => ShowAndWait(windowX, windowY, positionRelative, alwaysOnTop, owner));

            WindowScanCode window;
            try
            {
                // 已经有一次扫码在等（多线程区域里两个扫码步骤同时跑到）：各自用旧方式开窗，别抢同一个复用窗口
                if (_scanning) return ShowAndWaitDialog(windowX, windowY, positionRelative, alwaysOnTop, owner);
                window = GetReusableWindow();
            }
            catch (Exception ex)
            {
                // 复用窗口建不出来时退回原来的对话框方式，扫码功能不能因此受影响
                Logger.Warn(ex, "扫码窗口复用失败，改用对话框方式");
                return ShowAndWaitDialog(windowX, windowY, positionRelative, alwaysOnTop, owner);
            }

            Window targetOwner = owner ?? Application.Current?.MainWindow;
            window.PrepareForScan(windowX, windowY, positionRelative, alwaysOnTop, targetOwner, reuseMode: true);

            // 弹窗之前先切到英文输入状态：条码只会是英文 / 数字，中文输入法开着会把扫码枪送进来的字符
            // 截走、组合成候选字或变成全角，扫出来的条码就是错的。现场机器装的输入法五花八门，
            // 所以不按具体输入法适配，而是「切英文键盘布局 + 摘掉本窗口的输入法上下文」两层：
            // 任何 Win32 输入法都走同一个上下文接口，绕不过去；切不过去也照原样弹窗，不影响扫码。
            var inputMethod = Services.InputMethodScope.Enter();
            try { inputMethod.ProtectWindow(new WindowInteropHelper(window).EnsureHandle()); }
            catch { }

            var frame = new DispatcherFrame();
            EventHandler onCompleted = (s, e) => frame.Continue = false;
            window.Completed += onCompleted;

            bool ownerWasEnabled = targetOwner != null && targetOwner.IsEnabled;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            _scanning = true;
            try
            {
                // 手动模态：等待扫码期间主窗口不接受操作（ShowDialog 原本就是靠禁用 owner 实现的）
                if (targetOwner != null) targetOwner.IsEnabled = false;

                window.Show();
                window.ActivateForInput();
                Logger.Debug("扫码窗口：显示耗时 {0:F0} ms", watch.Elapsed.TotalMilliseconds);

                Dispatcher.PushFrame(frame);
                return window.FinalResult;
            }
            finally
            {
                _scanning = false;
                window.Completed -= onCompleted;
                try { window.Hide(); } catch { }
                if (targetOwner != null) targetOwner.IsEnabled = ownerWasEnabled;
                inputMethod.Dispose();
                watch.Stop();
                Logger.Debug("扫码窗口：本次扫码共用时 {0:F0} ms", watch.Elapsed.TotalMilliseconds);
            }
        }

        /// <summary>旧的对话框方式（复用窗口不可用时的退路）。</summary>
        private static ScanCodeResult ShowAndWaitDialog(double windowX, double windowY, bool positionRelative,
            bool alwaysOnTop, Window owner)
        {
            var window = new WindowScanCode();
            window.PrepareForScan(windowX, windowY, positionRelative, alwaysOnTop,
                owner ?? Application.Current?.MainWindow, reuseMode: false);

            var inputMethod = Services.InputMethodScope.Enter();
            try { inputMethod.ProtectWindow(new WindowInteropHelper(window).EnsureHandle()); }
            catch { }

            try
            {
                if (window.ShowDialog() != true) return null;
                return window.FinalResult;
            }
            finally
            {
                inputMethod.Dispose();
            }
        }
    }

    /// <summary>扫码窗口的结果：Skipped=true 表示条码为空、用户确认「跳过这次扫码」。</summary>
    public sealed class ScanCodeResult
    {
        /// <summary>用户确认跳过（条码为空，不当作失败）</summary>
        public bool Skipped { get; set; }

        /// <summary>扫到的条码（跳过时为空串，不会是 null）</summary>
        public string Barcode { get; set; } = string.Empty;
    }
}
