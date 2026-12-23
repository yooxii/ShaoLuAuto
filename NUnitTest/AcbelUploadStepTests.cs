using AcbelMes;
using NUnit.Framework;
using ShaoLu.Models;
using ShaoLu.Services;
using ShaoLu.Utils;
using ShaoLu.Viewmodels.AutomationStep;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;

namespace NUnitTest
{
    /// <summary>
    /// 「上传Acbel」步骤（ACBEL_INSERT_DATA）测试。
    /// 全部离线：桥接通道由 AcbelUploadStep.ChannelFactory 注入替身，测试绝不真的发 ACBEL_INSERT_DATA。
    /// </summary>
    [TestFixture]
    public class AcbelUploadStepTests
    {
        private const string ProgramFile = "LASER_1.PRG";

        private FakeAcbelChannel _fake;

        [SetUp]
        public void SetUp()
        {
            AcbelUploadStep.ResetChannelCacheForTests();
            _fake = new FakeAcbelChannel();
            AcbelUploadStep.ChannelFactory = () => _fake;
            StepExecutionContext.Instance.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            AcbelUploadStep.ResetChannelCacheForTests();
            StepExecutionContext.Instance.Clear();
        }

        #region 替身

        private sealed class FakeAcbelChannel : IAcbelBridgeChannel
        {
            private readonly Queue<AcbelCallResult> _insertResults = new Queue<AcbelCallResult>();
            private readonly Queue<AcbelCallResult> _basicResults = new Queue<AcbelCallResult>();
            private readonly Queue<AcbelCallResult> _checkResults = new Queue<AcbelCallResult>();

            public readonly List<string> Payloads = new List<string>();
            public readonly List<string> ProgramFiles = new List<string>();
            public readonly List<BasicInfoCall> BasicInfos = new List<BasicInfoCall>();
            public readonly List<BarcodeCall> BarcodeCalls = new List<BarcodeCall>();
            /// <summary>调用顺序（open / basic / check / insert），用来断言步骤间的先后。</summary>
            public readonly List<string> Sequence = new List<string>();
            public AcbelCallResult OpenResult = Ok("database");
            public int OpenCount;
            public int DisposeCount;

            public int InsertCount { get { return Payloads.Count; } }

            public AcbelCallResult OpenDatabase()
            {
                Sequence.Add("open");
                OpenCount++;
                return OpenResult;
            }

            public AcbelCallResult CheckBarcode(string barcode, string stationEmp)
            {
                Sequence.Add("check");
                BarcodeCalls.Add(new BarcodeCall { Barcode = barcode, StationEmp = stationEmp });
                if (_checkResults.Count > 0)
                    return _checkResults.Dequeue();
                return Ok("1");
            }

            public AcbelCallResult SetBasicInfo(string workOrder, string stationEmp, string line)
            {
                Sequence.Add("basic");
                BasicInfos.Add(new BasicInfoCall { WorkOrder = workOrder, StationEmp = stationEmp, Line = line });
                if (_basicResults.Count > 0)
                    return _basicResults.Dequeue();
                return Ok("1");
            }

            public AcbelCallResult InsertData(string uploadData, string programFile)
            {
                Sequence.Add("insert");
                Payloads.Add(uploadData);
                ProgramFiles.Add(programFile);
                if (_insertResults.Count > 0)
                    return _insertResults.Dequeue();
                return Ok("1");
            }

            public void EnqueueInsert(params AcbelCallResult[] results)
            {
                foreach (var r in results)
                    _insertResults.Enqueue(r);
            }

            public void EnqueueBasic(params AcbelCallResult[] results)
            {
                foreach (var r in results)
                    _basicResults.Enqueue(r);
            }

            public void EnqueueCheck(params AcbelCallResult[] results)
            {
                foreach (var r in results)
                    _checkResults.Enqueue(r);
            }

            public void Dispose()
            {
                DisposeCount++;
            }
        }

        /// <summary>记录一次 SET_BASIC_INFO 的实参。</summary>
        private sealed class BasicInfoCall
        {
            public string WorkOrder { get; set; }
            public string StationEmp { get; set; }
            public string Line { get; set; }
        }

        /// <summary>记录一次 CHKBAR_CODE 的实参。</summary>
        private sealed class BarcodeCall
        {
            public string Barcode { get; set; }
            public string StationEmp { get; set; }
        }

        private static AcbelCallResult Ok(string value)
        {
            return new AcbelCallResult { TransportOk = true, Value = value };
        }

        #endregion

        #region 组装与校验

        /// <summary>与 AcbelInsertDataValidationTests 相同的合法 27 段取值。</summary>
        private static string[] ValidSegments()
        {
            string payload = new AcbelInsertDataBuilder()
                .SetResult(true)
                .Set("INTERNAL_SR", "O4769455")
                .Set("MO_NO", "HE47H1G001H18163")
                .Set("STATION", "165")
                .Set("LINE_NAME", "H18")
                .Set("START_TIME", "140735")
                .Set("END_TIME", "140846")
                .Set("TEST_DATE", "20210520")
                .Set("UPD_USER", "21807605")
                .Set("TEST_DATA1", "0.1")
                .Set("TEST_DATA2", "0.2")
                .Set("TEST_DATA3", "0.3")
                .Set("TEST_DATA4", "0.4")
                .Set("OUT_BARCODE", "FSC007A047H1GB2116000136")
                .Set("TOOL_NO", "TOOL")
                .Set("TOOL_NO1", "TOOL1")
                .Set("TOOL_NO2", "TOOL2")
                .Set("TOOL_NO3", "TOOL3")
                .Set("TOOL_NO4", "TOOL4")
                .Set("TOOL_NO5", "TOOL5")
                .Set("TOOL_NO6", "TOOL6")
                .Set("test_data5", "0.5")
                .Set("Laser SN", "GMAU0001")
                .Set("設備編號", "D205")
                .Build();

            return payload.Split(',');
        }

