using NUnit.Framework;
using ShaoLu.Views;
using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace NUnitTest
{
    /// <summary>
    /// 扫码窗口复用（弹出更快）：窗口只创建一次，之后每次扫码显示→隐藏，
    /// 模态行为由消息帧 + 禁用主窗口模拟。用例覆盖「扫码 → 取消 → 再扫码 → 退出时关闭」整条链路。
    /// </summary>
    [TestFixture]
    [Apartment(System.Threading.ApartmentState.STA)]
    public class ScanWindowReuseTests
    {
        [TearDown]
        public void TearDown()
        {
            WindowScanCode.Shutdown();
            WindowScanCode.ResetForTests();
        }

        [Test]
        public void 复用窗口_连续扫码_结果与主窗口状态都正确()
        {
            var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var owner = new Window { Width = 200, Height = 100, Title = "owner" };
            owner.Show();

            try
            {
                // 第 1 次：扫到条码
                var first = RunScan(owner, "CODE1\r", assertModal: true);
                Assert.That(first, Is.Not.Null);
                Assert.That(first.Barcode, Is.EqualTo("CODE1"));
                Assert.That(first.Skipped, Is.False);
                Assert.That(owner.IsEnabled, Is.True, "扫码结束后主窗口必须恢复可用");

                // 第 2 次：取消（等价于点窗口右上角 X）
                var second = RunScan(owner, null);
                Assert.That(second, Is.Null, "取消应返回 null");
                Assert.That(owner.IsEnabled, Is.True);

                // 第 3 次：再次复用同一窗口扫码
                var third = RunScan(owner, "CODE3\r");
                Assert.That(third, Is.Not.Null);
                Assert.That(third.Barcode, Is.EqualTo("CODE3"));
                Assert.That(owner.IsEnabled, Is.True);

                var windows = Application.Current.Windows.OfType<WindowScanCode>().ToList();
                Assert.That(windows.Count, Is.EqualTo(1), "扫码窗口只应创建一次并复用");
                Assert.That(windows[0].IsVisible, Is.False, "扫码结束后窗口应隐藏");

                // 程序退出：复用窗口必须能真正关闭，不能把进程挂着
                WindowScanCode.Shutdown();
                Assert.That(Application.Current.Windows.OfType<WindowScanCode>().Count(), Is.EqualTo(0),
                    "退出后不应再有扫码窗口");
            }
            finally
            {
                owner.Close();
            }
        }

        /// <summary>在消息帧里驱动一次 ShowAndWait：由定时器把条码打进输入框（含 \r 结束符）或关闭窗口。</summary>
        private static ScanCodeResult RunScan(Window owner, string text, bool assertModal = false)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                var window = Application.Current.Windows.OfType<WindowScanCode>().FirstOrDefault(w => w.IsVisible);
                Assert.That(window, Is.Not.Null, "扫码窗口应该已经显示");
                if (assertModal)
                {
                    Assert.That(owner.IsEnabled, Is.False, "扫码期间主窗口应被禁用（等价于模态）");
                    // 无交互桌面（CI）时窗口拿不到激活，只在真激活的情况下校验焦点
                    if (window.IsActive)
                        Assert.That(window.CodeBox.IsKeyboardFocusWithin, Is.True, "输入框应自动拿到焦点");
                }

                if (text == null)
                {
                    window.Close();   // 模拟点右上角 X
                }
                else
                {
                    window.CodeBox.Text = text;   // 带 \r 会走 TextChanged → Confirm
                }
            };
            timer.Start();

            var sw = Stopwatch.StartNew();
            var result = WindowScanCode.ShowAndWait(10, 10, false, false, owner);
            sw.Stop();
            TestContext.Progress.WriteLine($"复用扫窗耗时：{sw.ElapsedMilliseconds} ms");
            return result;
        }
    }
}
