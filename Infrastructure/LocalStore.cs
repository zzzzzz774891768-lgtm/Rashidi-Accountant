using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Infrastructure
{
    /// <summary>
    /// SQLite cache and transactional outbox. All access to a given database path is serialized
    /// inside the process. Remote pulls and local writes are applied atomically to avoid a
    /// partially updated cache/outbox and to reduce SQLITE_BUSY/Database is locked failures.
    /// </summary>
    public sealed class LocalStore
    {
        private static readonly ConcurrentDictionary<string, object> DatabaseLocks =
            new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        private readonly string _dbPath;
        private readonly string _sessionPath;
        private readonly string _savedAccountsPath;
        private static readonly object SavedAccountsLock = new object();
        private readonly string _connectionString;
        private readonly object _databaseLock;

        private static readonly object DataFolderLock = new object();
        private static string _resolvedDataFolder;

        /// <summary>
        /// Uses &lt;AppFolder&gt;\Data when the app is installed outside the system drive (e.g. D:\)
        /// and that directory is writable, so sessions and SQLite data survive Deep Freeze on C:\.
        /// Falls back safely to %LOCALAPPDATA%\RashidiAccountant otherwise.
        /// </summary>
        public static string ResolveDataFolder()
        {
            if (!String.IsNullOrEmpty(_resolvedDataFolder)) return _resolvedDataFolder;
            lock (DataFolderLock)
            {
                if (!String.IsNullOrEmpty(_resolvedDataFolder)) return _resolvedDataFolder;
                var localFallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RashidiAccountant");
                try
                {
                    var baseDir = AppDomain.CurrentDomain.BaseDirectory ?? String.Empty;
                    var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\\";
                    var appRoot = String.IsNullOrWhiteSpace(baseDir) ? systemRoot : Path.GetPathRoot(baseDir);
                    if (!String.IsNullOrWhiteSpace(appRoot) &&
                        !String.Equals(appRoot.TrimEnd('\\'), systemRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    {
                        var portableFolder = Path.Combine(baseDir, "Data");
                        Directory.CreateDirectory(portableFolder);
                        var probe = Path.Combine(portableFolder, ".write_probe_" + Guid.NewGuid().ToString("N") + ".tmp");
                        File.WriteAllText(probe, "ok");
                        try { File.Delete(probe); } catch { }
                        MigrateLegacyDataOnce(localFallback, portableFolder);
                        _resolvedDataFolder = portableFolder;
                        return _resolvedDataFolder;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning("Falling back to LocalApplicationData storage: " + ex.Message);
                }
                Directory.CreateDirectory(localFallback);
                _resolvedDataFolder = localFallback;
                return _resolvedDataFolder;
            }
        }

        private static void MigrateLegacyDataOnce(string legacyFolder, string targetFolder)
        {
            try
            {
                if (!Directory.Exists(legacyFolder) || String.Equals(legacyFolder, targetFolder, StringComparison.OrdinalIgnoreCase)) return;
                foreach (var pattern in new[] { "*.dpapi", "*.db" })
                {
                    foreach (var srcFile in Directory.GetFiles(legacyFolder, pattern))
                    {
                        var destFile = Path.Combine(targetFolder, Path.GetFileName(srcFile));
                        if (!File.Exists(destFile))
                        {
                            try { File.Copy(srcFile, destFile, false); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        public LocalStore(string storageScope = null)
        {
            var folder = ResolveDataFolder();
            Directory.CreateDirectory(folder);
            var safeScope = String.IsNullOrWhiteSpace(storageScope)
                ? "auth"
                : System.Text.RegularExpressions.Regex.Replace(storageScope, @"[^A-Za-z0-9_-]", "_");
            _dbPath = Path.Combine(folder, "rashidi-local-" + safeScope + "-x86.db");
            _sessionPath = String.Equals(safeScope, "auth", StringComparison.Ordinal)
                ? Path.Combine(folder, "session.dpapi")
                : Path.Combine(folder, "session-" + safeScope + ".dpapi");
            _savedAccountsPath = Path.Combine(folder, "saved-accounts.dpapi");
            _databaseLock = DatabaseLocks.GetOrAdd(_dbPath, path => new object());
            // Do not use connection pooling for this small single-user desktop cache. A pooled
            // connection can retain locks longer than the calling method's using scope.
            _connectionString = "Data Source=" + _dbPath + ";Version=3;Pooling=False;Default Timeout=60;";

            lock (_databaseLock)
            {
                bool quarantined = false;
                try
                {
                    if (File.Exists(_dbPath))
                    {
                        using (var probe = new SQLiteConnection(_connectionString))
                        {
                            probe.Open();
                            using (var qc = probe.CreateCommand())
                            {
                                qc.CommandText = "PRAGMA busy_timeout=60000;";
                                qc.ExecuteNonQuery();
                                qc.CommandText = "PRAGMA quick_check(1);";
                                var qcResult = Convert.ToString(qc.ExecuteScalar());
                                if (!String.Equals(qcResult, "ok", StringComparison.OrdinalIgnoreCase))
                                    quarantined = true;
                            }
                        }
                    }
                }
                catch (SQLiteException ex)
                {
                    if (ex.ResultCode == SQLiteErrorCode.Corrupt || ex.ResultCode == SQLiteErrorCode.NotADb)
                        quarantined = true;
                    else
                        throw;
                }
                if (quarantined)
                    QuarantineDatabaseFilesAtomically();
                using (var db = Open())
                {
                    // WAL is persistent database state. Set it once when the store is created,
                    // never from every connection open (which can itself contend for a lock).
                    using (var pragma = db.CreateCommand())
                    {
                        pragma.CommandText = "PRAGMA busy_timeout=60000";
                        pragma.ExecuteNonQuery();
                        pragma.CommandText = "PRAGMA journal_mode";
                        var currentJournalMode = Convert.ToString(pragma.ExecuteScalar());
                        if (!String.Equals(currentJournalMode, "wal", StringComparison.OrdinalIgnoreCase))
                        {
                            pragma.CommandText = "PRAGMA journal_mode=WAL";
                            var enabledJournalMode = Convert.ToString(pragma.ExecuteScalar());
                            if (!String.Equals(enabledJournalMode, "wal", StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("تعذر تفعيل وضع SQLite WAL لقاعدة البيانات المحلية.");
                        }
                        pragma.CommandText = "PRAGMA synchronous=NORMAL";
                        pragma.ExecuteNonQuery();
                    }
                    using (var cmd = db.CreateCommand())
                    {
                        cmd.CommandText = "CREATE TABLE IF NOT EXISTS cloud_nodes (collection TEXT NOT NULL, node_id TEXT NOT NULL, raw_json TEXT NOT NULL, updated_at INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(collection,node_id));" +
                                          "CREATE TABLE IF NOT EXISTS sync_outbox (seq INTEGER PRIMARY KEY AUTOINCREMENT, collection TEXT NOT NULL, node_id TEXT NOT NULL, operation TEXT NOT NULL, raw_json TEXT NOT NULL, created_at INTEGER NOT NULL, room_wipe_epoch INTEGER NOT NULL DEFAULT 0, retry_count INTEGER NOT NULL DEFAULT 0, last_error TEXT NOT NULL DEFAULT '', next_retry_at INTEGER NOT NULL DEFAULT 0);" +
                                          "CREATE TABLE IF NOT EXISTS sync_quarantine (seq INTEGER PRIMARY KEY AUTOINCREMENT, orig_seq INTEGER, collection TEXT NOT NULL, node_id TEXT NOT NULL, operation TEXT NOT NULL, raw_json TEXT, created_at INTEGER NOT NULL, quarantined_at INTEGER NOT NULL, retry_count INTEGER NOT NULL DEFAULT 0, last_error TEXT, room_wipe_epoch INTEGER NOT NULL DEFAULT 0, retryable INTEGER NOT NULL DEFAULT 1);" +
                                          "CREATE TABLE IF NOT EXISTS local_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);";
                        cmd.ExecuteNonQuery();
                    }
                    bool hasEpoch = false;
                    bool hasRetryCount = false;
                    bool hasLastError = false;
                    bool hasNextRetryAt = false;
                    using (var check = db.CreateCommand())
                    {
                        check.CommandText = "PRAGMA table_info(sync_outbox)";
                        using (var reader = check.ExecuteReader())
                            while (reader.Read())
                            {
                                var col = Convert.ToString(reader[1]);
                                if (String.Equals(col, "room_wipe_epoch", StringComparison.OrdinalIgnoreCase)) hasEpoch = true;
                                else if (String.Equals(col, "retry_count", StringComparison.OrdinalIgnoreCase)) hasRetryCount = true;
                                else if (String.Equals(col, "last_error", StringComparison.OrdinalIgnoreCase)) hasLastError = true;
                                else if (String.Equals(col, "next_retry_at", StringComparison.OrdinalIgnoreCase)) hasNextRetryAt = true;
                            }
                    }
                    if (!hasEpoch)
                    {
                        using (var migrate = db.CreateCommand())
                        {
                            migrate.CommandText = "ALTER TABLE sync_outbox ADD COLUMN room_wipe_epoch INTEGER NOT NULL DEFAULT 0";
                            migrate.ExecuteNonQuery();
                        }
                    }
                    if (!hasRetryCount)
                    {
                        using (var migrate = db.CreateCommand())
                        {
                            migrate.CommandText = "ALTER TABLE sync_outbox ADD COLUMN retry_count INTEGER NOT NULL DEFAULT 0";
                            migrate.ExecuteNonQuery();
                        }
                    }
                    if (!hasLastError)
                    {
                        using (var migrate = db.CreateCommand())
                        {
                            migrate.CommandText = "ALTER TABLE sync_outbox ADD COLUMN last_error TEXT NOT NULL DEFAULT ''";
                            migrate.ExecuteNonQuery();
                        }
                    }
                    if (!hasNextRetryAt)
                    {
                        using (var migrate = db.CreateCommand())
                        {
                            migrate.CommandText = "ALTER TABLE sync_outbox ADD COLUMN next_retry_at INTEGER NOT NULL DEFAULT 0";
                            migrate.ExecuteNonQuery();
                        }
                    }
                    bool quarantineHasEpoch = false;
                    bool quarantineHasRetryCount = false;
                    bool quarantineHasLastError = false;
                    bool quarantineHasRetryable = false;
                    using (var check = db.CreateCommand())
                    {
                        check.CommandText = "PRAGMA table_info(sync_quarantine)";
                        using (var reader = check.ExecuteReader())
                            while (reader.Read())
                            {
                                var column = Convert.ToString(reader[1]);
                                if (String.Equals(column, "room_wipe_epoch", StringComparison.OrdinalIgnoreCase)) quarantineHasEpoch = true;
                                else if (String.Equals(column, "retry_count", StringComparison.OrdinalIgnoreCase)) quarantineHasRetryCount = true;
                                else if (String.Equals(column, "last_error", StringComparison.OrdinalIgnoreCase)) quarantineHasLastError = true;
                                else if (String.Equals(column, "retryable", StringComparison.OrdinalIgnoreCase)) quarantineHasRetryable = true;
                            }
                    }
                    if (!quarantineHasRetryCount)
                    {
                        using (var migrate = db.CreateCommand()) { migrate.CommandText = "ALTER TABLE sync_quarantine ADD COLUMN retry_count INTEGER NOT NULL DEFAULT 0"; migrate.ExecuteNonQuery(); }
                    }
                    if (!quarantineHasLastError)
                    {
                        using (var migrate = db.CreateCommand()) { migrate.CommandText = "ALTER TABLE sync_quarantine ADD COLUMN last_error TEXT"; migrate.ExecuteNonQuery(); }
                    }
                    if (!quarantineHasEpoch)
                    {
                        using (var migrate = db.CreateCommand())
                        {
                            migrate.CommandText = "ALTER TABLE sync_quarantine ADD COLUMN room_wipe_epoch INTEGER NOT NULL DEFAULT 0";
                            migrate.ExecuteNonQuery();
                        }
                    }
                    if (!quarantineHasRetryable)
                    {
                        using (var migrate = db.CreateCommand())
                        {
                            migrate.CommandText = "ALTER TABLE sync_quarantine ADD COLUMN retryable INTEGER NOT NULL DEFAULT 1";
                            migrate.ExecuteNonQuery();
                        }
                    }
                    using (var index = db.CreateCommand())
                    {
                        index.CommandText = "CREATE INDEX IF NOT EXISTS ix_sync_outbox_collection_node ON sync_outbox(collection,node_id,seq);" +
                                            "CREATE INDEX IF NOT EXISTS ix_cloud_nodes_collection ON cloud_nodes(collection,node_id);";
                        index.ExecuteNonQuery();
                    }
                }
            }
        }

        private void QuarantineDatabaseFilesAtomically()
        {
            var stamp = FirebaseRestClient.TrustedServerNowMs().ToString(System.Globalization.CultureInfo.InvariantCulture) + "." + Guid.NewGuid().ToString("N").Substring(0, 8);
            var moved = new List<Tuple<string, string>>();
            try
            {
                foreach (var source in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
                {
                    if (!File.Exists(source)) continue;
                    var destination = source + ".corrupt." + stamp;
                    File.Move(source, destination);
                    moved.Add(Tuple.Create(source, destination));
                }
            }
            catch (Exception ex)
            {
                for (var i = moved.Count - 1; i >= 0; i--)
                {
                    try { if (!File.Exists(moved[i].Item1) && File.Exists(moved[i].Item2)) File.Move(moved[i].Item2, moved[i].Item1); }
                    catch (Exception rollbackError) { System.Diagnostics.Trace.TraceError("SQLite quarantine rollback failed: " + rollbackError.Message); }
                }
                throw new InvalidOperationException("قاعدة البيانات المحلية تالفة وتعذر حجر ملفات SQLite كوحدة واحدة؛ تمت محاولة التراجع عن النقل الجزئي: " + ex.Message, ex);
            }
        }

        private SQLiteConnection Open()
        {
            var connection = new SQLiteConnection(_connectionString);
            connection.Open();
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "PRAGMA busy_timeout=60000; PRAGMA synchronous=NORMAL;";
                cmd.ExecuteNonQuery();
            }
            return connection;
        }

        public void SaveNode(string collection, string id, string rawJson, long updatedAt)
        {
            if (String.IsNullOrWhiteSpace(collection) || String.IsNullOrWhiteSpace(id))
                throw new ArgumentException("اسم المجموعة ومعرف السجل مطلوبان.");
            JObject parsed;
            try { parsed = JToken.Parse(rawJson ?? String.Empty) as JObject; }
            catch (Exception ex) { throw new InvalidOperationException("تم رفض حفظ JSON غير صالح في التخزين المحلي.", ex); }
            if (parsed == null) throw new InvalidOperationException("يجب أن يكون السجل المحفوظ كائن JSON.");
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "INSERT OR REPLACE INTO cloud_nodes(collection,node_id,raw_json,updated_at) VALUES(@c,@i,@j,@u)";
                cmd.Parameters.AddWithValue("@c", collection); cmd.Parameters.AddWithValue("@i", id);
                cmd.Parameters.AddWithValue("@j", rawJson); cmd.Parameters.AddWithValue("@u", updatedAt);
                cmd.ExecuteNonQuery();
            }
        }

        public string GetNode(string collection, string id)
        {
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT raw_json FROM cloud_nodes WHERE collection=@c AND node_id=@i";
                cmd.Parameters.AddWithValue("@c", collection); cmd.Parameters.AddWithValue("@i", id);
                return Convert.ToString(cmd.ExecuteScalar());
            }
        }

        public Dictionary<string, string> GetCollection(string collection)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT node_id,raw_json FROM cloud_nodes WHERE collection=@c ORDER BY node_id";
                cmd.Parameters.AddWithValue("@c", collection);
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read()) result[Convert.ToString(reader[0])] = Convert.ToString(reader[1]);
            }
            return result;
        }

        /// <summary>Returns row counts using SQLite COUNT without materializing JSON rows in memory.</summary>
        public Dictionary<string, int> GetCollectionCounts(IEnumerable<string> collections)
        {
            var names = (collections ?? Enumerable.Empty<string>())
                .Where(x => !String.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var name in names) result[name] = 0;
            if (names.Count == 0) return result;

            lock (_databaseLock)
            using (var db = Open())
            {
                const int chunkSize = 500;
                for (var offset = 0; offset < names.Count; offset += chunkSize)
                {
                    var count = Math.Min(chunkSize, names.Count - offset);
                    using (var cmd = db.CreateCommand())
                    {
                        var parameters = new List<string>(count);
                        for (var i = 0; i < count; i++)
                        {
                            var parameter = "@c" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            parameters.Add(parameter);
                            cmd.Parameters.AddWithValue(parameter, names[offset + i]);
                        }
                        cmd.CommandText = "SELECT collection, COUNT(*) FROM cloud_nodes WHERE collection IN (" +
                            String.Join(",", parameters) + ") GROUP BY collection";
                        using (var reader = cmd.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                var collection = Convert.ToString(reader[0]);
                                if (result.ContainsKey(collection)) result[collection] = Convert.ToInt32(reader[1]);
                            }
                        }
                    }
                }
            }
            return result;
        }

        /// <summary>Reads several collections through one SQLite connection and one serialized snapshot.</summary>
        public Dictionary<string, Dictionary<string, string>> GetCollections(IEnumerable<string> collections)
        {
            var names = (collections ?? Enumerable.Empty<string>())
                .Where(x => !String.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
            var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            foreach (var name in names) result[name] = new Dictionary<string, string>(StringComparer.Ordinal);
            if (names.Count == 0) return result;

            lock (_databaseLock)
            using (var db = Open())
            {
                const int chunkSize = 500;
                for (var offset = 0; offset < names.Count; offset += chunkSize)
                {
                    var count = Math.Min(chunkSize, names.Count - offset);
                    using (var cmd = db.CreateCommand())
                    {
                        var parameters = new List<string>(count);
                        for (var i = 0; i < count; i++)
                        {
                            var parameter = "@c" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            parameters.Add(parameter);
                            cmd.Parameters.AddWithValue(parameter, names[offset + i]);
                        }
                        cmd.CommandText = "SELECT collection,node_id,raw_json FROM cloud_nodes WHERE collection IN (" +
                            String.Join(",", parameters) + ") ORDER BY collection,node_id";
                        using (var reader = cmd.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                var collection = Convert.ToString(reader[0]);
                                Dictionary<string, string> target;
                                if (!result.TryGetValue(collection, out target)) continue;
                                target[Convert.ToString(reader[1])] = Convert.ToString(reader[2]);
                            }
                        }
                    }
                }
            }
            return result;
        }

        public void RemoveNode(string collection, string id)
        {
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM cloud_nodes WHERE collection=@c AND node_id=@i";
                cmd.Parameters.AddWithValue("@c", collection); cmd.Parameters.AddWithValue("@i", id);
                cmd.ExecuteNonQuery();
            }
        }

        public void Enqueue(string collection, string id, string operation, string rawJson)
        {
            lock (_databaseLock)
            using (var db = Open())
            using (var tx = db.BeginTransaction())
            {
                long wipeEpoch = 0;
                using (var meta = db.CreateCommand())
                {
                    meta.Transaction = tx; meta.CommandText = "SELECT value FROM local_meta WHERE key='roomWipeEpoch'";
                    Int64.TryParse(Convert.ToString(meta.ExecuteScalar()), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out wipeEpoch);
                }
                using (var cmd = db.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO sync_outbox(collection,node_id,operation,raw_json,created_at,room_wipe_epoch) VALUES(@c,@i,@o,@j,@t,@e)";
                    cmd.Parameters.AddWithValue("@c", collection); cmd.Parameters.AddWithValue("@i", id);
                    cmd.Parameters.AddWithValue("@o", operation); cmd.Parameters.AddWithValue("@j", rawJson ?? "null");
                    cmd.Parameters.AddWithValue("@t", FirebaseRestClient.TrustedServerNowMs()); cmd.Parameters.AddWithValue("@e", wipeEpoch);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }

        public List<PendingOperation> GetPending(int maxCount)
        {
            var list = new List<PendingOperation>();
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT seq,collection,node_id,operation,raw_json,created_at,room_wipe_epoch,retry_count,last_error " +
                    "FROM sync_outbox " +
                    "WHERE (next_retry_at IS NULL OR next_retry_at <= @now) " +
                    "AND NOT EXISTS (SELECT 1 FROM sync_outbox earlier " +
                    "WHERE earlier.collection = sync_outbox.collection " +
                    "AND earlier.node_id = sync_outbox.node_id " +
                    "AND earlier.room_wipe_epoch = sync_outbox.room_wipe_epoch " +
                    "AND earlier.seq < sync_outbox.seq) " +
                    "AND NOT EXISTS (SELECT 1 FROM sync_quarantine q " +
                    "WHERE q.collection = sync_outbox.collection AND q.node_id = sync_outbox.node_id AND q.room_wipe_epoch = sync_outbox.room_wipe_epoch) " +
                    "ORDER BY seq LIMIT @n";
                cmd.Parameters.AddWithValue("@now", FirebaseRestClient.TrustedServerNowMs());
                cmd.Parameters.AddWithValue("@n", maxCount);
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read())
                        list.Add(new PendingOperation
                        {
                            Seq = Convert.ToInt64(reader[0]), Collection = Convert.ToString(reader[1]), Id = Convert.ToString(reader[2]),
                            Operation = Convert.ToString(reader[3]), RawJson = reader[4] == DBNull.Value ? null : Convert.ToString(reader[4]), CreatedAt = Convert.ToInt64(reader[5]),
                            RoomWipeEpoch = Convert.ToInt64(reader[6]),
                            RetryCount = reader[7] == DBNull.Value ? 0 : Convert.ToInt32(reader[7]),
                            LastError = reader[8] == DBNull.Value ? String.Empty : Convert.ToString(reader[8])
                        });
            }
            return list;
        }

        public List<PendingOperation> GetAllUnquarantinedPending()
        {
            var list = new List<PendingOperation>();
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT o.seq,o.collection,o.node_id,o.operation,o.raw_json,o.created_at,o.room_wipe_epoch,o.retry_count,o.last_error " +
                    "FROM sync_outbox o WHERE NOT EXISTS (SELECT 1 FROM sync_quarantine q WHERE q.collection=o.collection AND q.node_id=o.node_id AND q.room_wipe_epoch=o.room_wipe_epoch) ORDER BY o.seq";
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read())
                        list.Add(new PendingOperation
                        {
                            Seq = Convert.ToInt64(reader[0]), Collection = Convert.ToString(reader[1]), Id = Convert.ToString(reader[2]),
                            Operation = Convert.ToString(reader[3]), RawJson = reader[4] == DBNull.Value ? null : Convert.ToString(reader[4]), CreatedAt = Convert.ToInt64(reader[5]),
                            RoomWipeEpoch = Convert.ToInt64(reader[6]),
                            RetryCount = reader[7] == DBNull.Value ? 0 : Convert.ToInt32(reader[7]),
                            LastError = reader[8] == DBNull.Value ? String.Empty : Convert.ToString(reader[8])
                        });
            }
            return list;
        }

        public bool HasPending(string collection, string id)
        {
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM sync_outbox WHERE collection=@c AND node_id=@i";
                cmd.Parameters.AddWithValue("@c", collection); cmd.Parameters.AddWithValue("@i", id);
                return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
            }
        }

        public void RecordPendingFailure(long seq, int retryCount, string error)
        {
            var delayMs = Math.Min(300000L, 5000L * (1L << Math.Min(Math.Max(0, retryCount - 1), 6)));
            var nextRetryAt = FirebaseRestClient.TrustedServerNowMs() + delayMs;
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "UPDATE sync_outbox SET retry_count=@r, last_error=@e, next_retry_at=@t WHERE seq=@s";
                cmd.Parameters.AddWithValue("@r", Math.Max(0, retryCount));
                cmd.Parameters.AddWithValue("@e", (error ?? String.Empty).Length > 500 ? error.Substring(0, 500) : (error ?? String.Empty));
                cmd.Parameters.AddWithValue("@t", nextRetryAt);
                cmd.Parameters.AddWithValue("@s", seq);
                cmd.ExecuteNonQuery();
            }
        }

        public void MovePendingToQuarantine(PendingOperation item, string reason)
        {
            if (item == null) return;
            lock (_databaseLock)
            using (var db = Open())
            using (var tx = db.BeginTransaction())
            {
                using (var cmd = db.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO sync_quarantine(orig_seq,collection,node_id,operation,raw_json,created_at,quarantined_at,retry_count,last_error,room_wipe_epoch) VALUES(@os,@c,@i,@op,@rj,@ca,@qa,@rc,@e,@we)";
                    cmd.Parameters.AddWithValue("@os", item.Seq);
                    cmd.Parameters.AddWithValue("@c", item.Collection ?? String.Empty);
                    cmd.Parameters.AddWithValue("@i", item.Id ?? String.Empty);
                    cmd.Parameters.AddWithValue("@op", item.Operation ?? String.Empty);
                    cmd.Parameters.AddWithValue("@rj", (object)item.RawJson ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@ca", item.CreatedAt);
                    cmd.Parameters.AddWithValue("@qa", FirebaseRestClient.TrustedServerNowMs());
                    cmd.Parameters.AddWithValue("@we", item.RoomWipeEpoch);
                    cmd.Parameters.AddWithValue("@rc", item.RetryCount);
                    var err = reason ?? item.LastError ?? String.Empty;
                    cmd.Parameters.AddWithValue("@e", err.Length > 500 ? err.Substring(0, 500) : err);
                    cmd.ExecuteNonQuery();
                }
                using (var del = db.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM sync_outbox WHERE seq=@s";
                    del.Parameters.AddWithValue("@s", item.Seq);
                    del.ExecuteNonQuery();
                }
                long remainingForNode;
                using (var remaining = db.CreateCommand())
                {
                    remaining.Transaction = tx;
                    remaining.CommandText = "SELECT COUNT(*) FROM sync_outbox WHERE collection=@c AND node_id=@i";
                    remaining.Parameters.AddWithValue("@c", item.Collection ?? String.Empty);
                    remaining.Parameters.AddWithValue("@i", item.Id ?? String.Empty);
                    remainingForNode = Convert.ToInt64(remaining.ExecuteScalar());
                }
                if (remainingForNode == 0L)
                {
                    // A rejected/failed upload is not permission to invalidate the committed
                    // local store version. Do not set updated_at=0: that marker would allow a
                    // later partial/old remote pull to replace the user's local state.
                    // Keep the locally committed node when upload is rejected or retries are
                    // exhausted. It remains recoverable in cloud_nodes and sync_quarantine;
                    // sync must not silently discard the user's data. Remote pulls below also
                    // preserve nodes with an unresolved quarantine record.
                }
                tx.Commit();
            }
        }

        public int GetQuarantinedCount()
        {
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                long epoch = ReadRoomWipeEpoch(db, null);
                cmd.CommandText = "SELECT COUNT(*) FROM sync_quarantine WHERE room_wipe_epoch=@e";
                cmd.Parameters.AddWithValue("@e", epoch);
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
        }

        public string GetQuarantineSummary(int maxItems)
        {
            maxItems = Math.Max(1, Math.Min(10, maxItems));
            var rows = new List<string>();
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                long epoch = ReadRoomWipeEpoch(db, null);
                cmd.CommandText = "SELECT collection,node_id,last_error FROM sync_quarantine WHERE room_wipe_epoch=@e ORDER BY seq DESC LIMIT @n";
                cmd.Parameters.AddWithValue("@e", epoch);
                cmd.Parameters.AddWithValue("@n", maxItems);
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var collection = reader.IsDBNull(0) ? String.Empty : reader.GetString(0);
                        var nodeId = reader.IsDBNull(1) ? String.Empty : reader.GetString(1);
                        var reason = reader.IsDBNull(2) ? String.Empty : reader.GetString(2);
                        reason = (reason ?? String.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
                        if (reason.Length > 160) reason = reason.Substring(0, 160) + "…";
                        rows.Add(collection + "/" + nodeId + (String.IsNullOrWhiteSpace(reason) ? String.Empty : ": " + reason));
                    }
                }
            }
            return String.Join(" | ", rows);
        }

        /// <summary>Writes one cached collection directly to a JSON writer without materializing the whole collection.</summary>
        public void WriteCollectionJsonValue(JsonWriter writer, string collection)
        {
            if (writer == null) throw new ArgumentNullException("writer");
            if (String.IsNullOrWhiteSpace(collection)) throw new ArgumentException("اسم المجموعة مطلوب.", "collection");
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                if (String.Equals(collection, "store", StringComparison.Ordinal))
                {
                    cmd.CommandText = "SELECT raw_json FROM cloud_nodes WHERE collection=@c AND node_id='__root__' LIMIT 1";
                    cmd.Parameters.AddWithValue("@c", collection);
                    var raw = cmd.ExecuteScalar() as string;
                    if (String.IsNullOrWhiteSpace(raw)) { writer.WriteStartObject(); writer.WriteEndObject(); return; }
                    try { JToken.Parse(raw).WriteTo(writer); }
                    catch (Newtonsoft.Json.JsonException ex) { throw new InvalidDataException("بيانات إعدادات المتجر المخزنة محلياً تالفة؛ تعذر تصدير النسخة الاحتياطية.", ex); }
                    return;
                }
                cmd.CommandText = "SELECT node_id, raw_json FROM cloud_nodes WHERE collection=@c ORDER BY node_id";
                cmd.Parameters.AddWithValue("@c", collection);
                writer.WriteStartObject();
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var id = Convert.ToString(reader[0]);
                        var raw = Convert.ToString(reader[1]);
                        if (String.IsNullOrWhiteSpace(id) || String.IsNullOrWhiteSpace(raw)) continue;
                        JToken parsedValue;
                        try { parsedValue = JToken.Parse(raw); }
                        catch (Newtonsoft.Json.JsonException ex) { throw new InvalidDataException("بيانات محلية تالفة في " + collection + "/" + id + "؛ تعذر تصدير النسخة الاحتياطية.", ex); }
                        writer.WritePropertyName(id);
                        parsedValue.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }
        }

        public void ClearCollectionNodes(string collection)
        {
            if (String.IsNullOrWhiteSpace(collection)) return;
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM cloud_nodes WHERE collection=@c AND NOT EXISTS (SELECT 1 FROM sync_outbox o WHERE o.collection=cloud_nodes.collection AND o.node_id=cloud_nodes.node_id)";
                cmd.Parameters.AddWithValue("@c", collection);
                cmd.ExecuteNonQuery();
            }
        }

        public void RemovePending(long seq)
        {
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM sync_outbox WHERE seq=@s";
                cmd.Parameters.AddWithValue("@s", seq); cmd.ExecuteNonQuery();
            }
        }

        /// <summary>Drop a stale outbox operation and its cached node atomically if no newer operation remains.</summary>
        public void RemovePendingAndNodeIfNoNewer(long seq, string collection, string id, long serverWipeEpoch)
        {
            lock (_databaseLock)
            using (var db = Open())
            using (var tx = db.BeginTransaction())
            {
                using (var remove = db.CreateCommand())
                {
                    remove.Transaction = tx; remove.CommandText = "DELETE FROM sync_outbox WHERE seq=@s";
                    remove.Parameters.AddWithValue("@s", seq); remove.ExecuteNonQuery();
                }
                long pending = 0;
                using (var count = db.CreateCommand())
                {
                    count.Transaction = tx; count.CommandText = "SELECT COUNT(*) FROM sync_outbox WHERE collection=@c AND node_id=@i";
                    count.Parameters.AddWithValue("@c", collection); count.Parameters.AddWithValue("@i", id);
                    pending = Convert.ToInt64(count.ExecuteScalar());
                }
                if (pending == 0 && !String.Equals(collection, "store", StringComparison.Ordinal) &&
                    !String.Equals(collection, "meta", StringComparison.Ordinal) && !String.Equals(collection, "roomWipeMeta", StringComparison.Ordinal))
                {
                    using (var removeNode = db.CreateCommand())
                    {
                        removeNode.Transaction = tx; removeNode.CommandText = "DELETE FROM cloud_nodes WHERE collection=@c AND node_id=@i";
                        removeNode.Parameters.AddWithValue("@c", collection); removeNode.Parameters.AddWithValue("@i", id); removeNode.ExecuteNonQuery();
                    }
                }
                if (serverWipeEpoch > 0)
                {
                    using (var meta = db.CreateCommand())
                    {
                        meta.Transaction = tx; meta.CommandText = "INSERT OR REPLACE INTO local_meta(key,value) VALUES('roomWipeEpoch',@v)";
                        meta.Parameters.AddWithValue("@v", serverWipeEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)); meta.ExecuteNonQuery();
                    }
                }
                tx.Commit();
            }
        }

        public int PendingCount
        {
            get
            {
                lock (_databaseLock)
                using (var db = Open())
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM sync_outbox";
                    return Convert.ToInt32(cmd.ExecuteScalar());
                }
            }
        }

        public void SetMeta(string key, string value)
        {
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "INSERT OR REPLACE INTO local_meta(key,value) VALUES(@k,@v)";
                cmd.Parameters.AddWithValue("@k", key); cmd.Parameters.AddWithValue("@v", value ?? ""); cmd.ExecuteNonQuery();
            }
        }

        public string GetMeta(string key)
        {
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT value FROM local_meta WHERE key=@k";
                cmd.Parameters.AddWithValue("@k", key); return Convert.ToString(cmd.ExecuteScalar());
            }
        }

        public string IntegrityCheck()
        {
            lock (_databaseLock)
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "PRAGMA integrity_check";
                var result = Convert.ToString(cmd.ExecuteScalar());
                return String.IsNullOrWhiteSpace(result) ? "لم تُرجع SQLite نتيجة" : result;
            }
        }

        public string DatabasePath { get { return _dbPath; } }
        public long DatabaseSizeBytes
        {
            get { lock (_databaseLock) { try { return File.Exists(_dbPath) ? new FileInfo(_dbPath).Length : 0L; } catch { return 0L; } } }
        }

        public void ClearCollections(IEnumerable<string> collections, long newWipeEpoch)
        {
            var names = (collections ?? new string[0]).Where(x => !String.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
            if (names.Count == 0) return;
            lock (_databaseLock)
            using (var db = Open())
            using (var tx = db.BeginTransaction())
            {
                long currentEpoch = ReadRoomWipeEpoch(db, tx);
                var safeEpoch = Math.Max(currentEpoch, Math.Max(0L, newWipeEpoch));
                foreach (var name in names)
                {
                    // Pending operations are moved to quarantine, never silently discarded.
                    using (var pending = db.CreateCommand())
                    {
                        pending.Transaction = tx;
                        pending.CommandText = "INSERT INTO sync_quarantine(orig_seq,collection,node_id,operation,raw_json,created_at,quarantined_at,retry_count,last_error,room_wipe_epoch,retryable) SELECT seq,collection,node_id,operation,raw_json,created_at,@now,retry_count,last_error,room_wipe_epoch,0 FROM sync_outbox WHERE collection=@c";
                        pending.Parameters.AddWithValue("@now", FirebaseRestClient.TrustedServerNowMs());
                        pending.Parameters.AddWithValue("@c", name); pending.ExecuteNonQuery();
                    }
                    using (var deletePending = db.CreateCommand())
                    {
                        deletePending.Transaction = tx; deletePending.CommandText = "DELETE FROM sync_outbox WHERE collection=@c";
                        deletePending.Parameters.AddWithValue("@c", name); deletePending.ExecuteNonQuery();
                    }
                    using (var nodes = db.CreateCommand())
                    {
                        nodes.Transaction = tx;
                        nodes.CommandText = "DELETE FROM cloud_nodes WHERE collection=@c AND NOT EXISTS (SELECT 1 FROM sync_quarantine q WHERE q.collection=cloud_nodes.collection AND q.node_id=cloud_nodes.node_id AND q.room_wipe_epoch=@old)";
                        nodes.Parameters.AddWithValue("@c", name); nodes.Parameters.AddWithValue("@old", currentEpoch); nodes.ExecuteNonQuery();
                    }
                }
                using (var meta = db.CreateCommand())
                {
                    meta.Transaction = tx; meta.CommandText = "INSERT OR REPLACE INTO local_meta(key,value) VALUES('roomWipeEpoch',@v)";
                    meta.Parameters.AddWithValue("@v", safeEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)); meta.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }

        public void ClearAllCloudData()
        {
            lock (_databaseLock)
            using (var db = Open())
            using (var tx = db.BeginTransaction())
            {
                long currentEpoch = ReadRoomWipeEpoch(db, tx);
                var safeEpoch = currentEpoch == Int64.MaxValue ? Int64.MaxValue : currentEpoch + 1L;
                using (var pending = db.CreateCommand())
                {
                    pending.Transaction = tx;
                    pending.CommandText = "INSERT INTO sync_quarantine(orig_seq,collection,node_id,operation,raw_json,created_at,quarantined_at,retry_count,last_error,room_wipe_epoch,retryable) SELECT seq,collection,node_id,operation,raw_json,created_at,@now,retry_count,last_error,room_wipe_epoch,0 FROM sync_outbox";
                    pending.Parameters.AddWithValue("@now", FirebaseRestClient.TrustedServerNowMs()); pending.ExecuteNonQuery();
                }
                using (var deletePending = db.CreateCommand()) { deletePending.Transaction = tx; deletePending.CommandText = "DELETE FROM sync_outbox"; deletePending.ExecuteNonQuery(); }
                using (var nodes = db.CreateCommand())
                {
                    nodes.Transaction = tx;
                    nodes.CommandText = "DELETE FROM cloud_nodes WHERE NOT EXISTS (SELECT 1 FROM sync_quarantine q WHERE q.collection=cloud_nodes.collection AND q.node_id=cloud_nodes.node_id AND q.room_wipe_epoch=@old)";
                    nodes.Parameters.AddWithValue("@old", currentEpoch); nodes.ExecuteNonQuery();
                }
                using (var meta = db.CreateCommand())
                {
                    meta.Transaction = tx; meta.CommandText = "INSERT OR REPLACE INTO local_meta(key,value) VALUES('roomWipeEpoch',@v)";
                    meta.Parameters.AddWithValue("@v", safeEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)); meta.ExecuteNonQuery();
                }
                tx.Commit();
            }
            // File removal happens after the database transaction; failure is explicit and never masks data state.
            SaveProtectedSession(null);
        }

        private static long ReadRoomWipeEpoch(SQLiteConnection db, SQLiteTransaction tx)
        {
            using (var meta = db.CreateCommand())
            {
                meta.Transaction = tx; meta.CommandText = "SELECT value FROM local_meta WHERE key='roomWipeEpoch'";
                long value; return Int64.TryParse(Convert.ToString(meta.ExecuteScalar()), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value) ? Math.Max(0L, value) : 0L;
            }
        }

        private static void ApplyFirebasePatch(JObject target, JObject patch)
        {
            foreach (var property in patch.Properties())
            {
                var segments = property.Name.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length == 0) continue;
                JObject parent = target;
                var isDelete = property.Value == null || property.Value.Type == JTokenType.Null;
                for (int i = 0; i < segments.Length - 1; i++)
                {
                    var child = parent[segments[i]] as JObject;
                    if (child == null)
                    {
                        if (isDelete) { parent = null; break; }
                        child = new JObject();
                        parent[segments[i]] = child;
                    }
                    parent = child;
                }
                if (parent == null) continue;
                var leaf = segments[segments.Length - 1];
                if (isDelete) parent.Property(leaf)?.Remove();
                else parent[leaf] = property.Value.DeepClone();
            }
        }

        public int RetryQuarantined(int maxItems)
        {
            maxItems = Math.Max(1, Math.Min(500, maxItems));
            var restored = 0;
            lock (_databaseLock)
            using (var db = Open())
            using (var tx = db.BeginTransaction())
            {
                long currentEpoch = ReadRoomWipeEpoch(db, tx);
                using (var read = db.CreateCommand())
                {
                    read.Transaction = tx;
                    read.CommandText = "SELECT seq,collection,node_id,operation,raw_json,created_at,retry_count,last_error,room_wipe_epoch FROM sync_quarantine WHERE room_wipe_epoch=@epoch AND retryable=1 AND raw_json IS NOT NULL AND length(trim(raw_json))>0 ORDER BY seq LIMIT @n";
                    read.Parameters.AddWithValue("@epoch", currentEpoch); read.Parameters.AddWithValue("@n", maxItems);
                    var rows = new List<object[]>();
                    using (var reader = read.ExecuteReader())
                        while (reader.Read()) rows.Add(new object[] { reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt64(5), reader.GetInt32(6), reader.IsDBNull(7) ? String.Empty : reader.GetString(7), reader.GetInt64(8) });
                    foreach (var row in rows)
                    {
                        var epoch = Convert.ToInt64(row[8]);
                        if (epoch != currentEpoch) continue;
                        try { JToken.Parse(Convert.ToString(row[4])); }
                        catch (Newtonsoft.Json.JsonException parseError)
                        {
                            using (var mark = db.CreateCommand())
                            {
                                mark.Transaction = tx;
                                mark.CommandText = "UPDATE sync_quarantine SET retryable=0,last_error=@err WHERE seq=@s";
                                mark.Parameters.AddWithValue("@err", "JSON غير صالح ولا يمكن إعادة محاولته: " + parseError.Message);
                                mark.Parameters.AddWithValue("@s", row[0]); mark.ExecuteNonQuery();
                            }
                            continue;
                        }
                        var operation = Convert.ToString(row[3]);
                        if (operation != "UPSERT" && operation != "PATCH" && operation != "DELETE") continue;
                        using (var check = db.CreateCommand())
                        {
                            check.Transaction = tx;
                            check.CommandText = "SELECT COUNT(*) FROM sync_outbox WHERE collection=@c AND node_id=@i AND room_wipe_epoch=@e";
                            check.Parameters.AddWithValue("@c", row[1]); check.Parameters.AddWithValue("@i", row[2]); check.Parameters.AddWithValue("@e", epoch);
                            if (Convert.ToInt32(check.ExecuteScalar()) > 0) continue;
                        }
                        using (var insert = db.CreateCommand())
                        {
                            insert.Transaction = tx;
                            insert.CommandText = "INSERT INTO sync_outbox(collection,node_id,operation,raw_json,created_at,room_wipe_epoch,retry_count,last_error,next_retry_at) VALUES(@c,@i,@op,@j,@ca,@e,@r,@err,0)";
                            insert.Parameters.AddWithValue("@c", row[1]); insert.Parameters.AddWithValue("@i", row[2]); insert.Parameters.AddWithValue("@op", row[3]); insert.Parameters.AddWithValue("@j", row[4]); insert.Parameters.AddWithValue("@ca", row[5]); insert.Parameters.AddWithValue("@e", epoch); insert.Parameters.AddWithValue("@r", row[6]); insert.Parameters.AddWithValue("@err", row[7]); insert.ExecuteNonQuery();
                        }
                        using (var delete = db.CreateCommand()) { delete.Transaction = tx; delete.CommandText = "DELETE FROM sync_quarantine WHERE seq=@s"; delete.Parameters.AddWithValue("@s", row[0]); delete.ExecuteNonQuery(); }
                        restored++;
                    }
                }
                tx.Commit();
            }
            return restored;
        }

        /// <summary>Apply local node changes and enqueue all remote operations in one SQLite transaction.</summary>
        public void ApplyBatch(IList<LocalMutation> mutations, bool enqueueToCloud = true)
        {
            if (mutations == null || mutations.Count == 0) return;
            lock (_databaseLock)
            using (var db = Open())
            using (var tx = db.BeginTransaction())
            {
                foreach (var mutation in mutations)
                {
                    if (mutation == null || String.IsNullOrWhiteSpace(mutation.Collection) || String.IsNullOrWhiteSpace(mutation.Id))
                        throw new ArgumentException("تحتوي دفعة الحفظ على مجموعة أو معرف فارغ.");
                    var operation = (mutation.Operation ?? "UPSERT").ToUpperInvariant();
                    string raw = mutation.RawJson ?? "null";
                    if (operation == "PATCH")
                    {
                        string currentRaw = null;
                        using (var get = db.CreateCommand())
                        {
                            get.Transaction = tx; get.CommandText = "SELECT raw_json FROM cloud_nodes WHERE collection=@c AND node_id=@i";
                            get.Parameters.AddWithValue("@c", mutation.Collection); get.Parameters.AddWithValue("@i", mutation.Id);
                            currentRaw = Convert.ToString(get.ExecuteScalar());
                        }
                        JObject current;
                        if (String.IsNullOrWhiteSpace(currentRaw))
                        {
                            current = new JObject();
                        }
                        else
                        {
                            try { current = JObject.Parse(currentRaw); }
                            catch (Newtonsoft.Json.JsonException ex)
                            {
                                throw new InvalidOperationException("Corrupt local JSON in " + mutation.Collection + "/" + mutation.Id + " during PATCH: " + ex.Message, ex);
                            }
                        }
                        JObject patch;
                        try { patch = JObject.Parse(raw); }
                        catch (Newtonsoft.Json.JsonException ex)
                        {
                            throw new InvalidOperationException("Corrupt PATCH JSON in " + mutation.Collection + "/" + mutation.Id + ": " + ex.Message, ex);
                        }
                        if (String.Equals(mutation.Collection, "store", StringComparison.Ordinal) && mutation.EnqueueToCloud && patch["storeUpdatedAt"] == null)
                        {
                            long currentStoreUpdatedAt = 0L;
                            var currentToken = current["storeUpdatedAt"];
                            if (currentToken != null) Int64.TryParse(currentToken.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out currentStoreUpdatedAt);
                            patch["storeUpdatedAt"] = Math.Max(FirebaseRestClient.TrustedServerNowMs(), currentStoreUpdatedAt + 1L);
                            mutation.RawJson = patch.ToString(Formatting.None);
                        }
                        ApplyFirebasePatch(current, patch);
                        raw = current.ToString(Formatting.None);
                    }
                    else if (operation == "DELETE")
                    {
                        string currentRaw = null;
                        using (var get = db.CreateCommand())
                        {
                            get.Transaction = tx; get.CommandText = "SELECT raw_json FROM cloud_nodes WHERE collection=@c AND node_id=@i";
                            get.Parameters.AddWithValue("@c", mutation.Collection); get.Parameters.AddWithValue("@i", mutation.Id);
                            currentRaw = Convert.ToString(get.ExecuteScalar());
                        }
                        JObject tombstone;
                        if (String.IsNullOrWhiteSpace(currentRaw))
                        {
                            tombstone = new JObject();
                        }
                        else
                        {
                            try { tombstone = JObject.Parse(currentRaw); }
                            catch (Newtonsoft.Json.JsonException ex)
                            {
                                throw new InvalidOperationException("Corrupt local JSON in " + mutation.Collection + "/" + mutation.Id + " during DELETE: " + ex.Message, ex);
                            }
                        }
                        var deletedAt = FirebaseRestClient.TrustedServerNowMs();
                        tombstone["isDeleted"] = true; tombstone["updatedAt"] = deletedAt; tombstone["deletedAt"] = deletedAt;
                        raw = tombstone.ToString(Formatting.None);
                    }
                    if (operation != "DELETE")
                    {
                        try
                        {
                            var validNode = JToken.Parse(raw);
                            if (!(validNode is JObject)) throw new InvalidOperationException("يجب أن تكون بيانات السجل المحلي كائن JSON.");
                            raw = validNode.ToString(Formatting.None);
                        }
                        catch (Newtonsoft.Json.JsonException ex)
                        {
                            throw new InvalidOperationException("تعذر حفظ بيانات JSON تالفة في " + mutation.Collection + "/" + mutation.Id + ".", ex);
                        }
                    }
                    long updatedAt = ReadUpdatedAt(raw);
                    if (updatedAt <= 0) updatedAt = FirebaseRestClient.TrustedServerNowMs();
                    using (var save = db.CreateCommand())
                    {
                        save.Transaction = tx; save.CommandText = "INSERT OR REPLACE INTO cloud_nodes(collection,node_id,raw_json,updated_at) VALUES(@c,@i,@j,@u)";
                        save.Parameters.AddWithValue("@c", mutation.Collection); save.Parameters.AddWithValue("@i", mutation.Id);
                        save.Parameters.AddWithValue("@j", raw); save.Parameters.AddWithValue("@u", updatedAt); save.ExecuteNonQuery();
                    }
                    if (enqueueToCloud && mutation.EnqueueToCloud)
                    {
                        long wipeEpoch = 0;
                        using (var meta = db.CreateCommand())
                        {
                            meta.Transaction = tx; meta.CommandText = "SELECT value FROM local_meta WHERE key='roomWipeEpoch'";
                            Int64.TryParse(Convert.ToString(meta.ExecuteScalar()), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out wipeEpoch);
                        }
                        using (var enqueue = db.CreateCommand())
                        {
                            enqueue.Transaction = tx; enqueue.CommandText = "INSERT INTO sync_outbox(collection,node_id,operation,raw_json,created_at,room_wipe_epoch) VALUES(@c,@i,@o,@j,@t,@e)";
                            enqueue.Parameters.AddWithValue("@c", mutation.Collection); enqueue.Parameters.AddWithValue("@i", mutation.Id);
                            enqueue.Parameters.AddWithValue("@o", operation); enqueue.Parameters.AddWithValue("@j", operation == "PATCH" ? mutation.RawJson : raw);
                            enqueue.Parameters.AddWithValue("@t", FirebaseRestClient.TrustedServerNowMs()); enqueue.Parameters.AddWithValue("@e", wipeEpoch);
                            enqueue.ExecuteNonQuery();
                        }
                    }
                }
                tx.Commit();
            }
        }

        /// <summary>Merge a full remote collection atomically, preserving nodes with local pending writes.</summary>
        public void ApplyRemoteNodes(string collection, IList<KeyValuePair<string, string>> nodes, bool pruneMissing = false)
        {
            if (String.IsNullOrWhiteSpace(collection) || nodes == null || (!pruneMissing && nodes.Count == 0)) return;
            lock (_databaseLock)
            using (var db = Open())
            using (var tx = db.BeginTransaction())
            {
                var currentEpoch = ReadRoomWipeEpoch(db, tx);
                var incomingIds = new HashSet<string>(StringComparer.Ordinal);
                using (var pending = db.CreateCommand())
                using (var quarantined = db.CreateCommand())
                using (var existing = db.CreateCommand())
                using (var save = db.CreateCommand())
                using (var select = db.CreateCommand())
                using (var del = db.CreateCommand())
                {
                    pending.Transaction = tx; pending.CommandText = "SELECT COUNT(*) FROM sync_outbox WHERE collection=@c AND node_id=@i AND room_wipe_epoch=@e";
                    pending.Parameters.AddWithValue("@c", collection); pending.Parameters.AddWithValue("@i", String.Empty); pending.Parameters.AddWithValue("@e", currentEpoch);
                    quarantined.Transaction = tx; quarantined.CommandText = "SELECT COUNT(*) FROM sync_quarantine WHERE collection=@c AND node_id=@i AND room_wipe_epoch=@e";
                    quarantined.Parameters.AddWithValue("@c", collection); quarantined.Parameters.AddWithValue("@i", String.Empty); quarantined.Parameters.AddWithValue("@e", currentEpoch);
                    existing.Transaction = tx; existing.CommandText = "SELECT updated_at FROM cloud_nodes WHERE collection=@c AND node_id=@i";
                    existing.Parameters.AddWithValue("@c", collection); existing.Parameters.AddWithValue("@i", String.Empty);
                    save.Transaction = tx; save.CommandText = "INSERT OR REPLACE INTO cloud_nodes(collection,node_id,raw_json,updated_at) VALUES(@c,@i,@j,@u)";
                    save.Parameters.AddWithValue("@c", collection); save.Parameters.AddWithValue("@i", String.Empty);
                    save.Parameters.AddWithValue("@j", String.Empty); save.Parameters.AddWithValue("@u", 0L);
                    foreach (var pair in nodes)
                    {
                        if (String.IsNullOrWhiteSpace(pair.Key) || String.IsNullOrWhiteSpace(pair.Value)) continue;
                        JToken parsedNode;
                        try { parsedNode = JToken.Parse(pair.Value); }
                        catch (JsonException) { continue; }
                        if (!(parsedNode is JObject)) continue;
                        incomingIds.Add(pair.Key);
                        pending.Parameters["@i"].Value = pair.Key;
                        if (Convert.ToInt32(pending.ExecuteScalar()) > 0) continue;
                        quarantined.Parameters["@i"].Value = pair.Key;
                        if (Convert.ToInt32(quarantined.ExecuteScalar()) > 0) continue;
                        long incomingUpdatedAt = ReadUpdatedAt(parsedNode);
                        existing.Parameters["@i"].Value = pair.Key;
                        var value = existing.ExecuteScalar();
                        long existingUpdatedAt = value == null || value == DBNull.Value ? -1L : Convert.ToInt64(value);
                        if (existingUpdatedAt > 0L && existingUpdatedAt > incomingUpdatedAt) continue;
                        save.Parameters["@i"].Value = pair.Key; save.Parameters["@j"].Value = pair.Value;
                        save.Parameters["@u"].Value = incomingUpdatedAt; save.ExecuteNonQuery();
                    }
                    if (pruneMissing)
                    {
                        var toPrune = new List<string>();
                        select.Transaction = tx; select.CommandText = "SELECT node_id FROM cloud_nodes WHERE collection=@c";
                        select.Parameters.AddWithValue("@c", collection);
                        using (var reader = select.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                var existingId = Convert.ToString(reader[0]);
                                if (!incomingIds.Contains(existingId)) toPrune.Add(existingId);
                            }
                        }
                        del.Transaction = tx;
                        del.CommandText = "DELETE FROM cloud_nodes WHERE collection=@c AND node_id=@i AND NOT EXISTS (SELECT 1 FROM sync_outbox o WHERE o.collection=cloud_nodes.collection AND o.node_id=cloud_nodes.node_id AND o.room_wipe_epoch=@e) AND NOT EXISTS (SELECT 1 FROM sync_quarantine q WHERE q.collection=cloud_nodes.collection AND q.node_id=cloud_nodes.node_id AND q.room_wipe_epoch=@e)";
                        del.Parameters.AddWithValue("@c", collection); del.Parameters.AddWithValue("@i", String.Empty); del.Parameters.AddWithValue("@e", currentEpoch);
                        foreach (var staleId in toPrune)
                        {
                            del.Parameters["@i"].Value = staleId;
                            del.ExecuteNonQuery();
                        }
                    }
                }
                tx.Commit();
            }
        }

        /// <summary>Remove a tombstone already deleted successfully from Firebase from the cached deleted_items root.</summary>
        public void RemoveLocalTombstone(string collection, string id)
        {
            if (String.IsNullOrWhiteSpace(collection) || String.IsNullOrWhiteSpace(id)) return;
            lock (_databaseLock)
            using (var db = Open())
            using (var tx = db.BeginTransaction())
            {
                string raw = null;
                using (var get = db.CreateCommand())
                {
                    get.Transaction = tx;
                    get.CommandText = "SELECT raw_json FROM cloud_nodes WHERE collection=@c AND node_id=@i";
                    get.Parameters.AddWithValue("@c", "deleted_items");
                    get.Parameters.AddWithValue("@i", "__root__");
                    raw = Convert.ToString(get.ExecuteScalar());
                }
                if (String.IsNullOrWhiteSpace(raw)) { tx.Commit(); return; }
                JObject root;
                try { root = JObject.Parse(raw); }
                catch (Newtonsoft.Json.JsonException ex) { throw new InvalidOperationException("تعذر تحديث ذاكرة سجلات الحذف بعد حذف tombstone سحابياً.", ex); }
                var group = root[collection] as JObject;
                if (group != null && group.Remove(id))
                {
                    using (var save = db.CreateCommand())
                    {
                        save.Transaction = tx;
                        save.CommandText = "UPDATE cloud_nodes SET raw_json=@j, updated_at=@u WHERE collection=@c AND node_id=@i";
                        save.Parameters.AddWithValue("@j", root.ToString(Formatting.None));
                        save.Parameters.AddWithValue("@u", FirebaseRestClient.TrustedServerNowMs());
                        save.Parameters.AddWithValue("@c", "deleted_items");
                        save.Parameters.AddWithValue("@i", "__root__");
                        save.ExecuteNonQuery();
                    }
                }
                tx.Commit();
            }
        }

        /// <summary>Apply remote deletion tombstones atomically and never delete nodes with local pending changes.</summary>
        public void ApplyRemoteTombstones(JObject tombstones)
        {
            if (tombstones == null || !tombstones.HasValues) return;
            lock (_databaseLock)
            using (var db = Open())
            using (var tx = db.BeginTransaction())
            {
                var currentEpoch = ReadRoomWipeEpoch(db, tx);
                foreach (var collection in tombstones.Properties())
                {
                    var ids = collection.Value as JObject;
                    if (ids == null) continue;
                    foreach (var item in ids.Properties())
                    {
                        if (item.Value == null || item.Value.Type == JTokenType.Null || String.Equals(item.Value.ToString(), "false", StringComparison.OrdinalIgnoreCase)) continue;
                        using (var protectedRows = db.CreateCommand())
                        {
                            protectedRows.Transaction = tx;
                            protectedRows.CommandText = "SELECT (SELECT COUNT(*) FROM sync_outbox WHERE collection=@c AND node_id=@i AND room_wipe_epoch=@e) + (SELECT COUNT(*) FROM sync_quarantine WHERE collection=@c AND node_id=@i AND room_wipe_epoch=@e)";
                            protectedRows.Parameters.AddWithValue("@c", collection.Name); protectedRows.Parameters.AddWithValue("@i", item.Name); protectedRows.Parameters.AddWithValue("@e", currentEpoch);
                            if (Convert.ToInt32(protectedRows.ExecuteScalar()) > 0) continue;
                        }
                        using (var remove = db.CreateCommand())
                        {
                            remove.Transaction = tx; remove.CommandText = "DELETE FROM cloud_nodes WHERE collection=@c AND node_id=@i";
                            remove.Parameters.AddWithValue("@c", collection.Name); remove.Parameters.AddWithValue("@i", item.Name); remove.ExecuteNonQuery();
                        }
                    }
                }
                tx.Commit();
            }
        }

        private static long ParseTimestampMs(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return 0L;
            if (token.Type == JTokenType.Integer) return token.Value<long>();
            if (token.Type == JTokenType.Float)
            {
                var d = token.Value<double>();
                return double.IsNaN(d) || double.IsInfinity(d) ? 0L : (long)Math.Truncate(d);
            }
            var s = token.ToString();
            long parsed;
            if (Int64.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out parsed)) return parsed;
            double dbl;
            if (Double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out dbl) &&
                !double.IsNaN(dbl) && !double.IsInfinity(dbl))
                return (long)Math.Truncate(dbl);
            return 0L;
        }

        private static long ReadUpdatedAt(JToken parsedToken)
        {
            var token = parsedToken as JObject;
            if (token == null) return 0L;
            long updatedAt = ParseTimestampMs(token["updatedAt"]);
            long storeUpdatedAt = ParseTimestampMs(token["storeUpdatedAt"]);
            return Math.Max(updatedAt, storeUpdatedAt);
        }

        private static long ReadUpdatedAt(string rawJson)
        {
            if (String.IsNullOrWhiteSpace(rawJson)) return 0L;
            try
            {
                return ReadUpdatedAt(JToken.Parse(rawJson));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("LocalStore.ReadUpdatedAt failed: " + ex.Message);
                return 0L;
            }
        }

        private static readonly object SessionFileLock = new object();

        public void SaveProtectedSession(JObject session)
        {
            var path = _sessionPath;
            lock (SessionFileLock)
            {
                if (session == null)
                {
                    var tempPath = path + ".tmp";
                    if (File.Exists(path)) File.Delete(path);
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                    return;
                }
                var dir = Path.GetDirectoryName(path);
                if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(session.ToString(Formatting.None)), Encoding.UTF8.GetBytes("Rashidi.Accountant.Windows.v1"), DataProtectionScope.CurrentUser);
                var tmp = path + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(path))
                {
                    File.Replace(tmp, path, null);
                }
                else
                {
                    File.Move(tmp, path);
                }
            }
        }

        public JObject LoadProtectedSession()
        {
            var path = _sessionPath;
            lock (SessionFileLock)
            {
                if (!File.Exists(path)) return null;
                byte[] encrypted;
                try { encrypted = File.ReadAllBytes(path); }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
                byte[] clear;
                try { clear = ProtectedData.Unprotect(encrypted, Encoding.UTF8.GetBytes("Rashidi.Accountant.Windows.v1"), DataProtectionScope.CurrentUser); }
                catch (CryptographicException ex)
                {
                    // A DPAPI/user-profile issue is not proof of corruption. Preserve the file for retry.
                    System.Diagnostics.Trace.TraceWarning("Protected session could not be decrypted; preserving it: " + ex.Message);
                    return null;
                }
                try { return JObject.Parse(Encoding.UTF8.GetString(clear)); }
                catch (Newtonsoft.Json.JsonException ex)
                {
                    var stamp = FirebaseRestClient.TrustedServerNowMs().ToString(System.Globalization.CultureInfo.InvariantCulture);
                    try { File.Move(path, path + ".corrupt." + stamp + "." + Guid.NewGuid().ToString("N")); }
                    catch (Exception moveError) { System.Diagnostics.Trace.TraceWarning("Could not quarantine invalid session JSON: " + moveError.Message); }
                    System.Diagnostics.Trace.TraceWarning("Protected session JSON was invalid: " + ex.Message);
                    return null;
                }
            }
        }

        /// <summary>Store each signed-in Firebase account separately, encrypted for the current Windows user.</summary>
        public void SaveProtectedAccountSession(JObject session)
        {
            if (session == null || String.IsNullOrWhiteSpace(session["uid"] == null ? null : session["uid"].ToString())) return;
            lock (SavedAccountsLock)
            {
                var accounts = ReadProtectedAccountSessionsInternal(true);
                var uid = session["uid"].ToString();
                var existing = accounts.FirstOrDefault(x => String.Equals((string)x["uid"], uid, StringComparison.Ordinal));
                if (existing != null) accounts.Remove(existing);
                accounts.Add((JObject)session.DeepClone());
                var payload = new JArray(accounts).ToString(Formatting.None);
                var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(payload), Encoding.UTF8.GetBytes("Rashidi.Accountant.Windows.saved-accounts.v1"), DataProtectionScope.CurrentUser);
                var dir = Path.GetDirectoryName(_savedAccountsPath);
                if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmpPath = _savedAccountsPath + ".tmp";
                File.WriteAllBytes(tmpPath, protectedBytes);
                if (File.Exists(_savedAccountsPath))
                    File.Replace(tmpPath, _savedAccountsPath, null);
                else
                    File.Move(tmpPath, _savedAccountsPath);
            }
        }

        public IList<JObject> LoadProtectedAccountSessions()
        {
            lock (SavedAccountsLock) return ReadProtectedAccountSessionsInternal().Select(x => (JObject)x.DeepClone()).ToList();
        }

        public JObject LoadProtectedAccountSession(string uid)
        {
            if (String.IsNullOrWhiteSpace(uid)) return null;
            lock (SavedAccountsLock)
            {
                var account = ReadProtectedAccountSessionsInternal().FirstOrDefault(x => String.Equals((string)x["uid"], uid, StringComparison.Ordinal));
                return account == null ? null : (JObject)account.DeepClone();
            }
        }

        public void RemoveProtectedAccountSession(string uid)
        {
            if (String.IsNullOrWhiteSpace(uid)) return;
            lock (SavedAccountsLock)
            {
                var accounts = ReadProtectedAccountSessionsInternal(true);
                var removed = false;
                for (var i = accounts.Count - 1; i >= 0; i--)
                {
                    if (String.Equals((string)accounts[i]["uid"], uid, StringComparison.Ordinal))
                    {
                        accounts.RemoveAt(i);
                        removed = true;
                    }
                }
                if (!removed) return;
                if (accounts.Count == 0)
                {
                    if (File.Exists(_savedAccountsPath)) File.Delete(_savedAccountsPath);
                    return;
                }
                var payload = new JArray(accounts).ToString(Formatting.None);
                var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(payload), Encoding.UTF8.GetBytes("Rashidi.Accountant.Windows.saved-accounts.v1"), DataProtectionScope.CurrentUser);
                var dir = Path.GetDirectoryName(_savedAccountsPath);
                if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmpPath = _savedAccountsPath + ".tmp";
                File.WriteAllBytes(tmpPath, protectedBytes);
                if (File.Exists(_savedAccountsPath))
                    File.Replace(tmpPath, _savedAccountsPath, null);
                else
                    File.Move(tmpPath, _savedAccountsPath);
            }
        }

        private IList<JObject> ReadProtectedAccountSessionsInternal(bool throwOnTransientIoError = false)
        {
            if (!File.Exists(_savedAccountsPath)) return new List<JObject>();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    var raw = ProtectedData.Unprotect(File.ReadAllBytes(_savedAccountsPath), Encoding.UTF8.GetBytes("Rashidi.Accountant.Windows.saved-accounts.v1"), DataProtectionScope.CurrentUser);
                    return (JArray.Parse(Encoding.UTF8.GetString(raw))).OfType<JObject>().ToList();
                }
                catch (IOException)
                {
                    if (attempt < 2 && throwOnTransientIoError) { System.Threading.Thread.Sleep(40); continue; }
                    if (throwOnTransientIoError) throw;
                    return new List<JObject>();
                }
                catch (UnauthorizedAccessException)
                {
                    if (throwOnTransientIoError) throw;
                    return new List<JObject>();
                }
                catch (CryptographicException ex)
                {
                    // DPAPI/profile mismatch is not proof of file corruption. Preserve the encrypted file.
                    System.Diagnostics.Trace.TraceWarning("Saved account sessions could not be decrypted; preserving the file: " + ex.Message);
                    if (throwOnTransientIoError) throw;
                    return new List<JObject>();
                }
                catch (JsonException ex)
                {
                    var stamp = FirebaseRestClient.TrustedServerNowMs().ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var corruptPath = _savedAccountsPath + ".corrupt." + stamp + "." + Guid.NewGuid().ToString("N");
                    try { File.Move(_savedAccountsPath, corruptPath); }
                    catch (IOException moveError) { System.Diagnostics.Trace.TraceWarning("Could not quarantine invalid saved-account JSON: " + moveError.Message); }
                    System.Diagnostics.Trace.TraceWarning("Saved account session JSON was invalid: " + ex.Message);
                    if (throwOnTransientIoError) throw;
                    return new List<JObject>();
                }
            }
            return new List<JObject>();
        }


    }

    internal static class LocalMutationListExtensions
    {
        // IList لا يوفر AddRange؛ List<T> يستخدم دالته الأصلية.
        public static void AddRange(this IList<LocalMutation> target, IEnumerable<LocalMutation> items)
        {
            foreach (var item in items.ToList()) target.Add(item);
        }
    }

    public sealed class LocalMutation
    {
        public string Collection { get; set; }
        public string Id { get; set; }
        public string Operation { get; set; }
        public string RawJson { get; set; }
        public bool EnqueueToCloud { get; set; } = true;
        public static LocalMutation Upsert(string collection, string id, JObject node) { return new LocalMutation { Collection = collection, Id = id, Operation = "UPSERT", RawJson = node.ToString(Formatting.None), EnqueueToCloud = true }; }
        public static LocalMutation Delete(string collection, string id) { return new LocalMutation { Collection = collection, Id = id, Operation = "DELETE", RawJson = "null", EnqueueToCloud = true }; }
        public static LocalMutation Patch(string collection, string id, JObject patch) { return new LocalMutation { Collection = collection, Id = id, Operation = "PATCH", RawJson = patch.ToString(Formatting.None), EnqueueToCloud = true }; }
        public static LocalMutation PatchLocalOnly(string collection, string id, JObject patch) { return new LocalMutation { Collection = collection, Id = id, Operation = "PATCH", RawJson = patch.ToString(Formatting.None), EnqueueToCloud = false }; }
    }

    public sealed class PendingOperation
    {
        public long Seq { get; set; }
        public string Collection { get; set; }
        public string Id { get; set; }
        public string Operation { get; set; }
        public string RawJson { get; set; }
        public long CreatedAt { get; set; }
        public long RoomWipeEpoch { get; set; }
        public int RetryCount { get; set; }
        public string LastError { get; set; }
    }
}
