using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace ShaoLu.Services.Upload
{
    /// <summary>待上传的调试截图：图片文件本体走附件接口，另生成一条 debug-log 记录引用它。</summary>
    public sealed class PendingScreenshot
    {
        public string FileName { get; set; }
        public string FullPath { get; set; }
        public string Sha256 { get; set; }
        public long Size { get; set; }
        public long ModifiedTicksUtc { get; set; }
        public string OccurredAt { get; set; }
    }

    /// <summary>
    /// 发现调试目录里还没上传过的截图（logs\debug\screen_*.png），计算 SHA-256 后交给服务端去重保存。
    /// 上传状态记在待发队列的游标表里：同一内容只传一次；文件被替换成新内容时会重新上传。
    /// </summary>
    public sealed class ScreenshotCollector
    {
        public const long DefaultMaxBytes = 50L * 1024 * 1024;

        private readonly UploadOutbox _outbox;
        private readonly string _debugDirectory;
        private readonly TimeSpan _idleWindow;
        private readonly long _maxBytes;
        private readonly Func<DateTime> _utcNow;

        public ScreenshotCollector(UploadOutbox outbox, string debugDirectory, TimeSpan? idleWindow = null,
            long maxBytes = DefaultMaxBytes, Func<DateTime> utcNow = null)
        {
            _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
            _debugDirectory = debugDirectory ?? throw new ArgumentNullException(nameof(debugDirectory));
            _idleWindow = idleWindow ?? TimeSpan.FromSeconds(5);
            _maxBytes = maxBytes > 0 ? maxBytes : DefaultMaxBytes;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>列出当前可上传的截图。刚写完、可能还在落盘的文件先跳过，等下一次扫描。</summary>
        public List<PendingScreenshot> GetPending()
        {
            var result = new List<PendingScreenshot>();
            if (!Directory.Exists(_debugDirectory)) return result;

            string[] paths;
            try
            {
                paths = Directory.GetFiles(_debugDirectory, "screen_*.png");
            }
            catch (Exception ex)
            {
                UploadDiagnostics.Write("扫描调试截图失败：" + ex.Message);
                return result;
            }
            Array.Sort(paths, StringComparer.OrdinalIgnoreCase);

            DateTime now = _utcNow();
            foreach (string path in paths)
            {
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Length <= 0) continue;
                    if (now - info.LastWriteTimeUtc < _idleWindow) continue; // 可能还在保存，下次再看

                    string state = _outbox.GetCursor(StateKey(info.Name));
                    if (StateMatches(state, info.Length, info.LastWriteTimeUtc.Ticks)) continue;
                    string sha = ComputeSha256(path);

                    if (info.Length > _maxBytes)
                    {
                        MarkSkippedBySha(info.Name, sha, info.Length, info.LastWriteTimeUtc.Ticks, "文件超过单附件上限");
                        UploadDiagnostics.Write("调试截图超过单附件上限，已跳过：" + info.Name);
                        continue;
                    }

                    result.Add(new PendingScreenshot
                    {
                        FileName = info.Name,
                        FullPath = info.FullName,
                        Sha256 = sha,
                        Size = info.Length,
                        ModifiedTicksUtc = info.LastWriteTimeUtc.Ticks,
                        OccurredAt = UploadTime.Format(info.LastWriteTime),
                    });
                }
                catch (Exception ex)
                {
                    UploadDiagnostics.Write("读取调试截图失败（" + Path.GetFileName(path) + "）：" + ex.Message);
                }
            }
            return result;
        }

        /// <summary>附件已上传且引用记录已入队：记下该截图内容，避免重复上传。</summary>
        public void MarkUploaded(PendingScreenshot screenshot)
        {
            if (screenshot == null) return;
            _outbox.SetCursor(StateKey(screenshot.FileName),
                "ok:" + screenshot.Sha256 + ":" + screenshot.Size + ":" + screenshot.ModifiedTicksUtc);
        }

        /// <summary>服务端明确拒绝（如过大）时跳过当前这份内容；文件换了新内容仍会重试。</summary>
        public void MarkSkipped(PendingScreenshot screenshot, string reason)
        {
            if (screenshot == null) return;
            MarkSkippedBySha(screenshot.FileName, screenshot.Sha256, screenshot.Size,
                screenshot.ModifiedTicksUtc, reason);
        }

        private void MarkSkippedBySha(string fileName, string sha, long size, long ticks, string reason)
        {
            string text = reason ?? string.Empty;
            if (text.Length > 120) text = text.Substring(0, 120);
            _outbox.SetCursor(StateKey(fileName), "skip:" + sha + ":" + size + ":" + ticks + ":" + text);
        }

        private static string StateKey(string fileName) => "attachment:" + fileName;

        /// <summary>
        /// 已处理记录带「大小 + 修改时间」：文件没变时不用每次重新算 SHA-256。
        /// 状态格式：ok:&lt;sha&gt;:&lt;size&gt;:&lt;ticks&gt; 或 skip:&lt;sha&gt;:&lt;size&gt;:&lt;ticks&gt;:&lt;原因&gt;。
        /// </summary>
        private static bool StateMatches(string state, long size, long ticks)
        {
            if (string.IsNullOrEmpty(state)) return false;
            string marker = ":" + size.ToString(CultureInfo.InvariantCulture) + ":" +
                            ticks.ToString(CultureInfo.InvariantCulture);
            if (state.StartsWith("ok:", StringComparison.OrdinalIgnoreCase))
                return state.EndsWith(marker, StringComparison.Ordinal);
            if (state.StartsWith("skip:", StringComparison.OrdinalIgnoreCase))
                return state.IndexOf(marker + ":", StringComparison.Ordinal) > 0;
            return false;
        }

        public static string ComputeSha256(string path)
        {
            using var sha = SHA256.Create();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            byte[] hash = sha.ComputeHash(stream);
            var sb = new System.Text.StringBuilder(64);
            foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
