using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using ShaoLu.Services;
using ShaoLu.Viewmodels;
using ShaoLu.Viewmodels.AutomationStep;
using ShaoLu.Views;

namespace NUnitTest
{
    /// <summary>
    /// 扫码结果引用：「上传 Acbel」字段行的「▾」菜单里，扫码步骤的「扫码结果」必须能点（要带 Command），
    /// 否则点了没反应、行里还是空文本，上传时取到的是空值；
    /// 另外扫码窗口收到「条码 + 结束符」同一批输入时，结束符之前的部分要保留。
    /// </summary>
    [TestFixture]
    public class ScanReferenceTests
    {
        // ---- Ioc 注入：让 SingletonLocator.Steps 返回本用例的 StepsViewModel ----
        private static readonly FieldInfo IocProviderField =
            typeof(CommunityToolkit.Mvvm.DependencyInjection.Ioc)
                .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                .FirstOrDefault(f => typeof(IServiceProvider).IsAssignableFrom(f.FieldType));

        private object _originalIocProvider;
        private bool _captured;
        private StepsViewModel _steps;

        [SetUp]
        public void SetUp()
        {
            _steps = new StepsViewModel();
            if (IocProviderField == null) return;
            _originalIocProvider = IocProviderField.GetValue(CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default);
            _captured = true;
            IocProviderField.SetValue(CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default, new TestServices(_steps));
        }

        [TearDown]
        public void TearDown()
        {
            if (IocProviderField != null && _captured)
                IocProviderField.SetValue(CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default, _originalIocProvider);

            _captured = false;
            _originalIocProvider = null;
            _steps = null;
            StepExecutionContext.Instance.Clear();
        }

        private sealed class TestServices : IServiceProvider
        {
            private readonly StepsViewModel _steps;
            private MainViewModel _main;

            public TestServices(StepsViewModel steps) { _steps = steps; }

            public object GetService(Type serviceType)
            {
                if (serviceType == typeof(StepsViewModel)) return _steps;
                if (serviceType == typeof(MainViewModel))
                {
                    if (_main == null) _main = new MainViewModel();
                    return _main;
                }
                return null;
            }
        }

        [Test]
        public void 引用菜单_扫码步骤的扫码结果可点击并设置引用()
        {
            var scan = new ScanCodeStep("ScanCode_1");
            _steps.AutomationStepBases.Add(scan);

            var row = new AcbelUploadRow { Index = 4 };
            var leaf = row.MenuNodes
                .SelectMany(n => n.Children)
                .SelectMany(n => n.Children)
                .FirstOrDefault(n => n.Kind == AcbelReferenceKind.ScanResult);

            Assert.That(leaf, Is.Not.Null, "引用菜单里要有「扫码结果」");
            Assert.That(leaf.Command, Is.Not.Null, "「扫码结果」必须带 Command，否则点了没反应、引用会是空的");

            leaf.Command.Execute(null);

            Assert.That(row.RefKind, Is.EqualTo(AcbelReferenceKind.ScanResult));
            Assert.That(row.RefStepUid, Is.EqualTo(scan.Uid));
            Assert.That(row.IsReferenced, Is.True);
            Assert.That(row.ReferenceLabel, Does.Contain("扫码结果"));
        }

        [Test]
        public void 扫码输入_条码与结束符同一批送入_保留条码部分()
        {
            var (text, hasTerminator) = WindowScanCode.SplitTerminators("ABC123\r");

            Assert.That(text, Is.EqualTo("ABC123"), "结束符之前的条码要保留");
            Assert.That(hasTerminator, Is.True);
        }

        [Test]
        public void 扫码输入_普通输入原样返回()
        {
            var (text, hasTerminator) = WindowScanCode.SplitTerminators("ABC");

            Assert.That(text, Is.EqualTo("ABC"));
            Assert.That(hasTerminator, Is.False);
        }

        [Test]
        public void 扫码输入_只有结束符时文本为空()
        {
            var (text, hasTerminator) = WindowScanCode.SplitTerminators("\t");

            Assert.That(text, Is.Empty);
            Assert.That(hasTerminator, Is.True);
        }
    }
}