        private static AcbelUploadStep CreateValidStep()
        {
            var step = new AcbelUploadStep("AcbelUpload_1") { WaitTime = 0 };
            FillValid(step);
            return step;
        }

        private static void FillValid(AcbelUploadStep step)
        {
            string[] values = ValidSegments();
            step.ProgramFileRow.Text = ProgramFile;
            foreach (var row in step.FieldRows())
            {
                if (row.Index >= 1 && row.Index <= values.Length)
                    row.Text = values[row.Index - 1];
            }
        }

        [Test]
        public void 组装_27段并通过字段规范校验()
        {
            var step = CreateValidStep();

            string payload = step.BuildUploadData();
            string[] values = payload.Split(',');

            Assert.That(AcbelInsertDataSpec.FieldCount, Is.EqualTo(27));
            Assert.That(values.Length, Is.EqualTo(AcbelInsertDataSpec.FieldCount));

            AcbelPayloadValidationResult validation = step.ValidateUploadData();
            Assert.That(validation.IsValid, Is.True, validation.ToErrorText());

            foreach (var field in AcbelInsertDataSpec.RequiredFields)
                Assert.That(values[field.Index - 1], Is.Not.Empty, "必填段 " + field.Name + " 不应为空");

            Assert.That(values[AcbelInsertDataSpec.ByName("INTERNAL_SR").Index - 1], Is.EqualTo("O4769455"));
            Assert.That(values[AcbelInsertDataSpec.ByName("UPD_USER").Index - 1], Is.EqualTo("21807605"));
        }

        [Test]
        public void 必填段为空时判失败且不调用insert()
        {
            var step = CreateValidStep();
            step.RequiredRows.First(r => r.Index == AcbelInsertDataSpec.ByName("INTERNAL_SR").Index).Text = string.Empty;

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.False);
            Assert.That(step.IsTrue, Is.False);
            Assert.That(step.ErrorMessage, Does.Contain("必填"));
            Assert.That(step.LastResult, Is.Not.Null);
            Assert.That(step.LastResult.IsTrue, Is.False);
            Assert.That(_fake.OpenCount, Is.EqualTo(0));
            Assert.That(_fake.BarcodeCalls.Count, Is.EqualTo(0), "基础资料没过就不校验条码");
            Assert.That(_fake.InsertCount, Is.EqualTo(0));
        }

