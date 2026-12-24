using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Text;

namespace ShaoLu.Services.Upload
{
    /// <summary>待上传队列里的一条记录。</summary>
    public sealed class OutboxRecord
    {
        public string EventId { get; set; }
        public string Type { get; set; }
        public string OccurredAt { get; set; }
        public string Level { get; set; }
        public string PayloadJson { get; set; }
    }

    /// <summary>
    /// 本机待发队列（SQLite）：先落盘再发送，发送成功才删除；同时保存各采集源的游标。
    /// 数据库在 %AppData%\AutoShaoLu\upload_outbox.db，独立于执行记录库。
    /// </summary>
    public sealed class UploadOutbox : IDisposable
    {
        public const long DefaultMaxPendingBytes = 200L * 1024 * 1024;
        private const int RejectedRetentionDays = 7;

        private readonly string _dbPath;

        public UploadOutbox(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath)) throw new ArgumentException("待发队列路径不能为空。", nameof(dbPath));
            _dbPath = dbPath;
        }

        /// <summary>默认队列数据库路径</summary>
        public static string DefaultPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AutoShaoLu", "upload_outbox.db");

        private SQLiteConnection Open()
        {
            var builder = new SQLiteConnectionStringBuilder { DataSource = _dbPath, Version = 3 };
            var connection = new SQLiteConnection(builder.ConnectionString);
            connection.Open();
            return connection;
        }

        /// <summary>建表（可重复调用）。数据库放在网络盘或只读目录时会抛异常，由调用方记诊断。</summary>
        public void Initialize()
        {
            string dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using (var connection = Open())
            {
                using (var pragma = connection.CreateCommand())
                {
                    // WAL 让界面线程/主程序写入时上传器仍能读
                    pragma.CommandText = "PRAGMA journal_mode=WAL;";
                    pragma.ExecuteScalar();
                }

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
CREATE TABLE IF NOT EXISTS upload_outbox (
    EventId TEXT PRIMARY KEY NOT NULL,
    Type TEXT NOT NULL,
    OccurredAt TEXT NOT NULL,
    Level TEXT NULL,
    PayloadJson TEXT NOT NULL,
    Status INTEGER NOT NULL DEFAULT 0,
    EnqueuedAtUtc TEXT NOT NULL,
    LastError TEXT NULL
);
CREATE INDEX IF NOT EXISTS ix_upload_outbox_pending ON upload_outbox(Status, EnqueuedAtUtc);
CREATE TABLE IF NOT EXISTS upload_cursor (
    Key TEXT PRIMARY KEY NOT NULL,
    Value TEXT NOT NULL,
    UpdatedAtUtc TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS upload_meta (
    Key TEXT PRIMARY KEY NOT NULL,
    Value TEXT NOT NULL
);";
                    command.ExecuteNonQuery();
                }
            }
        }

        /// <summary>入队；同一 EventId 已存在（待发或已拒绝）时返回 false，不会重复入队。</summary>
        public bool Enqueue(OutboxRecord record)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));
            if (string.IsNullOrEmpty(record.EventId)) throw new ArgumentException("EventId 不能为空。", nameof(record));

            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"INSERT OR IGNORE INTO upload_outbox
 (EventId, Type, OccurredAt, Level, PayloadJson, Status, EnqueuedAtUtc, LastError)
 VALUES (@EventId, @Type, @OccurredAt, @Level, @PayloadJson, 0, @EnqueuedAtUtc, NULL)";
            command.Parameters.AddWithValue("@EventId", record.EventId);
            command.Parameters.AddWithValue("@Type", record.Type ?? string.Empty);
            command.Parameters.AddWithValue("@OccurredAt", record.OccurredAt ?? string.Empty);
            command.Parameters.AddWithValue("@Level", (object)record.Level ?? DBNull.Value);
            command.Parameters.AddWithValue("@PayloadJson", record.PayloadJson ?? "null");
            command.Parameters.AddWithValue("@EnqueuedAtUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            return command.ExecuteNonQuery() > 0;
        }

        /// <summary>按入队顺序取待发记录（Status=0）。</summary>
        public List<OutboxRecord> GetPending(int limit)
        {
            var result = new List<OutboxRecord>();
            if (limit <= 0) return result;

            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"SELECT EventId, Type, OccurredAt, Level, PayloadJson
 FROM upload_outbox WHERE Status = 0 ORDER BY rowid LIMIT @Limit";
            command.Parameters.AddWithValue("@Limit", limit);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new OutboxRecord
                {
                    EventId = reader.GetString(0),
                    Type = reader.GetString(1),
                    OccurredAt = reader.GetString(2),
                    Level = reader.IsDBNull(3) ? null : reader.GetString(3),
                    PayloadJson = reader.GetString(4),
                });
            }
            return result;
        }

        /// <summary>删除已送达（accepted/duplicate）的记录。</summary>
        public int DeleteEvents(IEnumerable<string> eventIds)
        {
            int removed = 0;
            using (var connection = Open())
            using (var transaction = connection.BeginTransaction())
            {
                foreach (string eventId in eventIds)
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "DELETE FROM upload_outbox WHERE EventId = @EventId AND Status = 0";
                    command.Parameters.AddWithValue("@EventId", eventId);
                    removed += command.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            return removed;
        }

        /// <summary>
        /// 应用服务端逐条结果：accepted/duplicate 删除；rejected 标记为已拒绝（不再重试）；
        /// 其它状态（或结果里没有的）保留待发。
        /// </summary>
        public void ApplyResults(IEnumerable<UploadRecordResult> results)
        {
            if (results == null) return;
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            foreach (var result in results)
            {
                if (result == null || string.IsNullOrEmpty(result.EventId)) continue;
                string status = (result.Status ?? string.Empty).Trim().ToLowerInvariant();
                if (status == "accepted" || status == "duplicate")
                {
                    using var delete = connection.CreateCommand();
                    delete.Transaction = transaction;
                    delete.CommandText = "DELETE FROM upload_outbox WHERE EventId = @EventId AND Status = 0";
                    delete.Parameters.AddWithValue("@EventId", result.EventId);
                    delete.ExecuteNonQuery();
                }
                else if (status == "rejected")
                {
                    using var reject = connection.CreateCommand();
                    reject.Transaction = transaction;
                    reject.CommandText = @"UPDATE upload_outbox SET Status = 1, LastError = @Error
 WHERE EventId = @EventId AND Status = 0";
                    reject.Parameters.AddWithValue("@Error", (object)result.Error ?? string.Empty);
                    reject.Parameters.AddWithValue("@EventId", result.EventId);
                    reject.ExecuteNonQuery();
                }
            }
            transaction.Commit();
        }

        public int CountPending()
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM upload_outbox WHERE Status = 0";
            return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        public int CountRejected()
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM upload_outbox WHERE Status = 1";
            return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        /// <summary>删除超过保留期的已拒绝记录，避免异常数据无限堆积。</summary>
        public int PruneRejected(DateTime cutoffUtc)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM upload_outbox WHERE Status = 1 AND EnqueuedAtUtc < @Cutoff";
            command.Parameters.AddWithValue("@Cutoff", cutoffUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            return command.ExecuteNonQuery();
        }

        /// <summary>待发数据超过上限时丢弃最旧的待发记录，直到降到约 80% 以下；返回丢弃条数。</summary>
        public int TrimToLimit(long maxPendingBytes)
        {
            if (maxPendingBytes <= 0) return 0;

            using var connection = Open();
            var rows = new List<(long RowId, long Bytes)>();
            long total = 0;
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"SELECT rowid, LENGTH(CAST(PayloadJson AS BLOB))
 FROM upload_outbox WHERE Status = 0 ORDER BY rowid";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    long rowId = reader.GetInt64(0);
                    long bytes = reader.GetInt64(1);
                    rows.Add((rowId, bytes));
                    total += bytes;
                }
            }
            if (total <= maxPendingBytes) return 0;

            long target = (long)(maxPendingBytes * 0.8);
            long toFree = total - target;
            var drop = new List<long>();
            long freed = 0;
            foreach (var row in rows)
            {
                if (freed >= toFree) break;
                drop.Add(row.RowId);
                freed += row.Bytes;
            }
            if (drop.Count == 0) return 0;

            using var transaction = connection.BeginTransaction();
            foreach (long rowId in drop)
            {
                using var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM upload_outbox WHERE rowid = @RowId AND Status = 0";
                delete.Parameters.AddWithValue("@RowId", rowId);
                delete.ExecuteNonQuery();
            }
            transaction.Commit();
            return drop.Count;
        }

        /// <summary>读取采集游标（不存在返回 null）。</summary>
        public string GetCursor(string key)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Value FROM upload_cursor WHERE Key = @Key";
            command.Parameters.AddWithValue("@Key", key);
            object value = command.ExecuteScalar();
            return value == null || value == DBNull.Value ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        /// <summary>保存采集游标（覆盖写）。</summary>
        public void SetCursor(string key, string value)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"INSERT OR REPLACE INTO upload_cursor (Key, Value, UpdatedAtUtc)
 VALUES (@Key, @Value, @UpdatedAtUtc)";
            command.Parameters.AddWithValue("@Key", key);
            command.Parameters.AddWithValue("@Value", value ?? string.Empty);
            command.Parameters.AddWithValue("@UpdatedAtUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }

        /// <summary>连接按操作开关，没有需要释放的长期资源。</summary>
        public void Dispose()
        {
        }
    }
}
