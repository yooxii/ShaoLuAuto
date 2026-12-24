using ShaoLu.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ShaoLu.Services.Upload
{
    /// <summary>上传服务依赖与调参；默认值就是生产配置，测试可替换路径与 HTTP 处理器。</summary>
    public sealed class UploadServiceOptions
    {
        public string OutboxPath { get; set; } = UploadOutbox.DefaultPath;
        public string ProgramLogDirectory { get; set; } = ProgramLogService.LogDirectory;
        public string DebugLogDirectory { get; set; } = DebugLogService.LogDirectory;
        public string ExecutionLogDatabasePath { get; set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AutoShaoLu", "execution_log.db");
        public Func<UploadSettingsModel> SettingsProvider { get; set; } =
            () => Utils.SingletonLocator.Settings?.Upload ?? new UploadSettingsModel();
        public HttpMessageHandler HttpMessageHandler { get; set; }
        public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(30);
        public TimeSpan MinBackoff { get; set; } = TimeSpan.FromMinutes(1);
        public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromMinutes(30);
        public long MaxPendingBytes { get; set; } = UploadOutbox.DefaultMaxPendingBytes;
        public int MaxRecordsPerBatch { get; set; } = 500;
        public long MaxRawBytesPerBatch { get; set; } = 512 * 1024;
        public long MaxAttachmentBytes { get; set; } = ScreenshotCollector.DefaultMaxBytes;
        public TimeSpan AttachmentIdleWindow { get; set; } = TimeSpan.FromSeconds(5);
    }

    public sealed class UploadConnectionTestResult
    {
        public bool Ok { get; set; }
        public string Error { get; set; }
        public string DeviceId { get; set; }
        public string DeviceName { get; set; }
    }

    /// <summary>
    /// 日志上传后台服务：定时增量采集程序日志与执行记录 → 待发队列 → 压缩批量上传。
    /// 任何失败都只写本机诊断与退避，不抛给界面、不影响步骤执行。
    /// </summary>
    public sealed class LogUploadService : IDisposable
    {
        /// <summary>进程内单例（App 启动时 Start，退出时 StopAsync；设置保存后 NotifySettingsChanged）。</summary>
        public static LogUploadService Instance { get; } = new LogUploadService(new UploadServiceOptions());

        private readonly UploadServiceOptions _options;
        private readonly LogUploadClient _client;
        private readonly object _lifecycleGate = new();
        private readonly SemaphoreSlim _wake = new(0, 1);
        private CancellationTokenSource _cts;
        private Task _loopTask;
        private DateTime _nextAttemptUtc = DateTime.MinValue;
        private TimeSpan _backoff;
        private string _lastFailureKey;

        public LogUploadService(UploadServiceOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _client = new LogUploadClient(options.HttpMessageHandler);
            _backoff = options.MinBackoff;
        }

        public bool IsRunning
        {
            get { lock (_lifecycleGate) return _loopTask != null && !_loopTask.IsCompleted; }
        }

        /// <summary>启动后台循环（不阻塞调用线程）。重复调用无效果。</summary>
        public void Start()
        {
            LogUploadClient.EnableModernTls();
            lock (_lifecycleGate)
            {
                if (_cts != null) return;
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _loopTask = Task.Run(() => LoopAsync(token));
            }
        }

        /// <summary>通知循环设置变了：清除退避并立即唤醒（保存设置/测试连接后调用）。</summary>
        public void NotifySettingsChanged()
        {
            _nextAttemptUtc = DateTime.MinValue;
            _backoff = _options.MinBackoff;
            _lastFailureKey = null;
            SignalWake();
        }

        /// <summary>让后台循环尽快醒来处理一次（崩溃记录入队后调用）。</summary>
        private void SignalWake()
        {
            try { _wake.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }

        /// <summary>停止后台循环并等待当前工作最多 3 秒，退出程序时调用。</summary>
        public async Task StopAsync()
        {
            CancellationTokenSource cts;
            Task loop;
            lock (_lifecycleGate)
            {
                cts = _cts;
                loop = _loopTask;
                _cts = null;
                _loopTask = null;
            }
            if (cts == null) return;

            try { cts.Cancel(); } catch { }
            SignalWake();
            try { await Task.WhenAny(loop, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false); }
            catch { }
        }

        private async Task LoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    UploadSettingsModel settings = _options.SettingsProvider?.Invoke();
                    if (settings != null && settings.Enabled)
                    {
                        DateTime now = DateTime.UtcNow;
                        if (now < _nextAttemptUtc)
                        {
                            // 仍在退避期：只等下一次检查
                        }
                        else
                        {
                            try
                            {
                                await ProcessOnceAsync(cancellationToken).ConfigureAwait(false);
                                _backoff = _options.MinBackoff;
                                _nextAttemptUtc = DateTime.MinValue;
                                _lastFailureKey = null;
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                break;
                            }
                            catch (UploadConfigurationException ex)
                            {
                                _nextAttemptUtc = DateTime.UtcNow.AddMinutes(5);
                                LogFailureOnce("配置无效：" + ex.Message, "config:" + ex.Message, clearAfterMinutes: 5);
                            }
                            catch (UploadHttpException ex)
                            {
                                TimeSpan delay = ex.IsTransient ? _backoff : TimeSpan.FromMinutes(10);
                                IncreaseBackoff();
                                _nextAttemptUtc = DateTime.UtcNow + delay;
                                LogFailureOnce("上传失败：" + ex.Message, "http:" + ex.Message,
                                    retryAfter: delay);
                            }
                            catch (Exception ex)
                            {
                                TimeSpan delay = _backoff;
                                IncreaseBackoff();
                                _nextAttemptUtc = DateTime.UtcNow + delay;
                                LogFailureOnce("上传失败：" + ex.GetType().Name + "：" + ex.Message,
                                    "err:" + ex.GetType().Name + ":" + ex.Message, retryAfter: delay);
                            }
                        }
                    }

                    TimeSpan wait = _options.PollInterval;
                    if (_nextAttemptUtc > DateTime.UtcNow)
                    {
                        TimeSpan remaining = _nextAttemptUtc - DateTime.UtcNow;
                        if (remaining < wait) wait = remaining;
                    }
                    if (wait < TimeSpan.FromMilliseconds(100)) wait = TimeSpan.FromMilliseconds(100);
                    if (wait > _options.PollInterval) wait = _options.PollInterval;

                    try { await _wake.WaitAsync(wait, cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    UploadDiagnostics.Write("上传循环异常：" + ex.GetType().Name + "：" + ex.Message);
                    try { await Task.Delay(_options.PollInterval, cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }

        private void IncreaseBackoff()
        {
            long next = _backoff.Ticks * 2;
            _backoff = next >= _options.MaxBackoff.Ticks ? _options.MaxBackoff : new TimeSpan(next);
        }

        private void LogFailureOnce(string message, string key, TimeSpan? retryAfter = null, int clearAfterMinutes = 0)
        {
            if (string.Equals(_lastFailureKey, key, StringComparison.Ordinal)) return;
            _lastFailureKey = key;
            string suffix = retryAfter.HasValue
                ? "（" + Math.Max(1, (int)retryAfter.Value.TotalSeconds) + " 秒后重试）"
                : (clearAfterMinutes > 0 ? "（" + clearAfterMinutes + " 分钟内不重复采集）" : string.Empty);
            UploadDiagnostics.Write(message + suffix);
        }

        /// <summary>
        /// 执行一轮：采集 → 发送全部待发批次。成功返回送达条数（accepted + duplicate）。
        /// 配置错误抛 UploadConfigurationException；服务端非成功状态抛 UploadHttpException；
        /// 网络/解析错误按原异常抛出。后台循环负责退避；测试直接调用即可。
        /// </summary>
        public async Task<int> ProcessOnceAsync(CancellationToken cancellationToken = default)
        {
            UploadSettingsModel settings = _options.SettingsProvider?.Invoke() ?? new UploadSettingsModel();
            if (!UploadConfig.TryValidate(settings, out Uri baseUri, out string configError))
                throw new UploadConfigurationException(configError);

            using var outbox = new UploadOutbox(_options.OutboxPath);
            outbox.Initialize();

            try
            {
                new ProgramLogCollector(outbox, _options.ProgramLogDirectory).Collect();
            }
            catch (Exception ex)
            {
                UploadDiagnostics.Write("采集程序日志失败：" + ex.Message);
            }

            try
            {
                new ExecutionLogCollector(outbox, _options.ExecutionLogDatabasePath).Collect();
            }
            catch (Exception ex)
            {
                UploadDiagnostics.Write("采集执行记录失败：" + ex.Message);
            }

            try
            {
                new DebugLogCollector(outbox, _options.DebugLogDirectory).Collect();
            }
            catch (Exception ex)
            {
                UploadDiagnostics.Write("采集调试日志失败：" + ex.Message);
            }

            ScreenshotCollector screenshotCollector = null;
            var screenshots = new List<PendingScreenshot>();
            try
            {
                screenshotCollector = new ScreenshotCollector(outbox, _options.DebugLogDirectory,
                    _options.AttachmentIdleWindow, _options.MaxAttachmentBytes);
                screenshots = screenshotCollector.GetPending();
            }
            catch (Exception ex)
            {
                UploadDiagnostics.Write("扫描调试截图失败：" + ex.Message);
            }

            try
            {
                outbox.PruneRejected(DateTime.UtcNow.AddDays(-7));
                int dropped = outbox.TrimToLimit(_options.MaxPendingBytes);
                if (dropped > 0)
                    UploadDiagnostics.Write("待发队列超过本机上限，已丢弃最旧的 " + dropped + " 条待发记录。");
            }
            catch (Exception ex)
            {
                UploadDiagnostics.Write("整理待发队列失败：" + ex.Message);
            }

            // 截图先传附件本体，成功后再把引用它的 debug-log 记录放进待发队列，由下面同一轮批次发送。
            foreach (var screenshot in screenshots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    UploadFileResponse uploaded = await _client.UploadFileAsync(baseUri, settings.ApiKey,
                        screenshot.FullPath, screenshot.Sha256, screenshot.FileName, cancellationToken)
                        .ConfigureAwait(false);
                    string fileId = string.IsNullOrWhiteSpace(uploaded.FileId) ? screenshot.Sha256 : uploaded.FileId;
                    outbox.Enqueue(BuildScreenshotRecord(screenshot, fileId));
                    screenshotCollector.MarkUploaded(screenshot);
                }
                catch (UploadHttpException ex) when (ex.StatusCode == HttpStatusCode.BadRequest ||
                                                      ex.StatusCode == (HttpStatusCode)413)
                {
                    // 单张截图被拒不影响其它数据：过大或摘要不一致时跳过这份内容，记录改动后会重新尝试。
                    screenshotCollector.MarkSkipped(screenshot, ex.ErrorCode ?? ex.Message);
                    UploadDiagnostics.Write("服务端拒绝截图 " + screenshot.FileName + "，已跳过：" + ex.Message);
                }
            }

            int delivered = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pending = outbox.GetPending(Math.Max(1, _options.MaxRecordsPerBatch));
                if (pending.Count == 0) break;

                var records = new List<OutboxRecord>();
                long rawBytes = 0;
                foreach (var record in pending)
                {
                    long size = Encoding.UTF8.GetByteCount(record.PayloadJson ?? "null");
                    if (records.Count > 0 && rawBytes + size > _options.MaxRawBytesPerBatch) break;
                    records.Add(record);
                    rawBytes += size;
                }
                if (records.Count == 0) records.Add(pending[0]);

                var request = new UploadBatchRequest
                {
                    ClientId = settings.DeviceId.Trim(),
                    DeviceName = Environment.MachineName,
                    AppVersion = GetAppVersion(),
                    BatchId = Guid.NewGuid().ToString("N"),
                    SentAt = UploadTime.Format(DateTime.Now),
                    Records = records.Select(ToUploadRecord).ToList(),
                };

                var response = await _client.IngestAsync(baseUri, settings.ApiKey, request, cancellationToken)
                    .ConfigureAwait(false);

                var map = new Dictionary<string, UploadRecordResult>(StringComparer.Ordinal);
                foreach (var item in response.Results)
                {
                    if (item == null || string.IsNullOrEmpty(item.EventId)) continue;
                    if (!map.ContainsKey(item.EventId)) map[item.EventId] = item;
                }

                var results = new List<UploadRecordResult>();
                var rejected = new List<UploadRecordResult>();
                foreach (var record in records)
                {
                    if (!map.TryGetValue(record.EventId, out var item)) continue;
                    results.Add(item);
                    if (string.Equals(item.Status, "rejected", StringComparison.OrdinalIgnoreCase))
                        rejected.Add(item);
                }
                if (results.Count == 0)
                    throw new InvalidDataException("服务器响应中没有这些批次的处理结果，保留待发记录稍后重试。");

                outbox.ApplyResults(results);
                foreach (var item in rejected)
                    UploadDiagnostics.Write("服务端拒绝了记录 " + item.EventId + "，不再重试：" + (item.Error ?? "未说明原因"));

                int handled = results.Count(r =>
                    string.Equals(r.Status, "accepted", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.Status, "duplicate", StringComparison.OrdinalIgnoreCase));
                delivered += handled;

                // 有记录被保留（既非成功也非拒绝）时避免空转
                if (handled == 0 && rejected.Count == 0)
                    throw new InvalidDataException("服务器返回的处理状态无法识别，保留待发记录稍后重试。");
            }

            return delivered;
        }

        private static UploadRecord ToUploadRecord(OutboxRecord record)
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(record.PayloadJson) ? "null" : record.PayloadJson);
            return new UploadRecord
            {
                Type = record.Type,
                EventId = record.EventId,
                OccurredAt = record.OccurredAt,
                Level = record.Level,
                Payload = document.RootElement.Clone(),
            };
        }

        private static OutboxRecord BuildScreenshotRecord(PendingScreenshot screenshot, string fileId)
        {
            var payload = new Dictionary<string, object>
            {
                ["kind"] = "screenshot",
                ["file"] = screenshot.FileName,
                ["name"] = screenshot.FileName,
                ["fileId"] = fileId,
                ["sha256"] = screenshot.Sha256,
                ["size"] = screenshot.Size,
                ["capturedAt"] = screenshot.OccurredAt,
            };

            string identity = screenshot.FileName + "|" + screenshot.Sha256;
            return new OutboxRecord
            {
                EventId = "dl-shot-" + ShortHash(identity),
                Type = "debug-log",
                OccurredAt = screenshot.OccurredAt,
                Level = "Info",
                PayloadJson = JsonSerializer.Serialize(payload, UploadJson.Options),
            };
        }

        private static string ShortHash(string text)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            var sb = new StringBuilder(32);
            for (int i = 0; i < 16; i++)
                sb.Append(hash[i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static string GetAppVersion()
        {
            try
            {
                Version version = Assembly.GetExecutingAssembly().GetName().Version;
                return version == null ? string.Empty : version.ToString();
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>崩溃记录入队：只在启用上传时写，SQLite 插入很快，供全局异常处理器同步调用。</summary>
        public void EnqueueCrash(Exception exception, string source)
        {
            try
            {
                UploadSettingsModel settings = _options.SettingsProvider?.Invoke();
                if (settings == null || !settings.Enabled) return;

                using var outbox = new UploadOutbox(_options.OutboxPath);
                outbox.Initialize();

                var payload = new Dictionary<string, object>
                {
                    ["exceptionType"] = exception?.GetType().FullName,
                    ["message"] = exception?.Message,
                    ["stackTrace"] = exception?.ToString(),
                    ["source"] = source,
                };
                bool added = outbox.Enqueue(new OutboxRecord
                {
                    EventId = "crash-" + Guid.NewGuid().ToString("N"),
                    Type = "crash",
                    OccurredAt = UploadTime.Format(DateTime.Now),
                    Level = "Error",
                    PayloadJson = JsonSerializer.Serialize(payload, UploadJson.Options),
                });
                if (added) SignalWake();
            }
            catch (Exception ex)
            {
                UploadDiagnostics.Write("写入崩溃记录失败：" + ex.Message);
            }
        }

        /// <summary>设置页「测试连接」：校验地址后调用 whoami，核对 Key 对应的设备。</summary>
        public async Task<UploadConnectionTestResult> TestConnectionAsync(string serverUrl, string deviceId, string apiKey,
            CancellationToken cancellationToken = default)
        {
            LogUploadClient.EnableModernTls();
            var candidate = new UploadSettingsModel
            {
                ServerUrl = serverUrl,
                DeviceId = deviceId,
                ApiKey = apiKey,
                Enabled = true,
            };
            if (!UploadConfig.TryValidate(candidate, out Uri baseUri, out string error))
                return new UploadConnectionTestResult { Ok = false, Error = error };

            try
            {
                WhoAmIResponse who = await _client.WhoAmIAsync(baseUri, apiKey,
                    cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(who.DeviceId) &&
                    !string.Equals(who.DeviceId, deviceId.Trim(), StringComparison.Ordinal))
                {
                    return new UploadConnectionTestResult
                    {
                        Ok = false,
                        DeviceId = who.DeviceId,
                        DeviceName = who.Name,
                        Error = "MISMATCH",
                    };
                }
                return new UploadConnectionTestResult { Ok = true, DeviceId = who.DeviceId, DeviceName = who.Name };
            }
            catch (OperationCanceledException)
            {
                return new UploadConnectionTestResult { Ok = false, Error = "连接超时。" };
            }
            catch (Exception ex)
            {
                return new UploadConnectionTestResult { Ok = false, Error = ex.Message };
            }
        }

        public void Dispose()
        {
            try
            {
                lock (_lifecycleGate)
                {
                    _cts?.Cancel();
                    _cts = null;
                    _loopTask = null;
                }
            }
            catch { }
            _client.Dispose();
        }
    }
}
