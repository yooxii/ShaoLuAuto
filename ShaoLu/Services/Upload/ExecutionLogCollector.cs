using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ShaoLu.Services.Upload
{
    /// <summary>
    /// 增量采集执行记录（%AppData%\AutoShaoLu\execution_log.db）。
    /// 主表 step_execution_log 与按工程分出的 StepLog_* 表各自按自增 Id 推进游标，
    /// 每张表用 Id 生成稳定的 EventId，重复读取不会重复入库。
    /// </summary>
    public sealed class ExecutionLogCollector
    {
        private readonly UploadOutbox _outbox;
        private readonly string _databasePath;
        private readonly int _pageSize;

        public ExecutionLogCollector(UploadOutbox outbox, string databasePath = null, int pageSize = 500)
        {
            _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
            _databasePath = string.IsNullOrWhiteSpace(databasePath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "AutoShaoLu", "execution_log.db")
                : databasePath;
            _pageSize = Math.Max(1, pageSize);
        }

        /// <summary>扫描执行记录库，把新记录入队并推进游标；返回本次入队的条数。</summary>
        public int Collect()
        {
            if (!File.Exists(_databasePath)) return 0;

            var builder = new SQLiteConnectionStringBuilder { DataSource = _databasePath, Version = 3 };
            using var connection = new SQLiteConnection(builder.ConnectionString);
            connection.Open();

            var tables = ListLogTables(connection);
            int total = 0;
            foreach (string table in tables)
            {
                try
                {
                    total += CollectTable(connection, table);
                }
                catch (Exception ex)
                {
                    UploadDiagnostics.Write("采集执行记录失败（" + table + "）：" + ex.Message);
                }
            }
            return total;
        }

        private static List<string> ListLogTables(SQLiteConnection connection)
        {
            var tables = new List<string>();
            using var command = connection.CreateCommand();
            command.CommandText = @"SELECT name FROM sqlite_master
 WHERE type = 'table' AND (LOWER(name) IN ('stepexecutionlog', 'step_execution_log') OR name LIKE 'StepLog\_%' ESCAPE '\')
 ORDER BY name";
            using var reader = command.ExecuteReader();
            while (reader.Read()) tables.Add(reader.GetString(0));
            return tables;
        }

        private int CollectTable(SQLiteConnection connection, string table)
        {
            string cursorKey = "execution-log:" + table;
            long lastId = 0;
            long.TryParse(_outbox.GetCursor(cursorKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out lastId);
            if (lastId < 0) lastId = 0;

            string quoted = "\"" + table.Replace("\"", "\"\"") + "\"";
            using var command = connection.CreateCommand();
            command.CommandText = @"SELECT Id, StepUid, StepFileName, StepName, InputText, OCRText,
 ExecutionTimeMs, IsTrue, Similarity, ThreadName, TextSource, ErrorMessage, ExecutedAt, Details
 FROM " + quoted + " WHERE Id > @LastId ORDER BY Id LIMIT @Limit";
            command.Parameters.AddWithValue("@LastId", lastId);
            command.Parameters.AddWithValue("@Limit", _pageSize);

            var rows = new List<ExecutionRow>();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read()) rows.Add(ReadRow(reader, table));
            }
            if (rows.Count == 0) return 0;

            int enqueued = 0;
            foreach (var row in rows)
            {
                try
                {
                    if (Enqueue(row)) enqueued++;
                }
                catch (Exception ex)
                {
                    // 这一条没写进待发队列：不推进游标，下次重试
                    UploadDiagnostics.Write("执行记录入队失败（" + table + " #" + row.Id + "）：" + ex.Message);
                    break;
                }
                lastId = row.Id;
            }
            if (lastId > 0) _outbox.SetCursor(cursorKey, lastId.ToString(CultureInfo.InvariantCulture));
            return enqueued;
        }

        private bool Enqueue(ExecutionRow row)
        {
            var payload = new Dictionary<string, object>
            {
                ["id"] = row.Id,
                ["table"] = row.Table,
                ["stepUid"] = row.StepUid,
                ["stepFileName"] = row.StepFileName,
                ["stepName"] = row.StepName,
                ["inputText"] = row.InputText,
                ["ocrText"] = row.OcrText,
                ["executionTimeMs"] = row.ExecutionTimeMs,
                ["isTrue"] = row.IsTrue,
                ["similarity"] = row.Similarity,
                ["threadName"] = row.ThreadName,
                ["textSource"] = row.TextSource,
                ["errorMessage"] = row.ErrorMessage,
                ["executedAt"] = row.ExecutedAtText,
                ["details"] = row.Details,
            };
            string level = !string.IsNullOrEmpty(row.ErrorMessage) ? "Error" : (row.IsTrue == false ? "Warn" : "Info");
            return _outbox.Enqueue(new OutboxRecord
            {
                EventId = "ex-" + ShortHash(row.Table + ":" + row.Id.ToString(CultureInfo.InvariantCulture)),
                Type = "execution-log",
                OccurredAt = row.OccurredAt,
                Level = level,
                PayloadJson = JsonSerializer.Serialize(payload, UploadJson.Options),
            });
        }

        private static ExecutionRow ReadRow(SQLiteDataReader reader, string table)
        {
            object executedRaw = reader.IsDBNull(12) ? null : reader.GetValue(12);
            DateTime executedAt = ToDateTime(executedRaw);
            return new ExecutionRow
            {
                Id = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                Table = table,
                StepUid = AsString(reader, 1),
                StepFileName = AsString(reader, 2),
                StepName = AsString(reader, 3),
                InputText = AsString(reader, 4),
                OcrText = AsString(reader, 5),
                ExecutionTimeMs = AsNullableDouble(reader, 6),
                IsTrue = AsNullableBool(reader, 7),
                Similarity = AsNullableDouble(reader, 8),
                ThreadName = AsString(reader, 9),
                TextSource = AsString(reader, 10),
                ErrorMessage = AsString(reader, 11),
                ExecutedAtText = UploadTime.Format(executedAt),
                OccurredAt = UploadTime.Format(executedAt),
                Details = AsString(reader, 13),
            };
        }

        private static string AsString(SQLiteDataReader reader, int ordinal)
        {
            if (reader.IsDBNull(ordinal)) return null;
            object value = reader.GetValue(ordinal);
            if (value is byte[] bytes && bytes.Length == 16) return new Guid(bytes).ToString();
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static double? AsNullableDouble(SQLiteDataReader reader, int ordinal)
        {
            if (reader.IsDBNull(ordinal)) return null;
            try { return Convert.ToDouble(reader.GetValue(ordinal), CultureInfo.InvariantCulture); }
            catch { return null; }
        }

        private static bool? AsNullableBool(SQLiteDataReader reader, int ordinal)
        {
            if (reader.IsDBNull(ordinal)) return null;
            object value = reader.GetValue(ordinal);
            try { return Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0; }
            catch
            {
                if (bool.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out bool parsed)) return parsed;
                return null;
            }
        }

        private static DateTime ToDateTime(object value)
        {
            if (value is DateTime dateTime) return dateTime;
            string text = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed))
                return parsed;
            return DateTime.Now;
        }

        private static string ShortHash(string text)
        {
            using var sha = SHA256.Create();
            byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            var sb = new StringBuilder(32);
            for (int i = 0; i < 16; i++) sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private sealed class ExecutionRow
        {
            public long Id { get; set; }
            public string Table { get; set; }
            public string StepUid { get; set; }
            public string StepFileName { get; set; }
            public string StepName { get; set; }
            public string InputText { get; set; }
            public string OcrText { get; set; }
            public double? ExecutionTimeMs { get; set; }
            public bool? IsTrue { get; set; }
            public double? Similarity { get; set; }
            public string ThreadName { get; set; }
            public string TextSource { get; set; }
            public string ErrorMessage { get; set; }
            public string ExecutedAtText { get; set; }
            public string OccurredAt { get; set; }
            public string Details { get; set; }
        }
    }
}
