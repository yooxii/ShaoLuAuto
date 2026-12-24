using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ShaoLu.Services.Upload
{
    /// <summary>
    /// 增量采集调试日志（logs\debug\debug_*.log）到待发队列。
    /// 调试日志是一次运行写到底的纯文本文件，没有固定字段：这里按行上传（file + lineNumber + line），
    /// 只处理以换行结尾的完整行，正在运行、仍在追加的文件也能持续上传新增内容。
    /// </summary>
    public sealed class DebugLogCollector
    {
        private readonly UploadOutbox _outbox;
        private readonly string _debugDirectory;
        private readonly int _maxBytesPerFile;

        public DebugLogCollector(UploadOutbox outbox, string debugDirectory, int maxBytesPerFile = 2 * 1024 * 1024)
        {
            _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
            _debugDirectory = debugDirectory ?? throw new ArgumentNullException(nameof(debugDirectory));
            _maxBytesPerFile = Math.Max(4096, maxBytesPerFile);
        }

        /// <summary>扫描调试日志目录，把新行入队并推进游标；返回本次入队的条数。</summary>
        public int Collect()
        {
            if (!Directory.Exists(_debugDirectory)) return 0;

            var files = Directory.GetFiles(_debugDirectory, "debug_*.log")
                .Select(path => new FileInfo(path))
                .Where(info => info.Exists)
                .OrderBy(info => info.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int total = 0;
            foreach (var info in files)
            {
                try
                {
                    total += CollectFile(info);
                }
                catch (Exception ex)
                {
                    UploadDiagnostics.Write("采集调试日志失败（" + info.Name + "）：" + ex.Message);
                }
            }
            return total;
        }

        private int CollectFile(FileInfo info)
        {
            string fileName = info.Name;
            string cursorKey = "debug-log:" + fileName;
            ParseCursor(_outbox.GetCursor(cursorKey), out long offset, out long lineNumber);

            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            long length = stream.Length;
            if (length < offset)
            {
                // 文件被截断或重建：从头再来；EventId 含内容摘要，不会把旧记录顶掉
                offset = 0;
                lineNumber = 0;
            }
            if (length == offset) return 0;

            int toRead = (int)Math.Min((long)_maxBytesPerFile, length - offset);
            var buffer = new byte[toRead];
            stream.Position = offset;
            int read = 0;
            while (read < toRead)
            {
                int n = stream.Read(buffer, read, toRead - read);
                if (n <= 0) break;
                read += n;
            }
            if (read == 0) return 0;
            if (read < buffer.Length) Array.Resize(ref buffer, read);

            int bom = 0;
            if (offset == 0 && buffer.Length >= 3 &&
                buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                bom = 3;

            int lastNewline = Array.LastIndexOf(buffer, (byte)'\n');
            if (lastNewline < bom) return 0; // 只有半行，等写完

            int usable = lastNewline + 1;
            string text = Encoding.UTF8.GetString(buffer, bom, usable - bom);

            long runningOffset = offset + bom;
            long nextLineNumber = lineNumber;
            long processedLines = 0;
            string occurredAt = UploadTime.Format(info.LastWriteTime);
            var lines = new List<OutboxRecord>();

            string[] parts = text.Split('\n');
            for (int i = 0; i < parts.Length; i++)
            {
                if (i == parts.Length - 1) break; // text 以 \n 结尾，最后一段是空串
                string raw = parts[i];
                nextLineNumber++;
                processedLines++;

                string clean = raw.EndsWith("\r", StringComparison.Ordinal) ? raw.Substring(0, raw.Length - 1) : raw;
                if (clean.Length > 0)
                {
                    var record = BuildRecord(fileName, runningOffset, nextLineNumber, clean, occurredAt);
                    if (record != null) lines.Add(record);
                }

                runningOffset += Encoding.UTF8.GetByteCount(raw) + 1;
            }

            long endOffset = offset + usable;
            long endLineNumber = lineNumber + processedLines;
            int enqueued = 0;
            foreach (var record in lines)
            {
                if (_outbox.Enqueue(record)) enqueued++;
            }
            _outbox.SetCursor(cursorKey, EncodeCursor(endOffset, endLineNumber));
            return enqueued;
        }

        private static OutboxRecord BuildRecord(string fileName, long offset, long lineNumber, string line,
            string occurredAt)
        {
            // 单行过长时截断，避免一条调试行把整批撑爆；行内容本身在附件里另有记录的场景不在这里。
            const int maxLineLength = 30 * 1024;
            string stored = line.Length <= maxLineLength ? line : line.Substring(0, maxLineLength) + "…";

            var payload = new Dictionary<string, object>
            {
                ["kind"] = "line",
                ["file"] = fileName,
                ["lineNumber"] = lineNumber,
                ["line"] = stored,
            };

            string identity = string.Join("|",
                fileName,
                offset.ToString(CultureInfo.InvariantCulture),
                lineNumber.ToString(CultureInfo.InvariantCulture),
                stored);

            return new OutboxRecord
            {
                EventId = "dl-" + ShortHash(identity),
                Type = "debug-log",
                OccurredAt = occurredAt,
                Level = null,
                PayloadJson = JsonSerializer.Serialize(payload, UploadJson.Options),
            };
        }

        private static string ShortHash(string text)
        {
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            var sb = new StringBuilder(32);
            for (int i = 0; i < 16; i++) sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static string EncodeCursor(long offset, long lineNumber)
            => offset.ToString(CultureInfo.InvariantCulture) + "|" + lineNumber.ToString(CultureInfo.InvariantCulture);

        private static void ParseCursor(string value, out long offset, out long lineNumber)
        {
            offset = 0;
            lineNumber = 0;
            if (string.IsNullOrEmpty(value)) return;
            string[] parts = value.Split('|');
            if (parts.Length != 2) return;
            if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long parsedOffset)) return;
            if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long parsedLine)) return;
            if (parsedOffset < 0 || parsedLine < 0) return;
            offset = parsedOffset;
            lineNumber = parsedLine;
        }
    }
}
