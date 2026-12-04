using NUnit.Framework;
using ShaoLu.Services;
using System;
using System.Collections.Generic;

namespace NUnitTest
{
    /// <summary>
    /// 扫码窗口的输入法保护（<see cref="InputMethodScope"/>）测试。
    /// 只验证纯逻辑与容错：不依赖现场装的是哪种输入法、也不改测试结束后使用者的输入法状态。
    /// </summary>
    [TestFixture]
    public class InputMethodScopeTests
    {
        /// <summary>构造一个 HKL：高 16 位是设备句柄，低 16 位是 LANGID。</summary>
        private static IntPtr Hkl(ushort langId) => new IntPtr(((long)0x0409 << 16) | langId);

        [Test]
        public void 英文布局识别_enUS与enGB都算()
        {
            Assert.That(InputMethodScope.IsEnglishLayout(Hkl(0x0409)), Is.True, "en-US");
            Assert.That(InputMethodScope.IsEnglishLayout(Hkl(0x0809)), Is.True, "en-GB");
            Assert.That(InputMethodScope.IsEnglishLayout(Hkl(0x0C09)), Is.True, "en-AU");
        }

        [Test]
        public void 英文布局识别_其他语言不算()
        {
            Assert.That(InputMethodScope.IsEnglishLayout(Hkl(0x0804)), Is.False, "zh-CN");
            Assert.That(InputMethodScope.IsEnglishLayout(Hkl(0x0404)), Is.False, "zh-TW");
            Assert.That(InputMethodScope.IsEnglishLayout(Hkl(0x0411)), Is.False, "ja-JP");
            Assert.That(InputMethodScope.IsEnglishLayout(Hkl(0x0412)), Is.False, "ko-KR");
            Assert.That(InputMethodScope.IsEnglishLayout(IntPtr.Zero), Is.False, "没有布局");
        }

        [Test]
        public void 挑选英文布局_优先enUS()
        {
            var layouts = new List<IntPtr>
            {
                Hkl(0x0804),  // zh-CN
                Hkl(0x0809),  // en-GB
                Hkl(0x0409),  // en-US
                Hkl(0x0411),  // ja-JP
            };

            Assert.That(InputMethodScope.PickEnglishLayout(layouts), Is.EqualTo(Hkl(0x0409)));
        }

        [Test]
        public void 挑选英文布局_没有enUS时取第一个英文()
        {
            var layouts = new List<IntPtr>
            {
                Hkl(0x0804),
                Hkl(0x0C09),  // en-AU
                Hkl(0x0809),  // en-GB
            };

            Assert.That(InputMethodScope.PickEnglishLayout(layouts), Is.EqualTo(Hkl(0x0C09)));
        }

        [Test]
        public void 挑选英文布局_一个英文都没有时返回0()
        {
            var layouts = new List<IntPtr> { Hkl(0x0804), Hkl(0x0411), IntPtr.Zero };

            Assert.That(InputMethodScope.PickEnglishLayout(layouts), Is.EqualTo(IntPtr.Zero));
            Assert.That(InputMethodScope.PickEnglishLayout(null), Is.EqualTo(IntPtr.Zero));
        }

        [Test]
        public void 取语言ID_只看低16位()
        {
            Assert.That(InputMethodScope.GetLangId(Hkl(0x0409)), Is.EqualTo((ushort)0x0409));
            Assert.That(InputMethodScope.GetLangId(IntPtr.Zero), Is.EqualTo((ushort)0));
        }

        [Test]
        public void 进入与还原都不会抛异常且可重复释放()
        {
            // 用零句柄：不动任何窗口的输入法上下文，只走「切键盘布局」这条路径
            InputMethodScope scope = InputMethodScope.Enter();
            Assert.That(scope.Description, Is.Not.Empty);

            // 句柄为 0 时静默跳过；调用不抛异常即通过
            scope.ProtectWindow(IntPtr.Zero);

            scope.Dispose();
            scope.Dispose();   // 重复释放要安全
        }

        [Test]
        public void 释放后再保护窗口也不会抛异常()
        {
            var scope = InputMethodScope.Enter();
            scope.Dispose();

            scope.ProtectWindow(new IntPtr(0x1));   // 已释放：直接跳过，不碰 Win32
            Assert.That(scope.Description, Is.Not.Empty);
        }
    }
}
