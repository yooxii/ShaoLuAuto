using System;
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
    /// </summary>
    public partial class WindowScanCode : Window
    {
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        /// <summary>扫码枪输入结束后静默多久自动确认（毫秒）。</summary>
        private const int ScanIdleConfirmMs = 350;

        /// <summary>扫码枪常见的结束符：回车、换行、制表符。</summary>
        private static readonly char[] ScannerTerminators = { '\r', '\n', '\t' };

        /// <summary>按键节奏计时（.NET Framework 4.8 没有 Environment.TickCount64，用 Stopwatch）。</summary>
        private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

        private readonly DispatcherTimer _idleTimer;
        private readonly Utils.ScanBurstTracker _burst = new Utils.ScanBurstTracker();
        private bool _pasteSeen;
        private bool _confirming;

        /// <summary>扫码得到的条码（取消时为 null）</summary>
        public string ScannedCode { get; private set; }

        /// <summary>条码为空、用户确认「跳过这次扫码」（不当作失败）</summary>
        public bool Skipped { get; private set; }

        /// <summary>用户配置的「强制置顶」（抢焦点时会临时置顶，之后恢复成这个值）</summary>
        private bool _alwaysOnTop;

        public WindowScanCode()
        {
            InitializeComponent();

            _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ScanIdleConfirmMs) };
            _idleTimer.Tick += (_, __) => OnIdleElapsed();

            // 节奏判定走 PreviewTextInput：粘贴不会触发它，天然排除「整段粘贴」被误判成扫码
            CodeBox.PreviewTextInput += CodeBox_PreviewTextInput;
            CodeBox.PreviewKeyDown += CodeBox_PreviewKeyDown;
            CodeBox.TextChanged += CodeBox_TextChanged;
            DataObject.AddPastingHandler(CodeBox, CodeBox_OnPaste);
            Closed += (_, __) => _idleTimer.Stop();

            Loaded += OnLoaded;
            Activated += (_, __) => FocusCodeBox();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ActivateWindow();
        }

        /// <summary>把窗口提到前台、输入框拿到键盘焦点。</summary>
        private void ActivateWindow()
        {
            try
            {
                // 临时置顶可绕开“后台程序不能抢前台”的限制，随后恢复成用户配置的置顶状态
                Topmost = true;
                Topmost = _alwaysOnTop;
                Activate();

                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);

                FocusCodeBox();

                // 布局/激活完成后再抢一次，避免个别机器上第一次 Activate 被系统忽略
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

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            // 条码还是空的就点取消：先问一次，确认了按「跳过扫码」处理（不报错），否则回窗口继续输入
            string value = (CodeBox.Text ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                if (!AskSkipOnEmpty()) return;
                Skipped = true;
                CommitAndClose(string.Empty, true);
                return;
            }

            ScannedCode = null;
            DialogResult = false;
        }

        /// <summary>取值并关闭窗口（结束符、回车、点「确定」、自动确认都走这里）。</summary>
        private void Confirm(string code = null)
        {
            if (_confirming) return;

            string value = (code ?? CodeBox.Text ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                // 条码为空：再弹一次提示；用户确认了就跳过这一步，不报错
                if (!AskSkipOnEmpty()) return;
                Skipped = true;
                CommitAndClose(string.Empty, true);
                return;
            }

            CommitAndClose(value, false);
        }

        /// <summary>真正收尾：记录条码、关闭窗口。</summary>
        private void CommitAndClose(string code, bool skipped)
        {
            _confirming = true;
            _idleTimer.Stop();
            _burst.Reset();

            Skipped = skipped;
            ScannedCode = code ?? string.Empty;
            try
            {
                DialogResult = true;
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

        /// <summary>按步骤配置的位置 / 置顶弹出扫码对话框并等待结果；窗口被取消/异常关闭时返回 null。</summary>
        public static ScanCodeResult ShowAndWait(double windowX, double windowY, bool positionRelative, bool alwaysOnTop,
            Window owner = null)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                return dispatcher.Invoke(() => ShowAndWait(windowX, windowY, positionRelative, alwaysOnTop, owner));

            var window = new WindowScanCode();
            window.ApplyPlacement(windowX, windowY, positionRelative, alwaysOnTop);
            if (owner != null) window.Owner = owner;
            else if (Application.Current?.MainWindow != null) window.Owner = Application.Current.MainWindow;

            window.ShowActivated = true;
            // 跟随主窗口最小化/还原
            if (window.Owner != null)
            {
                window.Owner.StateChanged += window.Owner_StateChanged;
                window.Closed += (_, __) => window.Owner.StateChanged -= window.Owner_StateChanged;
            }

            // 弹窗之前先切到英文输入状态：条码只会是英文 / 数字，中文输入法开着会把扫码枪送进来的字符
            // 截走、组合成候选字或变成全角，扫出来的条码就是错的。现场机器装的输入法五花八门，
            // 所以不按具体输入法适配，而是「切英文键盘布局 + 摘掉本窗口的输入法上下文」两层：
            // 任何 Win32 输入法都走同一个上下文接口，绕不过去；切不过去也照原样弹窗，不影响扫码。
            var inputMethod = Services.InputMethodScope.Enter();
            window.SourceInitialized += (_, __) =>
            {
                // 窗口句柄一建好就摘掉输入法上下文（此时还没弹出来、也还没拿到焦点）
                try { inputMethod.ProtectWindow(new WindowInteropHelper(window).Handle); }
                catch { }
            };
            // 窗口句柄还活着时先还原输入法：等窗口销毁后再还原就没意义了
            window.Closing += (_, __) => inputMethod.Dispose();

            try
            {
                if (window.ShowDialog() != true) return null;
                return new ScanCodeResult
                {
                    Skipped = window.Skipped,
                    Barcode = window.ScannedCode ?? string.Empty,
                };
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
