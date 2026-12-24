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
    /// 增量采集 NLog 文本日志（logs\yyyy-MM-dd.log）到待发队列。
    /// - 游标记录每个文件的字节偏移与行号；程序日志文件是追加写的。
    /// - 只处理以换行结尾的完整行；异常堆栈等多行内容会合并进上一条日志。
    /// - 文件仍在写入时，最后一条日志先不发送（它可能还没写完），等文件空闲后再发。
    /// </summary>
    public sealed class ProgramLogCollector
    {
        private readonly UploadOutbox _outbox;
        private readonly string _logDirectory;
        private readonly TimeSpan _idleWindow;
        private readonly int _maxBytesPerFile;
        private readonly Func<DateTime> _utcNow;

        public ProgramLogCollector(UploadOutbox outbox, string logDirectory,
            TimeSpan? idleWindow = null, int maxBytesPerFile = 4 * 1024 * 1024, Func<DateTime> utcNow = null)
        {
            _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
            _logDirectory = logDirectory ?? throw new ArgumentNullException(nameof(logDirectory));
            _idleWindow = idleWindow ?? TimeSpan.FromSeconds(5);
            _maxBytesPerFile = Math.Max(4096, maxBytesPerFile);
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>扫描日志目录，把新条目入队并推进游标；返回本次入队的条数。</summary>
        public int Collect()
        {
            if (!Directory.Exists(_logDirectory)) return 0;

            var files = Directory.GetFiles(_logDirectory, "*.log")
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
                    UploadDiagnostics.Write("采集程序日志失败（" + info.Name + "）：" + ex.Message);
                }
            }
            return total;
        }

        private int CollectFile(FileInfo info)
        {
            string path = info.FullName;
            string fileName = info.Name;
            string cursorKey = "program-log:" + fileName;

            ParseCursor(_outbox.GetCursor(cursorKey), out long offset, out long lineNumber);

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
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

            var entries = new List<HoldingEntry>();
            HoldingEntry current = null;
            long runningOffset = offset + bom;
            long nextLineNumber = lineNumber;
            long processedLines = 0;

            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i == lines.Length - 1) break; // text 以 \n 结尾，最后一段是空串
                string raw = lines[i];
                nextLineNumber++;

                string clean = raw.EndsWith("\r", StringComparison.Ordinal) ? raw.Substring(0, raw.Length - 1) : raw;
                if (ProgramLogService.TryParseLine(clean, out var parsed))
                {
                    current = new HoldingEntry(parsed, runningOffset, nextLineNumber);
                    entries.Add(current);
                }
                else if (current != null && !string.IsNullOrWhiteSpace(clean))
                {
                    // 与界面里的程序日志一致：多行异常合并到上一条
                    current.Entry.Message = (current.Entry.Message ?? string.Empty) + " " + clean.Trim();
                }

                runningOffset += Encoding.UTF8.GetByteCount(raw) + 1;
                processedLines++;
            }

            long endOffset = offset + usable;
            long endLines = lineNumber + processedLines;

            if (entries.Count == 0)
            {
                // 游标之后只有续行（没有能解析的日志头），直接跳过这些行
                _outbox.SetCursor(cursorKey, EncodeCursor(endOffset, endLines));
                return 0;
            }

            bool reachedEnd = offset + usable >= length;
            bool idle = _utcNow() - info.LastWriteTimeUtc >= _idleWindow;
            int processCount = entries.Count;
            // 只有「文件已空闲且已读到末尾」才发送最后一条；否则它可能还在写，
            // 或者续行还在本次读取上限之外，留到下次从它的起始位置重读。
            if (!(idle && reachedEnd)) processCount = entries.Count - 1;
            // 单条日志本身就超过一次读取上限时不能原地打转，先发送这一条
            if (processCount == 0 && !reachedEnd) processCount = 1;

            long newOffset;
            long newLines;
            if (processCount >= entries.Count)
            {
                newOffset = endOffset;
                newLines = endLines;
            }
            else
            {
                HoldingEntry hold = entries[processCount];
                newOffset = hold.StartOffset;
                newLines = hold.StartLine - 1;
            }

            int enqueued = 0;
            for (int i = 0; i < processCount; i++)
            {
                if (Enqueue(entries[i], fileName)) enqueued++;
            }
            _outbox.SetCursor(cursorKey, EncodeCursor(newOffset, newLines));
            return enqueued;
        }

        private bool Enqueue(HoldingEntry entry, string fileName)
        {
            string line = ProgramLogService.FormatLine(entry.Entry);
            var payload = new Dictionary<string, object>
            {
                ["file"] = fileName,
                ["lineNumber"] = entry.StartLine,
                ["line"] = line,
                ["time"] = entry.Entry.Time.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                ["level"] = entry.Entry.Level,
                ["logger"] = entry.Entry.Logger,
                ["message"] = entry.Entry.Message ?? string.Empty,
            };

            // 含起始内容摘要：文件被截断重写时，同一行号的新内容不会被当成旧事件
            string identity = string.Join("|",
                fileName,
                entry.StartOffset.ToString(CultureInfo.InvariantCulture),
                entry.StartLine.ToString(CultureInfo.InvariantCulture),
                entry.Entry.Time.Ticks.ToString(CultureInfo.InvariantCulture),
                entry.Entry.Level ?? string.Empty,
                entry.Entry.Logger ?? string.Empty);

            return _outbox.Enqueue(new OutboxRecord
            {
                EventId = "pl-" + ShortHash(identity),
                Type = "program-log",
                OccurredAt = UploadTime.Format(entry.Entry.Time),
                Level = entry.Entry.Level,
                PayloadJson = JsonSerializer.Serialize(payload, UploadJson.Options),
            });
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

        private sealed class HoldingEntry
        {
            public HoldingEntry(ProgramLogEntry entry, long startOffset, long startLine)
            {
                Entry = entry;
                StartOffset = startOffset;
                StartLine = startLine;
            }

            public ProgramLogEntry Entry { get; }
            public long StartOffset { get; }
            public long StartLine { get; }
        }
    }
}
