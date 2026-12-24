using NUnit.Framework;
using ShaoLu.Models;
using ShaoLu.Services.Upload;
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NUnitTest
{
    [TestFixture]
    public class LogUploadTests
    {
        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "ShaoLuUploadTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            UploadDiagnostics.DirectoryOverride = _tempDir;
        }

        [TearDown]
        public void TearDown()
        {
            UploadDiagnostics.DirectoryOverride = null;
            try
            {
                SQLiteConnection.ClearAllPools();
                if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
            }
            catch
            {
                // 临时目录清理失败不影响测试结论
            }
        }

        private UploadOutbox NewOutbox()
        {
            var outbox = new UploadOutbox(Path.Combine(_tempDir, "outbox.db"));
            outbox.Initialize();
            return outbox;
        }

        private static OutboxRecord Record(string id, string payload = "{\"x\":1}")
            => new OutboxRecord
            {
                EventId = id,
                Type = "program-log",
                OccurredAt = "2026-12-24T10:00:00.0000000+08:00",
                Level = "Info",
                PayloadJson = payload,
            };

        [Test]
        public void 待发队列_同一事件只入队一次_成功后删除()
        {
            using var outbox = NewOutbox();
            Assert.That(outbox.Enqueue(Record("e1")), Is.True);
            Assert.That(outbox.Enqueue(Record("e1")), Is.False);
            Assert.That(outbox.CountPending(), Is.EqualTo(1));

            var pending = outbox.GetPending(10);
            Assert.That(pending.Count, Is.EqualTo(1));
            Assert.That(pending[0].EventId, Is.EqualTo("e1"));
            Assert.That(pending[0].Type, Is.EqualTo("program-log"));

            outbox.ApplyResults(new[]
            {
                new UploadRecordResult { EventId = "e1", Status = "accepted" },
            });
            Assert.That(outbox.CountPending(), Is.EqualTo(0));
        }

        [Test]
        public void 待发队列_服务端拒绝的记录不再重试()
        {
            using var outbox = NewOutbox();
            outbox.Enqueue(Record("bad"));
            outbox.Enqueue(Record("good"));

            outbox.ApplyResults(new[]
            {
                new UploadRecordResult { EventId = "bad", Status = "rejected", Error = "occurredAt 格式错误" },
                new UploadRecordResult { EventId = "good", Status = "duplicate" },
            });

            Assert.That(outbox.CountPending(), Is.EqualTo(0));
            Assert.That(outbox.CountRejected(), Is.EqualTo(1));
            Assert.That(outbox.Enqueue(Record("bad")), Is.False, "已拒绝的 EventId 不应重新入队");
        }

        [Test]
        public void 待发队列_超过上限时丢弃最旧的记录()
        {
            using var outbox = NewOutbox();
            string payload = "{\"x\":\"" + new string('a', 100) + "\"}";
            for (int i = 0; i < 5; i++) outbox.Enqueue(Record("e" + i, payload));

            int dropped = outbox.TrimToLimit(250);
            Assert.That(dropped, Is.GreaterThan(0));
            var remaining = outbox.GetPending(10);
            Assert.That(remaining.Count, Is.LessThan(5));
            Assert.That(remaining.Select(r => r.EventId), Does.Not.Contain("e0"), "最旧的记录应先被丢弃");
            Assert.That(remaining.Sum(r => Encoding.UTF8.GetByteCount(r.PayloadJson)), Is.LessThanOrEqualTo(250));
        }

        [Test]
        public void 程序日志_增量采集且不重复()
        {
            string logDir = Path.Combine(_tempDir, "logs");
            Directory.CreateDirectory(logDir);
            string file = Path.Combine(logDir, "2026-12-24.log");
            File.WriteAllText(file,
                "2026-12-24 10:00:00.123 | INFO | ShaoLu.Test | 第一条" + Environment.NewLine +
                "2026-12-24 10:00:01.456 | WARN | ShaoLu.Test | 第二条" + Environment.NewLine,
                new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1));

            using var outbox = NewOutbox();
            var collector = new ProgramLogCollector(outbox, logDir);
            Assert.That(collector.Collect(), Is.EqualTo(2));
            Assert.That(collector.Collect(), Is.EqualTo(0), "没有新内容时不应重复入队");

            var pending = outbox.GetPending(10);
            Assert.That(pending.Count, Is.EqualTo(2));
            Assert.That(pending.All(r => r.Type == "program-log"), Is.True);
            Assert.That(pending[0].Level, Is.EqualTo("INFO"));
            Assert.That(pending[0].OccurredAt, Does.StartWith("2026-12-24T10:00:00"));
            using (var doc = JsonDocument.Parse(pending[0].PayloadJson))
            {
                Assert.That(doc.RootElement.GetProperty("file").GetString(), Is.EqualTo("2026-12-24.log"));
                Assert.That(doc.RootElement.GetProperty("lineNumber").GetInt64(), Is.EqualTo(1));
                Assert.That(doc.RootElement.GetProperty("message").GetString(), Is.EqualTo("第一条"));
            }

            File.AppendAllText(file,
                "2026-12-24 10:00:02.000 | ERROR | ShaoLu.Test | 第三条" + Environment.NewLine,
                new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1));
            Assert.That(collector.Collect(), Is.EqualTo(1));
            Assert.That(outbox.CountPending(), Is.EqualTo(3));
        }

        [Test]
        public void 程序日志_多行异常等文件空闲后合并为一条()
        {
            string logDir = Path.Combine(_tempDir, "logs");
            Directory.CreateDirectory(logDir);
            string file = Path.Combine(logDir, "2026-12-24.log");
            File.WriteAllText(file,
                "2026-12-24 10:00:00.123 | ERROR | ShaoLu.Test | 出错了" + Environment.NewLine +
                "   at Foo.Bar()" + Environment.NewLine,
                new UTF8Encoding(false));

            using var outbox = NewOutbox();
            var collector = new ProgramLogCollector(outbox, logDir, TimeSpan.FromSeconds(5));
            Assert.That(collector.Collect(), Is.EqualTo(0), "文件刚写入时最后一条先不发送");

            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1));
            Assert.That(collector.Collect(), Is.EqualTo(1));
            var pending = outbox.GetPending(10);
            Assert.That(pending.Count, Is.EqualTo(1));
            using var doc = JsonDocument.Parse(pending[0].PayloadJson);
            Assert.That(doc.RootElement.GetProperty("message").GetString(), Does.Contain("at Foo.Bar()"));
            Assert.That(collector.Collect(), Is.EqualTo(0));
        }

        [Test]
        public void 执行记录_按表增量读取并生成事件()
        {
            string dbPath = Path.Combine(_tempDir, "execution_log.db");
            using (var connection = new SQLiteConnection("Data Source=" + dbPath + ";Version=3;"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = @"
CREATE TABLE step_execution_log (Id INTEGER PRIMARY KEY AUTOINCREMENT, StepUid TEXT, StepFileName TEXT, StepName TEXT,
 InputText TEXT, OCRText TEXT, ExecutionTimeMs REAL, IsTrue INTEGER, Similarity REAL, ThreadName TEXT, TextSource TEXT,
 ErrorMessage TEXT, ExecutedAt TEXT, Details TEXT);
CREATE TABLE StepLog_Project_abc (Id INTEGER PRIMARY KEY AUTOINCREMENT, StepUid TEXT, StepFileName TEXT, StepName TEXT,
 InputText TEXT, OCRText TEXT, ExecutionTimeMs REAL, IsTrue INTEGER, Similarity REAL, ThreadName TEXT, TextSource TEXT,
 ErrorMessage TEXT, ExecutedAt TEXT, Details TEXT);
INSERT INTO step_execution_log (StepUid, StepFileName, StepName, InputText, IsTrue, ExecutedAt)
 VALUES ('u1', 'main', '扫码', 'ABC', 1, '2026-12-24 10:00:00.123');
INSERT INTO StepLog_Project_abc (StepUid, StepFileName, StepName, InputText, IsTrue, ErrorMessage, ExecutedAt)
 VALUES ('u2', 'Project', '上传', 'XYZ', 0, '失败了', '2026-12-24 10:00:01.000');";
                command.ExecuteNonQuery();
            }

            using var outbox = NewOutbox();
            var collector = new ExecutionLogCollector(outbox, dbPath);
            Assert.That(collector.Collect(), Is.EqualTo(2));
            Assert.That(collector.Collect(), Is.EqualTo(0));

            var pending = outbox.GetPending(10);
            Assert.That(pending.Count, Is.EqualTo(2));
            Assert.That(pending.All(r => r.Type == "execution-log"), Is.True);
            Assert.That(pending.All(r => r.EventId.StartsWith("ex-")), Is.True);
            var upload = pending.Single(r => r.Level == "Error");
            using (var doc = JsonDocument.Parse(upload.PayloadJson))
            {
                Assert.That(doc.RootElement.GetProperty("stepName").GetString(), Is.EqualTo("上传"));
                Assert.That(doc.RootElement.GetProperty("errorMessage").GetString(), Is.EqualTo("失败了"));
                Assert.That(doc.RootElement.GetProperty("table").GetString(), Is.EqualTo("StepLog_Project_abc"));
            }

            using (var connection = new SQLiteConnection("Data Source=" + dbPath + ";Version=3;"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO step_execution_log (StepUid, StepFileName, StepName, InputText, IsTrue, ExecutedAt) VALUES ('u3','main','点击','OK',1,'2026-12-24 10:00:02.000');";
                command.ExecuteNonQuery();
            }
            Assert.That(collector.Collect(), Is.EqualTo(1));
            Assert.That(outbox.CountPending(), Is.EqualTo(3));
        }

        [Test]
        public void 上传地址_内网HTTP和HTTPS都允许_不再强制Key()
        {
            var settings = new UploadSettingsModel { ServerUrl = "https://server.example:18443/", DeviceId = "dev-1" };
            Assert.That(UploadConfig.TryValidate(settings, out Uri uri, out _), Is.True);
            Assert.That(uri.AbsoluteUri, Is.EqualTo("https://server.example:18443/"));

            settings.ServerUrl = "http://server.example:18443";
            Assert.That(UploadConfig.TryValidate(settings, out _, out _), Is.True);

            settings.ServerUrl = "http://127.0.0.1:18443";
            Assert.That(UploadConfig.TryValidate(settings, out _, out _), Is.True);

            settings.ServerUrl = "https://user:pass@server.example:18443";
            Assert.That(UploadConfig.TryValidate(settings, out _, out _), Is.False);

            settings.ServerUrl = "http://server.example:18443";
            settings.DeviceId = "../bad id";
            Assert.That(UploadConfig.TryValidate(settings, out _, out _), Is.False);
        }

        [Test]
        public void 设备标识_留空时自动使用计算机名且合法()
        {
            var settings = new UploadSettingsModel { ServerUrl = "http://server.example:18443" };
            Assert.That(UploadConfig.TryValidate(settings, out _, out _), Is.True);
            string id = UploadConfig.ResolveDeviceId(settings);
            Assert.That(id, Is.Not.Empty);
            Assert.That(id, Is.EqualTo(UploadConfig.GetDefaultDeviceId()));
            Assert.That(id, Does.Match("^[A-Za-z0-9][A-Za-z0-9._-]*$"));

            settings.DeviceId = "  my-device  ";
            Assert.That(UploadConfig.ResolveDeviceId(settings), Is.EqualTo("my-device"));
        }

        [Test]
        public async Task 上传客户端_不发送鉴权头并gzip压缩_能解析逐条结果()
        {
            var handler = new FakeHandler((request, body) => JsonResponse(HttpStatusCode.OK,
                "{\"batchId\":\"b1\",\"accepted\":1,\"duplicate\":0,\"rejected\":0,\"results\":[{\"eventId\":\"e1\",\"status\":\"accepted\",\"id\":1}]}"));
            using var client = new LogUploadClient(handler);
            using var doc = JsonDocument.Parse("{\"x\":1}");
            var batch = new UploadBatchRequest
            {
                ClientId = "dev-1",
                DeviceName = "PC-01",
                AppVersion = "0.8.2.2612",
                BatchId = "b1",
                SentAt = "2026-12-24T10:00:00+08:00",
                Records = new List<UploadRecord>
                {
                    new UploadRecord
                    {
                        Type = "program-log", EventId = "e1", OccurredAt = "2026-12-24T10:00:00+08:00",
                        Level = "Info", Payload = doc.RootElement.Clone(),
                    },
                },
            };

            var response = await client.IngestAsync(new Uri("https://server.example:18443"), batch, CancellationToken.None);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            Assert.That(response.Results[0].Status, Is.EqualTo("accepted"));

            var captured = handler.Requests.Single();
            Assert.That(captured.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(captured.Uri.AbsoluteUri, Is.EqualTo("https://server.example:18443/api/v1/ingest"));
            Assert.That(captured.ApiKey, Is.Null);
            Assert.That(captured.ContentEncoding, Does.Contain("gzip"));
            string json = Decompress(captured.Body);
            Assert.That(json, Does.Contain("\"clientId\":\"dev-1\""));
            Assert.That(json, Does.Contain("\"eventId\":\"e1\""));
        }

        [Test]
        public void 上传客户端_服务端错误带状态与消息()
        {
            var handler = new FakeHandler((request, body) => JsonResponse(HttpStatusCode.Unauthorized,
                "{\"error\":\"unauthorized\",\"message\":\"服务端返回未授权\"}"));
            using var client = new LogUploadClient(handler);
            var batch = new UploadBatchRequest { ClientId = "dev-1", BatchId = "b1", Records = new List<UploadRecord>() };

            AsyncTestDelegate act = () =>
                client.IngestAsync(new Uri("https://server.example:18443"), batch, CancellationToken.None);
            var ex = Assert.ThrowsAsync<UploadHttpException>(act);
            Assert.That(ex.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(ex.ErrorCode, Is.EqualTo("unauthorized"));
            Assert.That(ex.Message, Does.Contain("服务端返回未授权"));
            Assert.That(ex.IsTransient, Is.False);
        }

        [Test]
        public async Task 上传服务_离线保留待发_恢复后补传并清空队列()
        {
            string logDir = Path.Combine(_tempDir, "logs");
            Directory.CreateDirectory(logDir);
            string file = Path.Combine(logDir, "2026-12-24.log");
            File.WriteAllText(file,
                "2026-12-24 10:00:00.123 | INFO | ShaoLu.Test | 离线期间的日志" + Environment.NewLine,
                new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1));

            bool online = false;
            var handler = new FakeHandler((request, body) =>
            {
                if (!online) throw new HttpRequestException("模拟断网");
                string json = Decompress(body);
                using var doc = JsonDocument.Parse(json);
                var results = doc.RootElement.GetProperty("records").EnumerateArray()
                    .Select(r => "{\"eventId\":\"" + r.GetProperty("eventId").GetString() + "\",\"status\":\"accepted\"}")
                    .ToList();
                return JsonResponse(HttpStatusCode.OK,
                    "{\"batchId\":\"b\",\"results\":[" + string.Join(",", results) + "]}");
            });

            var options = new UploadServiceOptions
            {
                OutboxPath = Path.Combine(_tempDir, "outbox.db"),
                ProgramLogDirectory = logDir,
                DebugLogDirectory = Path.Combine(_tempDir, "debug"),
                ExecutionLogDatabasePath = Path.Combine(_tempDir, "no-execution.db"),
                SettingsProvider = () => new UploadSettingsModel
                {
                    Enabled = true,
                    ServerUrl = "https://server.example:18443",
                    DeviceId = "dev-1",
                },
                HttpMessageHandler = handler,
            };
            using var service = new LogUploadService(options);

            AsyncTestDelegate offlineAct = () => service.ProcessOnceAsync();
            Assert.ThrowsAsync<HttpRequestException>(offlineAct);
            using (var outbox = new UploadOutbox(options.OutboxPath))
            {
                Assert.That(outbox.CountPending(), Is.EqualTo(1), "断网时记录应留在本机待发队列");
            }

            online = true;
            int delivered = await service.ProcessOnceAsync();
            Assert.That(delivered, Is.EqualTo(1));
            using (var outbox = new UploadOutbox(options.OutboxPath))
            {
                Assert.That(outbox.CountPending(), Is.EqualTo(0));
            }
            Assert.That(handler.Requests.Count, Is.EqualTo(2));
            Assert.That(handler.Requests[1].ApiKey, Is.Null);
        }

        [Test]
        public async Task 上传服务_崩溃记录入队并上传()
        {
            var handler = new FakeHandler((request, body) =>
            {
                string json = Decompress(body);
                using var doc = JsonDocument.Parse(json);
                var results = doc.RootElement.GetProperty("records").EnumerateArray()
                    .Select(r => "{\"eventId\":\"" + r.GetProperty("eventId").GetString() + "\",\"status\":\"accepted\"}")
                    .ToList();
                return JsonResponse(HttpStatusCode.OK,
                    "{\"batchId\":\"b\",\"results\":[" + string.Join(",", results) + "]}");
            });
            var options = new UploadServiceOptions
            {
                OutboxPath = Path.Combine(_tempDir, "outbox.db"),
                ProgramLogDirectory = Path.Combine(_tempDir, "no-logs"),
                DebugLogDirectory = Path.Combine(_tempDir, "no-debug"),
                ExecutionLogDatabasePath = Path.Combine(_tempDir, "no-execution.db"),
                SettingsProvider = () => new UploadSettingsModel
                {
                    Enabled = true, ServerUrl = "https://server.example:18443", DeviceId = "dev-1",
                },
                HttpMessageHandler = handler,
            };
            using var service = new LogUploadService(options);
            service.EnqueueCrash(new InvalidOperationException("boom"), "unit-test");

            using (var outbox = new UploadOutbox(options.OutboxPath))
            {
                var pending = outbox.GetPending(10);
                Assert.That(pending.Count, Is.EqualTo(1));
                Assert.That(pending[0].Type, Is.EqualTo("crash"));
                Assert.That(pending[0].PayloadJson, Does.Contain("boom"));
            }

            Assert.That(await service.ProcessOnceAsync(), Is.EqualTo(1));
            using (var outbox = new UploadOutbox(options.OutboxPath))
                Assert.That(outbox.CountPending(), Is.EqualTo(0));
        }

        [Test]
        public void 调试日志_按行增量采集且不重复()
        {
            string debugDir = Path.Combine(_tempDir, "debug");
            Directory.CreateDirectory(debugDir);
            string file = Path.Combine(debugDir, "debug_20261224_100000_000.log");
            File.WriteAllText(file,
                "==================================================" + Environment.NewLine +
                "AutoShaoLu 调试记录" + Environment.NewLine +
                "半行还没写完",
                new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1));

            using var outbox = NewOutbox();
            var collector = new DebugLogCollector(outbox, debugDir);
            Assert.That(collector.Collect(), Is.EqualTo(2), "只采集已换行结束的完整行");
            Assert.That(collector.Collect(), Is.EqualTo(0));

            File.AppendAllText(file, " 补完" + Environment.NewLine + "[10:00:00.123] ▶ 下一步" + Environment.NewLine,
                new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1));
            Assert.That(collector.Collect(), Is.EqualTo(2), "文件仍在运行时也能采集新增的完整行");

            var pending = outbox.GetPending(10);
            Assert.That(pending.Count, Is.EqualTo(4));
            Assert.That(pending.All(r => r.Type == "debug-log"), Is.True);
            Assert.That(pending.All(r => !string.IsNullOrEmpty(r.OccurredAt)), Is.True);
            using (var doc = JsonDocument.Parse(pending[0].PayloadJson))
            {
                Assert.That(doc.RootElement.GetProperty("kind").GetString(), Is.EqualTo("line"));
                Assert.That(doc.RootElement.GetProperty("file").GetString(),
                    Is.EqualTo("debug_20261224_100000_000.log"));
                Assert.That(doc.RootElement.GetProperty("lineNumber").GetInt64(), Is.EqualTo(1));
            }
            using (var doc = JsonDocument.Parse(pending[2].PayloadJson))
            {
                Assert.That(doc.RootElement.GetProperty("line").GetString(), Does.EndWith("半行还没写完 补完"));
            }
            Assert.That(collector.Collect(), Is.EqualTo(0));
        }

        [Test]
        public void 调试截图_刚写完的文件先等空闲_上传后记住内容()
        {
            string debugDir = Path.Combine(_tempDir, "debug");
            Directory.CreateDirectory(debugDir);
            string file = Path.Combine(debugDir, "screen_20261224_100000_000.png");
            byte[] bytes ={ 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 };
            File.WriteAllBytes(file, bytes);

            using var outbox = NewOutbox();
            var collector = new ScreenshotCollector(outbox, debugDir, TimeSpan.FromSeconds(5));
            Assert.That(collector.GetPending(), Is.Empty, "刚写入的截图可能还在保存");

            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1));
            var pending = collector.GetPending();
            Assert.That(pending.Count, Is.EqualTo(1));
            Assert.That(pending[0].Sha256, Is.EqualTo(Sha256Hex(bytes)));
            Assert.That(pending[0].Size, Is.EqualTo(bytes.Length));

            collector.MarkUploaded(pending[0]);
            Assert.That(collector.GetPending(), Is.Empty, "同一内容不应重复上传");

            File.WriteAllBytes(file, bytes.Concat(new byte[] { 9 }).ToArray());
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1));
            Assert.That(collector.GetPending().Count, Is.EqualTo(1), "内容变了要重新上传");
        }

        [Test]
        public async Task 上传服务_调试日志与截图附件一并送达()
        {
            string debugDir = Path.Combine(_tempDir, "debug");
            Directory.CreateDirectory(debugDir);
            string debugLog = Path.Combine(debugDir, "debug_20261224_100000_000.log");
            File.WriteAllText(debugLog, "第一行" + Environment.NewLine + "第二行" + Environment.NewLine,
                new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(debugLog, DateTime.UtcNow.AddMinutes(-1));
            byte[] png ={ 0x89, 0x50, 0x4E, 0x47, 9, 8, 7, 6, 5 };
            string screenshot = Path.Combine(debugDir, "screen_20261224_100001_000.png");
            File.WriteAllBytes(screenshot, png);
            File.SetLastWriteTimeUtc(screenshot, DateTime.UtcNow.AddMinutes(-1));
            string sha = Sha256Hex(png);

            var handler = new FakeHandler((request, body) =>
            {
                if (request.Method == HttpMethod.Put)
                    return JsonResponse(HttpStatusCode.OK,
                        "{\"fileId\":\"" + sha + "\",\"existed\":false,\"size\":" + png.Length + "}");
                return AcceptAllResponse(body);
            });
            var options = new UploadServiceOptions
            {
                OutboxPath = Path.Combine(_tempDir, "outbox.db"),
                ProgramLogDirectory = Path.Combine(_tempDir, "no-logs"),
                DebugLogDirectory = debugDir,
                ExecutionLogDatabasePath = Path.Combine(_tempDir, "no-execution.db"),
                SettingsProvider = () => new UploadSettingsModel
                {
                    Enabled = true, ServerUrl = "https://server.example:18443", DeviceId = "dev-1",
                },
                HttpMessageHandler = handler,
            };
            using var service = new LogUploadService(options);

            int delivered = await service.ProcessOnceAsync();
            Assert.That(delivered, Is.EqualTo(3), "2 条调试日志 + 1 条截图引用记录");

            var put = handler.Requests.Single(r => r.Method == HttpMethod.Put);
            Assert.That(put.Uri.AbsoluteUri, Is.EqualTo("https://server.example:18443/api/v1/files/" + sha));
            Assert.That(put.ApiKey, Is.Null);
            Assert.That(put.ClientId, Is.EqualTo("dev-1"));
            Assert.That(put.FileNameHeader, Is.EqualTo(Uri.EscapeDataString("screen_20261224_100001_000.png")));
            Assert.That(put.Body, Is.EqualTo(png));

            var post = handler.Requests.Single(r => r.Method == HttpMethod.Post);
            using (var doc = JsonDocument.Parse(Decompress(post.Body)))
            {
                var records = doc.RootElement.GetProperty("records").EnumerateArray().ToList();
                Assert.That(records.Count, Is.EqualTo(3));
                Assert.That(records.All(r => r.GetProperty("type").GetString() == "debug-log"), Is.True);
                var shot = records.Single(r => r.GetProperty("payload").GetProperty("kind").GetString() == "screenshot");
                Assert.That(shot.GetProperty("payload").GetProperty("fileId").GetString(), Is.EqualTo(sha));
                Assert.That(shot.GetProperty("payload").GetProperty("name").GetString(),
                    Is.EqualTo("screen_20261224_100001_000.png"));
                Assert.That(shot.GetProperty("payload").GetProperty("size").GetInt64(), Is.EqualTo(png.Length));
            }

            using (var outbox = new UploadOutbox(options.OutboxPath))
                Assert.That(outbox.CountPending(), Is.EqualTo(0));

            int requestsBefore = handler.Requests.Count;
            Assert.That(await service.ProcessOnceAsync(), Is.EqualTo(0));
            Assert.That(handler.Requests.Count, Is.EqualTo(requestsBefore), "已送达的日志和截图不应重复上传");
        }

        [Test]
        public async Task 上传服务_单张截图被服务端拒绝后跳过且不阻塞后续()
        {
            string debugDir = Path.Combine(_tempDir, "debug");
            Directory.CreateDirectory(debugDir);
            string screenshot = Path.Combine(debugDir, "screen_20261224_100001_000.png");
            File.WriteAllBytes(screenshot, new byte[] { 1, 2, 3, 4 });
            File.SetLastWriteTimeUtc(screenshot, DateTime.UtcNow.AddMinutes(-1));

            var handler = new FakeHandler((request, body) =>
            {
                if (request.Method == HttpMethod.Put)
                    return JsonResponse((HttpStatusCode)413,
                        "{\"error\":\"payload_too_large\",\"message\":\"文件太大\"}");
                return AcceptAllResponse(body);
            });
            var options = new UploadServiceOptions
            {
                OutboxPath = Path.Combine(_tempDir, "outbox.db"),
                ProgramLogDirectory = Path.Combine(_tempDir, "no-logs"),
                DebugLogDirectory = debugDir,
                ExecutionLogDatabasePath = Path.Combine(_tempDir, "no-execution.db"),
                SettingsProvider = () => new UploadSettingsModel
                {
                    Enabled = true, ServerUrl = "https://server.example:18443", DeviceId = "dev-1",
                },
                HttpMessageHandler = handler,
            };
            using var service = new LogUploadService(options);

            Assert.That(await service.ProcessOnceAsync(), Is.EqualTo(0));
            Assert.That(handler.Requests.Count, Is.EqualTo(1));
            Assert.That(await service.ProcessOnceAsync(), Is.EqualTo(0));
            Assert.That(handler.Requests.Count, Is.EqualTo(1), "被拒绝的同一份截图内容不应无限重试");
        }

        [Test]
        public async Task 上传服务_截图上传断网时不丢_恢复后补传()
        {
            string debugDir = Path.Combine(_tempDir, "debug");
            Directory.CreateDirectory(debugDir);
            byte[] png ={ 0x89, 0x50, 0x4E, 0x47, 1, 1, 1 };
            string screenshot = Path.Combine(debugDir, "screen_20261224_100002_000.png");
            File.WriteAllBytes(screenshot, png);
            File.SetLastWriteTimeUtc(screenshot, DateTime.UtcNow.AddMinutes(-1));
            string sha = Sha256Hex(png);
            bool online = false;
            var handler = new FakeHandler((request, body) =>
            {
                if (!online) throw new HttpRequestException("模拟断网");
                if (request.Method == HttpMethod.Put)
                    return JsonResponse(HttpStatusCode.OK,
                        "{\"fileId\":\"" + sha + "\",\"existed\":false,\"size\":" + png.Length + "}");
                return AcceptAllResponse(body);
            });
            var options = new UploadServiceOptions
            {
                OutboxPath = Path.Combine(_tempDir, "outbox.db"),
                ProgramLogDirectory = Path.Combine(_tempDir, "no-logs"),
                DebugLogDirectory = debugDir,
                ExecutionLogDatabasePath = Path.Combine(_tempDir, "no-execution.db"),
                SettingsProvider = () => new UploadSettingsModel
                {
                    Enabled = true, ServerUrl = "https://server.example:18443", DeviceId = "dev-1",
                },
                HttpMessageHandler = handler,
            };
            using var service = new LogUploadService(options);

            AsyncTestDelegate offlineAct = () => service.ProcessOnceAsync();
            Assert.ThrowsAsync<HttpRequestException>(offlineAct);
            using (var outbox = new UploadOutbox(options.OutboxPath))
                Assert.That(outbox.CountPending(), Is.EqualTo(0), "附件还没传成功，不应先入队引用记录");

            online = true;
            Assert.That(await service.ProcessOnceAsync(), Is.EqualTo(1));
            Assert.That(handler.Requests.Count(r => r.Method == HttpMethod.Put), Is.EqualTo(2));
            Assert.That(handler.Requests.Count(r => r.Method == HttpMethod.Post), Is.EqualTo(1));
        }

        private static string Sha256Hex(byte[] data)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return string.Concat(sha.ComputeHash(data).Select(b => b.ToString("x2")));
        }

        private static HttpResponseMessage AcceptAllResponse(byte[] gzipBody)
        {
            using var doc = JsonDocument.Parse(Decompress(gzipBody));
            var results = doc.RootElement.GetProperty("records").EnumerateArray()
                .Select(r => "{\"eventId\":\"" + r.GetProperty("eventId").GetString() + "\",\"status\":\"accepted\"}")
                .ToList();
            return JsonResponse(HttpStatusCode.OK,
                "{\"batchId\":\"b\",\"results\":[" + string.Join(",", results) + "]}");
        }

        private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
            => new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };

        private static string Decompress(byte[] gzip)
        {
            using var input = new MemoryStream(gzip);
            using var stream = new GZipStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        private sealed class CapturedRequest
        {
            public HttpMethod Method { get; set; }
            public Uri Uri { get; set; }
            public string ApiKey { get; set; }
            public string ClientId { get; set; }
            public string ContentEncoding { get; set; }
            public string FileNameHeader { get; set; }
            public byte[] Body { get; set; }
        }

        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, byte[], HttpResponseMessage> _responder;

            public FakeHandler(Func<HttpRequestMessage, byte[], HttpResponseMessage> responder)
            {
                _responder = responder;
            }

            public List<CapturedRequest> Requests { get; } = new();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                byte[] body = request.Content == null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync();
                request.Headers.TryGetValues("X-Api-Key", out var keys);
                request.Headers.TryGetValues("X-Client-Id", out var clientIds);
                request.Headers.TryGetValues("X-File-Name", out var fileNames);
                Requests.Add(new CapturedRequest
                {
                    Method = request.Method,
                    Uri = request.RequestUri,
                    ApiKey = keys?.FirstOrDefault(),
                    ClientId = clientIds?.FirstOrDefault(),
                    ContentEncoding = request.Content?.Headers.ContentEncoding.FirstOrDefault(),
                    FileNameHeader = fileNames?.FirstOrDefault(),
                    Body = body,
                });
                return _responder(request, body);
            }
        }
    }
}
