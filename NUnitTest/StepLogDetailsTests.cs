using NUnit.Framework;
using ShaoLu.Models;
using ShaoLu.Services;
using ShaoLu.Viewmodels.AutomationStep;
using System;
using System.Linq;

namespace NUnitTest
{
    /// <summary>
    /// 「详细日志」内容生成（步骤本次产出的内容）测试。
    /// 只验证纯逻辑：不连数据库、不调用 Acbel DLL。
    /// </summary>
    [TestFixture]
    public class StepLogDetailsTests
    {
        [Test]
        public void 没有可记录内容时返回null()
        {
            var step = new EmptyStep("空步骤") { WaitTime = 0 };

            Assert.That(StepLogDetails.Build(step, new StepExecutionResult()), Is.Null);
            Assert.That(StepLogDetails.Build(null, new StepExecutionResult()), Is.Null);
        }

        [Test]
        public void 键入文本记录本次实际键入的内容()
        {
            var step = new TypeTextStep("键入") { TextToType = "固定文本" };
            var result = new StepExecutionResult { TypedText = "引用来的值" };

            string detail = StepLogDetails.Build(step, result);

            Assert.That(detail, Does.Contain("键入 \"引用来的值\""), "引用了其他步骤时记引用值");
            Assert.That(detail, Does.Not.Contain("固定文本"));
        }

        [Test]
        public void 键入文本没有执行结果时退回配置值()
        {
            var step = new TypeTextStep("键入") { TextToType = "固定文本" };

            Assert.That(StepLogDetails.Build(step, new StepExecutionResult()), Does.Contain("键入 \"固定文本\""));
        }

        [Test]
        public void 超长内容按上限截断()
        {
            var step = new TypeTextStep("键入") { TextToType = new string('A', StepLogDetails.MaxContentLength + 50) };

            string detail = StepLogDetails.Build(step, new StepExecutionResult());

            Assert.That(detail, Does.Contain("…"), "超长内容要截断");
            Assert.That(detail.Length, Is.LessThan(StepLogDetails.MaxContentLength + 20));
        }

        [Test]
        public void 用户输入记录字段值且密码字段打码()
        {
            var step = new UserInputStep("用户输入");
            step.Fields.Add(new UserInputField { Name = "工单号", Value = "HE47H1G001H18163" });
            step.Fields.Add(new UserInputField { Name = "密码", Value = "secret123", FieldType = UserInputFieldType.Password });

            string detail = StepLogDetails.Build(step, new StepExecutionResult());

            Assert.That(detail, Does.Contain("用户输入"));
            Assert.That(detail, Does.Contain("工单号=\"HE47H1G001H18163\""));
            Assert.That(detail, Does.Contain("密码=******"));
            Assert.That(detail, Does.Not.Contain("secret123"), "密码字段不允许原样写进日志");
        }

        [Test]
        public void 收到的信号内容记进详情()
        {
            var step = new ReceiveSignalStep("接收") { SignalName = "S1" };
            var result = new StepExecutionResult { SignalValue = "abc" };

            string detail = StepLogDetails.Build(step, result);

            Assert.That(detail, Does.Contain("收到信号 S1=\"abc\""));
        }

        [Test]
        public void 发出的信号内容记进详情()
        {
            var step = new SendSignalStep("发送")
            {
                SignalName = "S2",
                SignalKind = SignalValueKind.String,
                SignalString = "go"
            };

            Assert.That(StepLogDetails.Build(step, new StepExecutionResult()), Does.Contain("发出信号 S2=\"go\""));
        }

        [Test]
        public void Acbel试运行标记写进详情()
        {
            var step = new AcbelUploadStep("上传") { DryRun = true };

            string detail = StepLogDetails.Build(step, new StepExecutionResult());

            Assert.That(detail, Does.Contain("试运行（未写库）"));
        }

        [Test]
        public void Acbel上传摘要整段写进详情()
        {
            var step = new AcbelUploadStep("上传")
            {
                DryRun = false,
                LastUploadDetail = "校验通过（27 段齐全）；上传内容 1.PASS/FAIL=PASS；上传返回 1"
            };

            string detail = StepLogDetails.Build(step, new StepExecutionResult());

            Assert.That(detail, Does.Contain("写库上传"));
            Assert.That(detail, Does.Contain("上传内容 1.PASS/FAIL=PASS"));
            Assert.That(detail, Does.Contain("上传返回 1"));
        }

        [Test]
        public void 失败原因与耗时写进详情()
        {
            var step = new EmptyStep("空步骤") { WaitTime = 0.5 };
            var result = new StepExecutionResult
            {
                ExecutionTimeMs = 1234.6,
                ErrorMessage = "上传被业务规则拒绝：0}B006",
                ExecutedAt = DateTime.Now
            };

            string detail = StepLogDetails.Build(step, result);

            Assert.That(detail, Does.Contain("耗时 1235 ms"));
            Assert.That(detail, Does.Contain("等待 0.50 s"));
            Assert.That(detail, Does.Contain("失败：上传被业务规则拒绝：0}B006"));
        }
    }
}