        [Test]
        public void 选填段缺失不影响校验()
        {
            var step = CreateValidStep();
            step.OptionalRows.First(r => r.Index == AcbelInsertDataSpec.ByName("Error Code").Index).Text = string.Empty;

            Assert.That(step.ValidateUploadData().IsValid, Is.True);
            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True);
            Assert.That(_fake.InsertCount, Is.EqualTo(1));
        }

        [Test]
        public void 引用值参与27段组装()
        {
            var step = CreateValidStep();
            var uid = Guid.NewGuid();
            StepExecutionContext.Instance.SetResultByUid(uid, new StepExecutionResult { IsTrue = true, ExecutedAt = DateTime.Now });

            AcbelUploadRow resultRow = step.RequiredRows.First(r => r.Index == 1);
            resultRow.SetReference(uid, AcbelReferenceKind.ExecutionResult);

            string[] values = step.BuildUploadData().Split(',');
            Assert.That(values[0], Is.EqualTo("PASS"));
            Assert.That(resultRow.Text, Is.EqualTo("PASS"), "引用期间固定文本保留");
            Assert.That(step.ValidateUploadData().IsValid, Is.True);
        }

        #endregion

        #region 执行：试运行 / 连接 / 返回值

        [Test]
        public void 试运行_只校验不写库也不连接()
        {
            var step = CreateValidStep();
            step.DryRun = true;

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.True);
            Assert.That(step.IsTrue, Is.True);
            Assert.That(_fake.OpenCount, Is.EqualTo(0));
            Assert.That(_fake.InsertCount, Is.EqualTo(0));
        }

        [Test]
        public void 试运行_必填缺失依然判失败()
        {
            var step = CreateValidStep();
            step.DryRun = true;
            step.RequiredRows.First(r => r.Index == 4).Text = string.Empty;

            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.False);
            Assert.That(_fake.InsertCount, Is.EqualTo(0));
        }

        [Test]
        public void 连接成功时只open一次并复用缓存()
        {
            var step = CreateValidStep();

            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True);
            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True);

            Assert.That(_fake.OpenCount, Is.EqualTo(1));
            Assert.That(_fake.InsertCount, Is.EqualTo(2));
        }

        [Test]
        public void 镭雕程式文件名作为insert第3参数()
        {
            var step = CreateValidStep();

            step.RunAsync().GetAwaiter().GetResult();

            Assert.That(_fake.ProgramFiles.Single(), Is.EqualTo(ProgramFile));
            Assert.That(_fake.Payloads.Single(), Is.EqualTo(step.BuildUploadData()));
        }

        [Test]
        public void 数据库连接失败时判失败且不insert()
        {
            var step = CreateValidStep();
            _fake.OpenResult = Ok("0}數據庫無法連接");

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.False);
            Assert.That(step.IsTrue, Is.False);
            Assert.That(step.ErrorMessage, Does.Contain("數據庫無法連接"));
            Assert.That(_fake.InsertCount, Is.EqualTo(0));
        }

        [Test]
        public void 上传前写入基础信息_工单号取工令_站别工号拼接()
        {
            var step = CreateValidStep();

            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True);

            BasicInfoCall basic = _fake.BasicInfos.Single();
            Assert.That(basic.WorkOrder, Is.EqualTo("HE47H1G001H18163"), "工单号取 MO_NO（工令）");
            Assert.That(basic.StationEmp, Is.EqualTo("16521807605"), "站别与工号直接拼接");
            Assert.That(basic.Line, Is.EqualTo("H18"));
            Assert.That(_fake.InsertCount, Is.EqualTo(1));
        }

        [Test]
        public void 基础信息被卡控时判失败且不调用insert()
        {
            var step = CreateValidStep();
            _fake.EnqueueBasic(Ok("0}B006-線別錯誤The line name is incorrect"));

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.False);
            Assert.That(step.IsTrue, Is.False);
            Assert.That(step.ErrorMessage, Does.Contain("B006"));
            Assert.That(step.LastResult.ErrorMessage, Does.Contain("B006"));
            Assert.That(_fake.InsertCount, Is.EqualTo(0));
        }

        [Test]
        public void 基础信息内部异常_重试一次后继续插入()
        {
            var step = CreateValidStep();
            _fake.EnqueueBasic(Ok("2}調用函數ACBEL_SET_BASIC_INFO錯誤"), Ok("1"));

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.True);
            Assert.That(_fake.BasicInfos.Count, Is.EqualTo(2));
            Assert.That(_fake.InsertCount, Is.EqualTo(1));
        }

        #region 条码校验（CHKBAR_CODE：原来在扫码步骤里做，现在跟上传一起做）

        [Test]
        public void 条码校验_默认取第4段条码并带站别工号()
        {
            var step = CreateValidStep();

            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True);

            BarcodeCall check = _fake.BarcodeCalls.Single();
            Assert.That(check.Barcode, Is.EqualTo("O4769455"), "默认取第 4 段 INTERNAL_SR（单体条码）");
            Assert.That(check.StationEmp, Is.EqualTo("16521807605"), "校验值同样是站别+工号");
            Assert.That(_fake.BasicInfos.Count, Is.EqualTo(1), "条码校验前先写基础信息");
            Assert.That(_fake.InsertCount, Is.EqualTo(1));
            Assert.That(string.Join(">", _fake.Sequence), Is.EqualTo("open>basic>check>insert"),
                "顺序：open → 写基础资料 → 校验条码 → 上传");
        }

        [Test]
        public void 条码校验_业务卡控时跳过并照常上传()
        {
            var step = CreateValidStep();
            _fake.EnqueueCheck(Ok("0}C038-MOI未掃掃完,不可以測試."));

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.True, "条码校验失败不阻断上传");
            Assert.That(step.IsError, Is.False);
            Assert.That(_fake.BasicInfos.Count, Is.EqualTo(1), "基础资料在条码校验之前已写好");
            Assert.That(_fake.InsertCount, Is.EqualTo(1), "条码没过也照常上传");
            Assert.That(string.Join(">", _fake.Sequence), Is.EqualTo("open>basic>check>insert"));
        }

        [Test]
        public void 条码校验_内部异常重试一次后继续()
        {
            var step = CreateValidStep();
            _fake.EnqueueCheck(Ok("2}調用函數CHKBAR_CODE錯誤 請重新調用此函數"), Ok("1"));

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.True);
            Assert.That(_fake.BarcodeCalls.Count, Is.EqualTo(2));
            Assert.That(_fake.InsertCount, Is.EqualTo(1));
        }

        [Test]
        public void 条码校验_可以关闭()
        {
            var step = CreateValidStep();
            step.CheckBarcode = false;

            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True);
            Assert.That(_fake.BarcodeCalls.Count, Is.EqualTo(0));
            Assert.That(_fake.InsertCount, Is.EqualTo(1));
        }

        [Test]
        public void 条码校验_条码来源段可以改()
        {
            var step = CreateValidStep();
            step.BarcodeRowIndex = AcbelInsertDataSpec.ByName("OUT_BARCODE").Index;

            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True);
            Assert.That(_fake.BarcodeCalls.Single().Barcode, Is.EqualTo("FSC007A047H1GB2116000136"),
                "改成外控条码段后就取那一段的值");
        }

        [Test]
        public void 条码校验_条码为空时跳过校验照常上传()
        {
            var step = CreateValidStep();
            step.BarcodeRowIndex = AcbelInsertDataSpec.ByName("OUT_BARCODE").Index;
            step.OptionalRows.First(r => r.Index == step.BarcodeRowIndex).Text = string.Empty;

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.True, "条码为空只跳过校验，不阻断上传");
            Assert.That(_fake.BarcodeCalls.Count, Is.EqualTo(0), "空条码不送去校验");
            Assert.That(_fake.InsertCount, Is.EqualTo(1));
        }

        [Test]
        public void 条码校验_内部异常两次都失败时跳过上传()
        {
            var step = CreateValidStep();
            _fake.EnqueueCheck(Ok("2}調用函數CHKBAR_CODE錯誤 請重新調用此函數"),
                Ok("2}調用函數CHKBAR_CODE錯誤 請重新調用此函數"));

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.True);
            Assert.That(_fake.BarcodeCalls.Count, Is.EqualTo(2), "2} 只重试一次");
            Assert.That(_fake.InsertCount, Is.EqualTo(1), "重试后仍失败就跳过，继续上传");
        }

        [Test]
        public void 条码校验_桥接不可用时重新打开数据库再上传()
        {
            var step = CreateValidStep();
            _fake.EnqueueCheck(new AcbelCallResult { TransportOk = false, Error = "桥接进程已退出" });

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.True, "条码校验时桥接挂了不阻断，重新连库后继续上传");
            Assert.That(_fake.OpenCount, Is.EqualTo(2), "连接缓存作废后重新 open 一次");
            Assert.That(_fake.DisposeCount, Is.EqualTo(1), "旧的桥接通道被释放");
            Assert.That(_fake.InsertCount, Is.EqualTo(1));
        }

        [Test]
        public void 条码校验_默认开启且默认取第4段()
        {
            var step = new AcbelUploadStep("AcbelUpload_1");

            Assert.That(step.CheckBarcode, Is.True);
            Assert.That(step.BarcodeRowIndex, Is.EqualTo(AcbelUploadStep.DefaultBarcodeRowIndex));
            Assert.That(AcbelInsertDataSpec.ByIndex(step.BarcodeRowIndex).Name, Is.EqualTo("INTERNAL_SR"));
        }

        #endregion

        [Test]
        public void 业务卡控_0开头判失败并带错误说明()
        {
            var step = CreateValidStep();
            _fake.EnqueueInsert(Ok("0}B006-INTERNAL_SR 不存在"));

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.False);
            Assert.That(step.IsTrue, Is.False);
            Assert.That(step.ErrorMessage, Does.Contain("B006"));
            Assert.That(step.LastResult.ErrorMessage, Does.Contain("B006"));
            Assert.That(_fake.InsertCount, Is.EqualTo(1));
        }

        [Test]
        public void 内部异常_2开头重试一次后成功()
        {
            var step = CreateValidStep();
            _fake.EnqueueInsert(Ok("2}內部異常"), Ok("1"));

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.True);
            Assert.That(step.IsTrue, Is.True);
            Assert.That(_fake.InsertCount, Is.EqualTo(2));
            Assert.That(_fake.Payloads[0], Is.EqualTo(_fake.Payloads[1]));
        }

        [Test]
        public void 内部异常_2开头重试一次后仍失败()
        {
            var step = CreateValidStep();
            _fake.EnqueueInsert(Ok("2}內部異常"), Ok("2}仍然失敗"));

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.False);
            Assert.That(_fake.InsertCount, Is.EqualTo(2));
            Assert.That(step.ErrorMessage, Does.Contain("2}"));
        }

        [Test]
        public void 桥接运输失败时判失败不抛异常()
        {
            var step = CreateValidStep();
            _fake.EnqueueInsert(new AcbelCallResult { TransportOk = false, Error = "桥接进程已退出" });

            bool ok = step.RunAsync().GetAwaiter().GetResult();

            Assert.That(ok, Is.False);
            Assert.That(step.ErrorMessage, Does.Contain("桥接进程已退出"));
        }

        #endregion

        #region 详细日志（上传摘要：知道到底传了什么）

        [Test]
        public void 上传成功时摘要含27段上传内容与各次返回码()
        {
            var step = CreateValidStep();

            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True);

            string detail = step.LastUploadDetail;
            Assert.That(detail, Is.Not.Null.And.Not.Empty);
            Assert.That(detail, Does.Contain("校验通过"));
            Assert.That(detail, Does.Contain("程式文件 LASER_1.PRG"), "镭雕程式文件名也要记");
            Assert.That(detail, Does.Contain("上传内容"));
            Assert.That(detail, Does.Contain("1.PASS/FAIL=PASS"));
            Assert.That(detail, Does.Contain("4.INTERNAL_SR=O4769455"));
            Assert.That(detail, Does.Contain("5.MO_NO=HE47H1G001H18163"));
            Assert.That(detail, Does.Contain("基础信息 工单=HE47H1G001H18163"));
            Assert.That(detail, Does.Contain("线别=H18"));
            Assert.That(detail, Does.Contain("条码校验 条码=O4769455"));
            Assert.That(detail, Does.Contain("上传返回 1"));
        }

        [Test]
        public void 试运行摘要写明只校验不写库()
        {
            var step = CreateValidStep();
            step.DryRun = true;

            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True);

            Assert.That(step.LastUploadDetail, Does.Contain("试运行"));
            Assert.That(step.LastUploadDetail, Does.Contain("上传内容"));
            Assert.That(step.LastUploadDetail, Does.Not.Contain("上传返回"));
        }

        [Test]
        public void 数据库连不上时摘要仍记下要传的内容()
        {
            var step = CreateValidStep();
            _fake.OpenResult = Ok("0}數據庫無法連接");

            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.False);

            Assert.That(step.LastUploadDetail, Does.Contain("上传内容"), "连不上库也要知道本来要传什么");
            Assert.That(step.LastUploadDetail, Does.Contain("4.INTERNAL_SR=O4769455"));
            Assert.That(step.LastUploadDetail, Does.Contain("数据库连接失败"));
        }

        [Test]
        public void 业务卡控时摘要带厂商返回码()
        {
            var step = CreateValidStep();
            _fake.EnqueueInsert(Ok("0}B006-線別錯誤"));

            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.False);

            Assert.That(step.LastUploadDetail, Does.Contain("上传返回 0}B006-線別錯誤"));
        }

        [Test]
        public void 校验失败时摘要仍列出上传内容()
        {
            var step = CreateValidStep();
            step.RequiredRows.First(r => r.Index == AcbelInsertDataSpec.ByName("INTERNAL_SR").Index).Text = string.Empty;

            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.False);

            Assert.That(step.LastUploadDetail, Does.Contain("校验失败"));
            Assert.That(step.LastUploadDetail, Does.Contain("上传内容"));
            Assert.That(step.LastUploadDetail, Does.Contain("5.MO_NO=HE47H1G001H18163"));
        }

        [Test]
        public void 上传内容按段名展开且跳过空段()
        {
            string payload = new AcbelInsertDataBuilder()
                .SetResult(true)
                .Set("INTERNAL_SR", "SN1")
                .Set("MO_NO", "MO1")
                .Set("STATION", "165")
                .Set("LINE_NAME", "H18")
                .Set("START_TIME", "140735")
                .Set("END_TIME", "140846")
                .Set("TEST_DATE", "20210520")
                .Set("UPD_USER", "21807605")
                .Build();

            string text = AcbelUploadStep.DescribeUploadData(payload);

            Assert.That(text, Does.Contain("1.PASS/FAIL=PASS"));
            Assert.That(text, Does.Contain("4.INTERNAL_SR=SN1"));
            Assert.That(text, Does.Not.Contain("2.FAIL REASON"), "空的选填段不列出");
        }

        [Test]
        public void 上次执行的上传摘要不会残留到本次()
        {
            var step = CreateValidStep();
            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True);
            Assert.That(step.LastUploadDetail, Does.Contain("上传返回 1"));

            step.DryRun = true;
            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True);

            Assert.That(step.LastUploadDetail, Does.Not.Contain("上传返回"), "每次执行都重写摘要");
        }

        #endregion

        #region 引用解析

        [Test]
        public void 引用_执行结果按PASS与FAIL()
        {
            var step = new AcbelUploadStep("t") { WaitTime = 0 };
            var row = new AcbelUploadRow { Index = 1 };
            var uid = Guid.NewGuid();
            row.SetReference(uid, AcbelReferenceKind.ExecutionResult);

            StepExecutionContext.Instance.SetResultByUid(uid, new StepExecutionResult { IsTrue = true, ExecutedAt = DateTime.Now });
            Assert.That(row.IsReferenced, Is.True);
            Assert.That(step.ResolveRowValue(row), Is.EqualTo("PASS"));

            StepExecutionContext.Instance.SetResultByUid(uid, new StepExecutionResult { IsTrue = false, ExecutedAt = DateTime.Now.AddSeconds(1) });
            Assert.That(step.ResolveRowValue(row), Is.EqualTo("FAIL"));
        }

        [Test]
        public void 引用_OCR文本与直接获取文本()
        {
            var step = new AcbelUploadStep("t") { WaitTime = 0 };
            var uid = Guid.NewGuid();

            var ocrRow = new AcbelUploadRow { Index = 4 };
            ocrRow.SetReference(uid, AcbelReferenceKind.OcrText);
            var directRow = new AcbelUploadRow { Index = 5 };
            directRow.SetReference(uid, AcbelReferenceKind.DirectText);

            StepExecutionContext.Instance.SetResultByUid(uid, new StepExecutionResult
            {
                IsTrue = true,
                OCRText = "ABC123",
                TextSource = "OCR",
                ExecutedAt = DateTime.Now
            });
            Assert.That(step.ResolveRowValue(ocrRow), Is.EqualTo("ABC123"));
            Assert.That(step.ResolveRowValue(directRow), Is.EqualTo(string.Empty));

            StepExecutionContext.Instance.SetResultByUid(uid, new StepExecutionResult
            {
                IsTrue = true,
                OCRText = "XYZ",
                TextSource = "Direct",
                ExecutedAt = DateTime.Now.AddSeconds(1)
            });
            Assert.That(step.ResolveRowValue(ocrRow), Is.EqualTo(string.Empty));
            Assert.That(step.ResolveRowValue(directRow), Is.EqualTo("XYZ"));

            StepExecutionContext.Instance.SetResultByUid(uid, new StepExecutionResult
            {
                IsTrue = true,
                OCRText = "LEGACY",
                TextSource = null,
                ExecutedAt = DateTime.Now.AddSeconds(2)
            });
            Assert.That(step.ResolveRowValue(ocrRow), Is.EqualTo("LEGACY"), "旧数据 TextSource 为空按 OCR 处理");
            Assert.That(step.ResolveRowValue(directRow), Is.EqualTo(string.Empty));
        }

        [Test]
        public void 引用_步骤未执行过时取空串()
        {
            var step = new AcbelUploadStep("t") { WaitTime = 0 };
            var row = new AcbelUploadRow { Index = 4 };
            row.SetReference(Guid.NewGuid(), AcbelReferenceKind.OcrText);

            Assert.That(step.ResolveRowValue(row), Is.EqualTo(string.Empty));
        }

        [Test]
        public void 引用_清除后恢复原来的固定文本()
        {
            var row = new AcbelUploadRow { Index = 1, Text = "固定值" };
            row.SetReference(Guid.NewGuid(), AcbelReferenceKind.OcrText);

            Assert.That(row.IsReferenced, Is.True);
            Assert.That(row.Text, Is.EqualTo("固定值"));

            row.ClearReferenceCommand.Execute(null);

            Assert.That(row.IsReferenced, Is.False);
            Assert.That(row.Text, Is.EqualTo("固定值"));
        }

        [Test]
        public void 引用_步骤开始与结束时间按HHmmss()
        {
            var step = new AcbelUploadStep("t") { WaitTime = 0 };
            var uid = Guid.NewGuid();
            var startRow = new AcbelUploadRow { Index = 8 };   // START_TIME
            startRow.SetReference(uid, AcbelReferenceKind.StepStartTime);
            var endRow = new AcbelUploadRow { Index = 9 };     // END_TIME
            endRow.SetReference(uid, AcbelReferenceKind.StepEndTime);

            StepExecutionContext.Instance.SetResultByUid(uid, new StepExecutionResult
            {
                IsTrue = true,
                ExecutionTimeMs = 5000,
                ExecutedAt = new DateTime(2026, 1, 2, 14, 7, 35)
            });

            Assert.That(step.ResolveRowValue(startRow), Is.EqualTo("140730"), "开始时间 = 结束时间 - 耗时");
            Assert.That(step.ResolveRowValue(endRow), Is.EqualTo("140735"));
        }

        [Test]
        public void 引用_步骤时间未执行过时取空串()
        {
            var step = new AcbelUploadStep("t") { WaitTime = 0 };
            var row = new AcbelUploadRow { Index = 8 };
            row.SetReference(Guid.NewGuid(), AcbelReferenceKind.StepEndTime);

            Assert.That(step.ResolveRowValue(row), Is.EqualTo(string.Empty));
        }

        #endregion

        #region 引用值按段要求格式归一 / 运行时日期

        [Test]
        public void 引用OCR文本_按日期段格式归一()
        {
            var step = CreateValidStep();
            var uid = Guid.NewGuid();
            StepExecutionContext.Instance.SetResultByUid(uid, new StepExecutionResult
            {
                IsTrue = true,
                OCRText = "2026-11-19",
                ExecutedAt = DateTime.Now
            });

            var dateRow = step.RequiredRows.First(r => r.Index == AcbelInsertDataSpec.ByName("TEST_DATE").Index);
            dateRow.SetReference(uid, AcbelReferenceKind.OcrText);

            Assert.That(step.ResolveRowValue(dateRow), Is.EqualTo("20261119"));
            Assert.That(step.ValidateUploadData().IsValid, Is.True, "归一后的日期应通过字段规范校验");
        }

        [Test]
        public void 引用OCR文本_按时间段格式归一()
        {
            var step = CreateValidStep();
            var uid = Guid.NewGuid();
            StepExecutionContext.Instance.SetResultByUid(uid, new StepExecutionResult
            {
                IsTrue = true,
                OCRText = "14:07:35",
                ExecutedAt = DateTime.Now
            });

            var startRow = step.RequiredRows.First(r => r.Index == AcbelInsertDataSpec.ByName("START_TIME").Index);
            startRow.SetReference(uid, AcbelReferenceKind.OcrText);

            Assert.That(step.ResolveRowValue(startRow), Is.EqualTo("140735"));
        }

        [Test]
        public void 固定文本也按段格式归一()
        {
            var step = CreateValidStep();
            var startRow = step.RequiredRows.First(r => r.Index == AcbelInsertDataSpec.ByName("START_TIME").Index);
            var dateRow = step.RequiredRows.First(r => r.Index == AcbelInsertDataSpec.ByName("TEST_DATE").Index);

            startRow.Text = "9:05:03";
            dateRow.Text = "2026/11/19";

            Assert.That(step.ResolveRowValue(startRow), Is.EqualTo("090503"));
            Assert.That(step.ResolveRowValue(dateRow), Is.EqualTo("20261119"));
            Assert.That(step.ValidateUploadData().IsValid, Is.True);
        }

        [Test]
        public void 结果段归一为PASS或FAIL()
        {
            var step = CreateValidStep();
            var resultRow = step.RequiredRows.First(r => r.Index == 1);

            resultRow.Text = "true";
            Assert.That(step.ResolveRowValue(resultRow), Is.EqualTo("PASS"));

            resultRow.Text = "NG";
            Assert.That(step.ResolveRowValue(resultRow), Is.EqualTo("FAIL"));

            resultRow.Text = "PASS";
            Assert.That(step.ResolveRowValue(resultRow), Is.EqualTo("PASS"));
        }

        [Test]
        public void 引用运行时日期_按日期段填当天日期()
        {
            var step = CreateValidStep();
            var dateRow = step.RequiredRows.First(r => r.Index == AcbelInsertDataSpec.ByName("TEST_DATE").Index);

            string before = DateTime.Now.ToString("yyyyMMdd");
            dateRow.SetReference(Guid.Empty, AcbelReferenceKind.RunNow);
            string actual = step.ResolveRowValue(dateRow);
            string after = DateTime.Now.ToString("yyyyMMdd");

            Assert.That(dateRow.IsReferenced, Is.True, "运行时日期不需要来源步骤");
            Assert.That(actual, Is.AnyOf(before, after), "应填程序运行当天的日期 yyyyMMdd");
            Assert.That(actual.Length, Is.EqualTo(8));
        }

        [Test]
        public void 引用运行时日期_按时间段填HHmmss()
        {
            var step = CreateValidStep();
            var startRow = step.RequiredRows.First(r => r.Index == AcbelInsertDataSpec.ByName("START_TIME").Index);

            startRow.SetReference(Guid.Empty, AcbelReferenceKind.RunNow);
            string actual = step.ResolveRowValue(startRow);

            Assert.That(actual.Length, Is.EqualTo(6));
            Assert.That(int.Parse(actual.Substring(0, 2)), Is.InRange(0, 23));
        }

        [Test]
        public void 引用运行时日期_可以清除()
        {
            var step = CreateValidStep();
            var dateRow = step.RequiredRows.First(r => r.Index == AcbelInsertDataSpec.ByName("TEST_DATE").Index);

            dateRow.SetReference(Guid.Empty, AcbelReferenceKind.RunNow);
            dateRow.ClearReference();

            Assert.That(dateRow.IsReferenced, Is.False);
            Assert.That(step.ResolveRowValue(dateRow), Is.EqualTo(dateRow.Text));
        }

        [Test]
        public void 引用菜单_含程序运行时选项()
        {
            var row = new AcbelUploadRow { Index = AcbelInsertDataSpec.ByName("TEST_DATE").Index };

            var runNode = row.MenuNodes.FirstOrDefault(n => n.Children.Any(c => c.Kind == AcbelReferenceKind.RunNow));
            Assert.That(runNode, Is.Not.Null, "「▾」菜单里要有「程序运行时」分组");

            var leaf = runNode.Children.First(c => c.Kind == AcbelReferenceKind.RunNow);
            leaf.Command.Execute(null);

            Assert.That(row.RefKind, Is.EqualTo(AcbelReferenceKind.RunNow));
            Assert.That(row.RefStepUid, Is.Null, "运行时日期不需要来源步骤");
            Assert.That(row.IsReferenced, Is.True);
            Assert.That(row.ReferenceLabel, Is.Not.Empty);
            Assert.That(row.MenuNodes.Last().Header, Is.Not.Empty, "最后一项仍是清除引用");
        }

        [Test]
        public void 有来源步骤的引用_缺少步骤时不算引用()
        {
            var row = new AcbelUploadRow { Index = 4, Text = "SN1" };

            row.SetReference(Guid.Empty, AcbelReferenceKind.OcrText);

            Assert.That(row.IsReferenced, Is.False, "有来源步骤的种类必须给出步骤");
            Assert.That(row.Text, Is.EqualTo("SN1"));
        }

        [Test]
        public void 字段行按规范生成_9必填_18选填()
        {
            var step = new AcbelUploadStep("t");

            Assert.That(step.RequiredRows.Count, Is.EqualTo(9));
            Assert.That(step.OptionalRows.Count, Is.EqualTo(18));
            Assert.That(step.RequiredRows.All(r => r.IsRequired), Is.True);
            Assert.That(step.OptionalRows.All(r => !r.IsRequired), Is.True);
            Assert.That(step.RequiredRows.Select(r => r.Name).SequenceEqual(AcbelInsertDataSpec.RequiredFields.Select(f => f.Name)), Is.True);
            Assert.That(step.RequiredRows.Select(r => r.Index).SequenceEqual(step.RequiredRows.Select(r => r.Index).OrderBy(i => i)), Is.True);
        }

        #endregion

        #region 克隆与序列化

        [Test]
        public void Clone_深拷贝且互相独立()
        {
            var step = CreateValidStep();
            step.DryRun = true;
            step.RequiredRows.First(r => r.Index == 1).SetReference(Guid.NewGuid(), AcbelReferenceKind.ExecutionResult);

            var clone = (AcbelUploadStep)step.Clone();

            Assert.That(clone, Is.Not.SameAs(step));
            Assert.That(clone.Name, Is.EqualTo(step.Name));
            Assert.That(clone.DryRun, Is.True);
            Assert.That(clone.Uid, Is.Not.EqualTo(step.Uid));
            Assert.That(clone.RequiredRows.Count, Is.EqualTo(9));
            Assert.That(clone.OptionalRows.Count, Is.EqualTo(18));
            Assert.That(clone.RequiredRows[0], Is.Not.SameAs(step.RequiredRows[0]));
            Assert.That(clone.RequiredRows[0].RefKind, Is.EqualTo(AcbelReferenceKind.ExecutionResult));
            Assert.That(clone.ProgramFileRow.Text, Is.EqualTo(ProgramFile));
            Assert.That(clone.RequiredRows[0].OwnerUid, Is.EqualTo(clone.Uid), "新步骤的行不得指向原步骤");

            string original = step.RequiredRows[1].Text;
            clone.RequiredRows[1].Text = "改过的值";
            Assert.That(step.RequiredRows[1].Text, Is.EqualTo(original));
        }

        [Test]
        public void steps_json_往返序列化()
        {
            var step = CreateValidStep();
            step.Description = "上传测试";
            step.DryRun = true;
            var refUid = Guid.NewGuid();
            step.RequiredRows.First(r => r.Index == 1).SetReference(refUid, AcbelReferenceKind.ExecutionResult);
            StepExecutionContext.Instance.SetResultByUid(refUid, new StepExecutionResult { IsTrue = true, ExecutedAt = DateTime.Now });

            var steps = new ObservableCollection<AutomationStepBase> { step };
            string filePath = Path.Combine(Path.GetTempPath(), "acbel_upload_step_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                StepsFile.SaveStepsToJson(steps, filePath);
                Assert.That(File.Exists(filePath), Is.True);

                ObservableCollection<AutomationStepBase> loaded = StepsFile.LoadStepsFromJson(filePath);
                Assert.That(loaded.Count, Is.EqualTo(1));

                var back = loaded[0] as AcbelUploadStep;
                Assert.That(back, Is.Not.Null);
                Assert.That(back.Type, Is.EqualTo(StepType.AcbelUpload));
                Assert.That(back.Name, Is.EqualTo(step.Name));
                Assert.That(back.Description, Is.EqualTo("上传测试"));
                Assert.That(back.DryRun, Is.True);
                Assert.That(back.CheckBarcode, Is.EqualTo(step.CheckBarcode));
                Assert.That(back.BarcodeRowIndex, Is.EqualTo(step.BarcodeRowIndex));
                Assert.That(back.RequiredRows.Count, Is.EqualTo(9));
                Assert.That(back.OptionalRows.Count, Is.EqualTo(18));
                Assert.That(back.ProgramFileRow, Is.Not.Null);
                Assert.That(back.ProgramFileRow.Text, Is.EqualTo(ProgramFile));
                Assert.That(back.RequiredRows[0].RefStepUid, Is.EqualTo(refUid));
                Assert.That(back.RequiredRows[0].RefKind, Is.EqualTo(AcbelReferenceKind.ExecutionResult));
                Assert.That(back.BuildUploadData(), Is.EqualTo(step.BuildUploadData()));
                Assert.That(back.ValidateUploadData().IsValid, Is.True);
            }
            finally
            {
                if (File.Exists(filePath))
                    File.Delete(filePath);
            }
        }

        #endregion

        #region 上传系统切换

        [Test]
        public void 上传系统_用户输入选择新系统_按新系统口径判定并记录()
        {
            var step = CreateValidStep();
            Guid inputUid = Guid.NewGuid();
            step.UploadSystem = AcbelSystem.Legacy;
            step.UploadSystemRefStepUid = inputUid;
            step.UploadSystemRefFieldName = "上传系统";
            StepExecutionContext.Instance.SetUserInput(inputUid, new[]
            {
                new UserInputField { Name = "上传系统", Value = "新系统（MAS/MES）" }
            });
            _fake.OpenResult = Ok("PC_CALL_DB_OPEN_OK");
            _fake.EnqueueInsert(Ok("1"));

            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True, step.ErrorMessage);
            Assert.That(_fake.OpenCount, Is.EqualTo(1));
            Assert.That(_fake.InsertCount, Is.EqualTo(1));
            Assert.That(step.LastUploadDetail, Does.Contain("上传系统=新系统（MAS/MES）"));
        }

        [Test]
        public void 上传系统_用户输入为空或无法识别时拒绝上传且不调用桥接()
        {
            foreach (string value in new[] { "", "未知系统" })
            {
                AcbelUploadStep.ResetChannelCacheForTests();
                _fake = new FakeAcbelChannel();
                AcbelUploadStep.ChannelFactory = () => _fake;
                var step = CreateValidStep();
                Guid inputUid = Guid.NewGuid();
                step.UploadSystemRefStepUid = inputUid;
                step.UploadSystemRefFieldName = "上传系统";
                StepExecutionContext.Instance.SetUserInput(inputUid, new[]
                {
                    new UserInputField { Name = "上传系统", Value = value }
                });

                bool ok = step.RunAsync().GetAwaiter().GetResult();

                Assert.That(ok, Is.False, "值=" + value);
                Assert.That(_fake.OpenCount, Is.EqualTo(0), "系统无效时不应连接任何库：" + value);
                Assert.That(_fake.InsertCount, Is.EqualTo(0));
                Assert.That(step.LastUploadDetail, Does.Contain("上传系统"));
            }
        }

        [Test]
        public void 上传系统_切换目标时重建桥接通道不复用上一套连接()
        {
            var step = CreateValidStep();
            Guid inputUid = Guid.NewGuid();
            step.UploadSystemRefStepUid = inputUid;
            step.UploadSystemRefFieldName = "上传系统";
            StepExecutionContext.Instance.SetUserInput(inputUid, "上传系统", "旧系统");
            _fake.OpenResult = Ok("database");
            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True, step.ErrorMessage);
            Assert.That(_fake.OpenCount, Is.EqualTo(1));

            StepExecutionContext.Instance.SetUserInput(inputUid, "上传系统", "新系统");
            _fake.OpenResult = Ok("PC_CALL_DB_OPEN_OK");
            Assert.That(step.RunAsync().GetAwaiter().GetResult(), Is.True, step.ErrorMessage);
            Assert.That(_fake.OpenCount, Is.EqualTo(2), "切换系统后应重新 open");
            Assert.That(_fake.DisposeCount, Is.GreaterThanOrEqualTo(1), "切系统时应释放旧桥接通道");
        }

        #endregion
    }
}
