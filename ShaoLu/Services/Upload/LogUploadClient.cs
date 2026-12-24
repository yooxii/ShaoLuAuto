using ShaoLu.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace ShaoLu.Services.Upload
{
    /// <summary>上传协议 v1 的批量请求信封。</summary>
    public sealed class UploadBatchRequest
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
        [JsonPropertyName("clientId")] public string ClientId { get; set; }
        [JsonPropertyName("deviceName")] public string DeviceName { get; set; }
        [JsonPropertyName("appVersion")] public string AppVersion { get; set; }
        [JsonPropertyName("batchId")] public string BatchId { get; set; }
        [JsonPropertyName("sentAt")] public string SentAt { get; set; }
        [JsonPropertyName("records")] public List<UploadRecord> Records { get; set; } = new();
    }

    /// <summary>批量请求里的一条记录；Payload 原样来自待发队列里的 JSON。</summary>
    public sealed class UploadRecord
    {
        [JsonPropertyName("type")] public string Type { get; set; }
        [JsonPropertyName("eventId")] public string EventId { get; set; }
        [JsonPropertyName("occurredAt")] public string OccurredAt { get; set; }
        [JsonPropertyName("level")] public string Level { get; set; }
        [JsonPropertyName("payload")] public JsonElement Payload { get; set; }
    }

    public sealed class UploadBatchResponse
    {
        [JsonPropertyName("batchId")] public string BatchId { get; set; }
        [JsonPropertyName("receivedAt")] public string ReceivedAt { get; set; }
        [JsonPropertyName("accepted")] public int Accepted { get; set; }
        [JsonPropertyName("duplicate")] public int Duplicate { get; set; }
        [JsonPropertyName("rejected")] public int Rejected { get; set; }
        [JsonPropertyName("results")] public List<UploadRecordResult> Results { get; set; }
    }

    public sealed class UploadRecordResult
    {
        [JsonPropertyName("eventId")] public string EventId { get; set; }
        [JsonPropertyName("status")] public string Status { get; set; }
        [JsonPropertyName("id")] public long? Id { get; set; }
        [JsonPropertyName("error")] public string Error { get; set; }
    }

    public sealed class WhoAmIResponse
    {
        [JsonPropertyName("deviceId")] public string DeviceId { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; }
        [JsonPropertyName("serverTime")] public string ServerTime { get; set; }
    }

    public sealed class UploadFileResponse
    {
        [JsonPropertyName("fileId")] public string FileId { get; set; }
        [JsonPropertyName("existed")] public bool Existed { get; set; }
        [JsonPropertyName("size")] public long Size { get; set; }
    }

    /// <summary>服务器返回了非成功 HTTP 状态。</summary>
    public sealed class UploadHttpException : Exception
    {
        public HttpStatusCode StatusCode { get; }
        public string ErrorCode { get; }

        /// <summary>网络抖动、限流或服务端临时故障才值得按指数退避快速重试。</summary>
        public bool IsTransient
        {
            get
            {
                int code = (int)StatusCode;
                return code == 408 || code == 429 || code >= 500;
            }
        }

        public UploadHttpException(HttpStatusCode statusCode, string errorCode, string message)
            : base(message)
        {
            StatusCode = statusCode;
            ErrorCode = errorCode;
        }
    }

    /// <summary>地址、设备标识或 API Key 未填写/格式不对；在补齐前不应发请求。</summary>
    public sealed class UploadConfigurationException : Exception
    {
        public UploadConfigurationException(string message) : base(message) { }
    }

    /// <summary>上传设置校验与地址规范化。</summary>
    public static class UploadConfig
    {
        public static bool TryValidate(UploadSettingsModel settings, out Uri baseUri, out string error)
        {
            baseUri = null;
            error = null;
            if (settings == null)
            {
                error = "缺少上传设置。";
                return false;
            }

            string url = (settings.ServerUrl ?? string.Empty).Trim();
            if (url.Length == 0)
            {
                error = "请填写服务器地址。";
                return false;
            }
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                error = "服务器地址格式不正确，应类似 https://server:18443。";
                return false;
            }
            if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
            {
                error = "服务器地址必须使用 HTTPS（只有本机调试可用 http://127.0.0.1 或 http://localhost）。";
                return false;
            }
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                error = "服务器地址不能包含用户名或密码。";
                return false;
            }
            if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            {
                error = "服务器地址不能带查询参数或 # 片段。";
                return false;
            }

            baseUri = new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/'), UriKind.Absolute);

            if (string.IsNullOrWhiteSpace(settings.DeviceId))
            {
                error = "请填写设备标识（与服务端创建该设备时使用的标识一致）。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(settings.ApiKey))
            {
                error = "请填写 API Key。";
                return false;
            }
            return true;
        }
    }

    /// <summary>协议 JSON 的序列化选项：camelCase、中文不转义；不用于任何密钥输出。</summary>
    internal static class UploadJson
    {
        public static readonly JsonSerializerOptions Options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public static readonly JsonSerializerOptions ResponseOptions = new()
        {
            PropertyNameCaseInsensitive = true,
        };
    }

    /// <summary>
    /// ShaoLuServer 上传协议 v1 的 HTTP 客户端（ingest / whoami / 附件）。
    /// 始终正常校验证书；不提供跳过证书校验的开关。API Key 只放请求头、不进 URL 和日志。
    /// </summary>
    public sealed class LogUploadClient : IDisposable
    {
        private readonly HttpClient _http;
        private readonly HttpClient _fileHttp;

        public LogUploadClient(HttpMessageHandler handler = null, TimeSpan? timeout = null)
        {
            if (handler == null)
            {
                handler = new HttpClientHandler
                {
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                    AllowAutoRedirect = false,
                };
            }
            _http = new HttpClient(handler, disposeHandler: false)
            {
                Timeout = timeout ?? TimeSpan.FromSeconds(30),
            };
            // 截图等附件比日志批次大得多，单独给更宽的超时；仍受调用方取消令牌约束。
            _fileHttp = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = timeout ?? TimeSpan.FromMinutes(2),
            };
        }

        /// <summary>.NET Framework 4.8 上显式启用 TLS 1.2（不改动证书校验）。</summary>
        public static void EnableModernTls()
        {
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
            catch { /* 系统不支持时按系统默认 */ }
        }

        public async Task<UploadBatchResponse> IngestAsync(Uri baseUri, string apiKey, UploadBatchRequest batch,
            CancellationToken cancellationToken)
        {
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(batch, UploadJson.Options);
            byte[] compressed;
            using (var memory = new MemoryStream())
            {
                using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true))
                    gzip.Write(json, 0, json.Length);
                compressed = memory.ToArray();
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(baseUri, "/api/v1/ingest"));
            request.Content = new ByteArrayContent(compressed);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Content.Headers.ContentEncoding.Add("gzip");
            request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw BuildHttpException(response.StatusCode, body);

            UploadBatchResponse parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<UploadBatchResponse>(body, UploadJson.ResponseOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("服务器响应不是合法的上传结果 JSON：" + ex.Message, ex);
            }
            if (parsed == null || parsed.Results == null)
                throw new InvalidDataException("服务器响应里没有逐条处理结果。");
            return parsed;
        }

        public async Task<WhoAmIResponse> WhoAmIAsync(Uri baseUri, string apiKey, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint(baseUri, "/api/v1/whoami"));
            request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw BuildHttpException(response.StatusCode, body);

            try
            {
                var parsed = JsonSerializer.Deserialize<WhoAmIResponse>(body, UploadJson.ResponseOptions);
                if (parsed == null) throw new InvalidDataException("服务器返回了空响应。");
                return parsed;
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("服务器响应不是合法的设备信息 JSON：" + ex.Message, ex);
            }
        }

        /// <summary>
        /// 上传附件原始字节到 PUT /api/v1/files/{sha256}。sha256 是内容摘要（小写十六进制），
        /// 服务端会边收边算并校验；同一内容重复上传返回 existed=true。
        /// </summary>
        public async Task<UploadFileResponse> UploadFileAsync(Uri baseUri, string apiKey, string filePath,
            string sha256, string fileName, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                throw new FileNotFoundException("找不到要上传的附件。", filePath);
            if (string.IsNullOrEmpty(sha256) || sha256.Length != 64)
                throw new ArgumentException("附件 sha256 必须是 64 位十六进制字符串。", nameof(sha256));

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
            using var request = new HttpRequestMessage(HttpMethod.Put,
                Endpoint(baseUri, "/api/v1/files/" + sha256.ToLowerInvariant()));
            request.Content = new StreamContent(stream);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
            if (!string.IsNullOrEmpty(fileName))
            {
                // 先 URL 编码，保证请求头里只有 ASCII；服务端解码后只作展示用。
                request.Headers.TryAddWithoutValidation("X-File-Name", Uri.EscapeDataString(fileName));
            }
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _fileHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw BuildHttpException(response.StatusCode, body);

            UploadFileResponse parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<UploadFileResponse>(body, UploadJson.ResponseOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("服务器响应不是合法的附件上传结果 JSON：" + ex.Message, ex);
            }
            if (parsed == null || string.IsNullOrWhiteSpace(parsed.FileId))
                throw new InvalidDataException("服务器响应里没有附件标识。");
            return parsed;
        }

        private static Uri Endpoint(Uri baseUri, string path)
        {
            if (baseUri == null) throw new ArgumentNullException(nameof(baseUri));
            return new Uri(baseUri.AbsoluteUri.TrimEnd('/') + path, UriKind.Absolute);
        }

        private static UploadHttpException BuildHttpException(HttpStatusCode statusCode, string body)
        {
            string errorCode = null;
            string message = null;
            try
            {
                using var doc = JsonDocument.Parse(body ?? string.Empty);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("error", out var error)) errorCode = error.GetString();
                    if (doc.RootElement.TryGetProperty("message", out var msg)) message = msg.GetString();
                }
            }
            catch
            {
                // 非 JSON 错误页：只带状态码
            }

            if (string.IsNullOrWhiteSpace(message))
                message = "服务器返回 HTTP " + (int)statusCode + "。";
            if (message.Length > 400) message = message.Substring(0, 400) + "…";

            string prefix = "服务器返回 " + (int)statusCode +
                            (string.IsNullOrEmpty(errorCode) ? "：" : "（" + errorCode + "）：");
            return new UploadHttpException(statusCode, errorCode, prefix + message);
        }

        public void Dispose()
        {
            _http.Dispose();
            _fileHttp.Dispose();
        }
    }
}
