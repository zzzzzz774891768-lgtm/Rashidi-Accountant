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

        public LocalStore(string storageScope = null)
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RashidiAccountant");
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
                                          "CREATE TABLE IF NOT EXISTS sync_outbox (seq INTEGER PRIMARY KEY AUTOINCREMENT, collection TEXT NOT NULL, node_id TEXT NOT NULL, operation TEXT NOT NULL, raw_json TEXT NOT NULL, created_at INTEGER NOT NULL, room_wipe_epoch INTEGER NOT NULL DEFAULT 0);" +
                                          "CREATE TABLE IF NOT EXISTS local_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);";
                        cmd.ExecuteNonQuery();
                    }
                    bool hasEpoch = false;
                    using (var check = db.CreateCommand())
                    {
                        check.CommandText = "PRAGMA table_info(sync_outbox)";
                        using (var reader = check.ExecuteReader())
                            while (reader.Read())
                                if (String.Equals(Convert.ToString(reader[1]), "room_wipe_epoch", StringComparison.OrdinalIgnoreCase))
                                    hasEpoch = true;
                    }
                    if (!hasEpoch)
                    {
                        using (var migrate = db.CreateCommand())
                        {
                            migrate.CommandText = "ALTER TABLE sync_outbox ADD COLUMN room_wipe_epoch INTEGER NOT NULL DEFAULT 0";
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
                    Int64.TryParse(Convert.ToString(meta.ExecuteScalar()), out wipeEpoch);
                }
                using (var cmd = db.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO sync_outbox(collection,node_id,operation,raw_json,created_at,room_wipe_epoch) VALUES(@c,@i,@o,@j,@t,@e)";
                    cmd.Parameters.AddWithValue("@c", collection); cmd.Parameters.AddWithValue("@i", id);
                    cmd.Parameters.AddWithValue("@o", operation); cmd.Parameters.AddWithValue("@j", rawJson ?? "null");
                    cmd.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); cmd.Parameters.AddWithValue("@e", wipeEpoch);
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
                cmd.CommandText = "SELECT seq,collection,node_id,operation,raw_json,created_at,room_wipe_epoch FROM sync_outbox ORDER BY seq LIMIT @n";
                cmd.Parameters.AddWithValue("@n", maxCount);
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read())
                        list.Add(new PendingOperation
                        {
                            Seq = Convert.ToInt64(reader[0]), Collection = Convert.ToString(reader[1]), Id = Convert.ToString(reader[2]),
                            Operation = Convert.ToString(reader[3]), RawJson = Convert.ToString(reader[4]), CreatedAt = Convert.ToInt64(reader[5]),
                            RoomWipeEpoch = Convert.ToInt64(reader[6])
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
                if (pending == 0)
                {
                    using (var removeNode = db.CreateCommand())
                    {
                        removeNode.Transaction = tx; removeNode.CommandText = "DELETE FROM cloud_nodes WHERE collection=@c AND node_id=@i";
                        removeNode.Parameters.AddWithValue("@c", collection); removeNode.Parameters.AddWithValue("@i", id); removeNode.ExecuteNonQuery();
                    }
                }
                using (var meta = db.CreateCommand())
                {
                    meta.Transaction = tx; meta.CommandText = "INSERT OR REPLACE INTO local_meta(key,value) VALUES('roomWipeEpoch',@v)";
                    meta.Parameters.AddWithValue("@v", serverWipeEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)); meta.ExecuteNonQuery();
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
            lock (_databaseLock)
            using (var db = Open())
            using (var tx = db.BeginTransaction())
            {
                foreach (var name in names)
                {
                    using (var nodes = db.CreateCommand())
                    {
                        nodes.Transaction = tx; nodes.CommandText = "DELETE FROM cloud_nodes WHERE collection=@c";
                        nodes.Parameters.AddWithValue("@c", name); nodes.ExecuteNonQuery();
                    }
                    using (var pending = db.CreateCommand())
                    {
                        pending.Transaction = tx; pending.CommandText = "DELETE FROM sync_outbox WHERE collection=@c";
                        pending.Parameters.AddWithValue("@c", name); pending.ExecuteNonQuery();
                    }
                }
                using (var meta = db.CreateCommand())
                {
                    meta.Transaction = tx; meta.CommandText = "INSERT OR REPLACE INTO local_meta(key,value) VALUES('roomWipeEpoch',@v)";
                    meta.Parameters.AddWithValue("@v", newWipeEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)); meta.ExecuteNonQuery();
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
                using (var nodes = db.CreateCommand()) { nodes.Transaction = tx; nodes.CommandText = "DELETE FROM cloud_nodes"; nodes.ExecuteNonQuery(); }
                using (var pending = db.CreateCommand()) { pending.Transaction = tx; pending.CommandText = "DELETE FROM sync_outbox"; pending.ExecuteNonQuery(); }
                using (var meta = db.CreateCommand()) { meta.Transaction = tx; meta.CommandText = "DELETE FROM local_meta WHERE key <> 'deviceId'"; meta.ExecuteNonQuery(); }
                tx.Commit();
            }
            SaveProtectedSession(null);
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
                        try { current = String.IsNullOrWhiteSpace(currentRaw) ? new JObject() : JObject.Parse(currentRaw); }
                        catch { current = new JObject(); }
                        var patch = JObject.Parse(raw);
                        current.Merge(patch, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace, MergeNullValueHandling = MergeNullValueHandling.Merge });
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
                        try { tombstone = String.IsNullOrWhiteSpace(currentRaw) ? new JObject() : JObject.Parse(currentRaw); }
                        catch { tombstone = new JObject(); }
                        var deletedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        tombstone["isDeleted"] = true; tombstone["updatedAt"] = deletedAt; tombstone["deletedAt"] = deletedAt;
                        raw = tombstone.ToString(Formatting.None);
                    }
                    long updatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    try { var parsed = JObject.Parse(raw); if (parsed["updatedAt"] != null) Int64.TryParse(parsed["updatedAt"].ToString(), out updatedAt); } catch { }
                    using (var save = db.CreateCommand())
                    {
                        save.Transaction = tx; save.CommandText = "INSERT OR REPLACE INTO cloud_nodes(collection,node_id,raw_json,updated_at) VALUES(@c,@i,@j,@u)";
                        save.Parameters.AddWithValue("@c", mutation.Collection); save.Parameters.AddWithValue("@i", mutation.Id);
                        save.Parameters.AddWithValue("@j", raw); save.Parameters.AddWithValue("@u", updatedAt); save.ExecuteNonQuery();
                    }
                    if (enqueueToCloud)
                    {
                        long wipeEpoch = 0;
                        using (var meta = db.CreateCommand())
                        {
                            meta.Transaction = tx; meta.CommandText = "SELECT value FROM local_meta WHERE key='roomWipeEpoch'";
                            Int64.TryParse(Convert.ToString(meta.ExecuteScalar()), out wipeEpoch);
                        }
                        using (var enqueue = db.CreateCommand())
                        {
                            enqueue.Transaction = tx; enqueue.CommandText = "INSERT INTO sync_outbox(collection,node_id,operation,raw_json,created_at,room_wipe_epoch) VALUES(@c,@i,@o,@j,@t,@e)";
                            enqueue.Parameters.AddWithValue("@c", mutation.Collection); enqueue.Parameters.AddWithValue("@i", mutation.Id);
                            enqueue.Parameters.AddWithValue("@o", operation); enqueue.Parameters.AddWithValue("@j", operation == "PATCH" ? mutation.RawJson : raw);
                            enqueue.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); enqueue.Parameters.AddWithValue("@e", wipeEpoch);
                            enqueue.ExecuteNonQuery();
                        }
                    }
                }
                tx.Commit();
            }
        }

        /// <summary>Merge a full remote collection atomically, preserving nodes with local pending writes.</summary>
        public void ApplyRemoteNodes(string collection, IList<KeyValuePair<string, string>> nodes)
        {
            if (String.IsNullOrWhiteSpace(collection) || nodes == null || nodes.Count == 0) return;
            lock (_databaseLock)
            using (var db = Open())
            using (var tx = db.BeginTransaction())
            {
                foreach (var pair in nodes)
                {
                    if (String.IsNullOrWhiteSpace(pair.Key) || pair.Value == null) continue;
                    using (var pending = db.CreateCommand())
                    {
                        pending.Transaction = tx; pending.CommandText = "SELECT COUNT(*) FROM sync_outbox WHERE collection=@c AND node_id=@i";
                        pending.Parameters.AddWithValue("@c", collection); pending.Parameters.AddWithValue("@i", pair.Key);
                        if (Convert.ToInt32(pending.ExecuteScalar()) > 0) continue;
                    }
                    long incomingUpdatedAt = ReadUpdatedAt(pair.Value);
                    long existingUpdatedAt = -1;
                    using (var existing = db.CreateCommand())
                    {
                        existing.Transaction = tx; existing.CommandText = "SELECT updated_at FROM cloud_nodes WHERE collection=@c AND node_id=@i";
                        existing.Parameters.AddWithValue("@c", collection); existing.Parameters.AddWithValue("@i", pair.Key);
                        var value = existing.ExecuteScalar();
                        if (value != null && value != DBNull.Value) existingUpdatedAt = Convert.ToInt64(value);
                    }
                    if (existingUpdatedAt > incomingUpdatedAt) continue;
                    using (var save = db.CreateCommand())
                    {
                        save.Transaction = tx; save.CommandText = "INSERT OR REPLACE INTO cloud_nodes(collection,node_id,raw_json,updated_at) VALUES(@c,@i,@j,@u)";
                        save.Parameters.AddWithValue("@c", collection); save.Parameters.AddWithValue("@i", pair.Key);
                        save.Parameters.AddWithValue("@j", pair.Value); save.Parameters.AddWithValue("@u", incomingUpdatedAt); save.ExecuteNonQuery();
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
                foreach (var collection in tombstones.Properties())
                {
                    var ids = collection.Value as JObject;
                    if (ids == null) continue;
                    foreach (var item in ids.Properties())
                    {
                        if (item.Value == null || item.Value.Type == JTokenType.Null || String.Equals(item.Value.ToString(), "false", StringComparison.OrdinalIgnoreCase)) continue;
                        using (var pending = db.CreateCommand())
                        {
                            pending.Transaction = tx; pending.CommandText = "SELECT COUNT(*) FROM sync_outbox WHERE collection=@c AND node_id=@i";
                            pending.Parameters.AddWithValue("@c", collection.Name); pending.Parameters.AddWithValue("@i", item.Name);
                            if (Convert.ToInt32(pending.ExecuteScalar()) > 0) continue;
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

        private static long ReadUpdatedAt(string rawJson)
        {
            if (String.IsNullOrWhiteSpace(rawJson)) return 0L;
            try
            {
                var token = JToken.Parse(rawJson);
                var value = token is JObject ? ((JObject)token)["updatedAt"] : null;
                long result;
                if (value == null) return 0L;
                return Int64.TryParse(value.ToString(), out result) ? result : 0L;
            }
            catch { return 0L; }
        }

        public void SaveProtectedSession(JObject session)
        {
            var path = _sessionPath;
            if (session == null) { if (File.Exists(path)) File.Delete(path); return; }
            var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(session.ToString(Formatting.None)), Encoding.UTF8.GetBytes("Rashidi.Accountant.Windows.v1"), DataProtectionScope.CurrentUser);
            File.WriteAllBytes(path, bytes);
        }

        public JObject LoadProtectedSession()
        {
            var path = _sessionPath;
            if (!File.Exists(path)) return null;
            try
            {
                var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), Encoding.UTF8.GetBytes("Rashidi.Accountant.Windows.v1"), DataProtectionScope.CurrentUser);
                return JObject.Parse(Encoding.UTF8.GetString(bytes));
            }
            catch { try { File.Delete(path); } catch { } return null; }
        }

        /// <summary>Store each signed-in Firebase account separately, encrypted for the current Windows user.</summary>
        public void SaveProtectedAccountSession(JObject session)
        {
            if (session == null || String.IsNullOrWhiteSpace(session["uid"] == null ? null : session["uid"].ToString())) return;
            lock (SavedAccountsLock)
            {
                var accounts = ReadProtectedAccountSessionsInternal();
                var uid = session["uid"].ToString();
                var existing = accounts.FirstOrDefault(x => String.Equals((string)x["uid"], uid, StringComparison.Ordinal));
                if (existing != null) accounts.Remove(existing);
                accounts.Add((JObject)session.DeepClone());
                var payload = new JArray(accounts).ToString(Formatting.None);
                var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(payload), Encoding.UTF8.GetBytes("Rashidi.Accountant.Windows.saved-accounts.v1"), DataProtectionScope.CurrentUser);
                File.WriteAllBytes(_savedAccountsPath, protectedBytes);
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

        private IList<JObject> ReadProtectedAccountSessionsInternal()
        {
            if (!File.Exists(_savedAccountsPath)) return new List<JObject>();
            try
            {
                var raw = ProtectedData.Unprotect(File.ReadAllBytes(_savedAccountsPath), Encoding.UTF8.GetBytes("Rashidi.Accountant.Windows.saved-accounts.v1"), DataProtectionScope.CurrentUser);
                return (JArray.Parse(Encoding.UTF8.GetString(raw))).OfType<JObject>().ToList();
            }
            catch
            {
                try { File.Delete(_savedAccountsPath); } catch { }
                return new List<JObject>();
            }
        }
    }

    public sealed class LocalMutation
    {
        public string Collection { get; set; }
        public string Id { get; set; }
        public string Operation { get; set; }
        public string RawJson { get; set; }
        public static LocalMutation Upsert(string collection, string id, JObject node) { return new LocalMutation { Collection = collection, Id = id, Operation = "UPSERT", RawJson = node.ToString(Formatting.None) }; }
        public static LocalMutation Delete(string collection, string id) { return new LocalMutation { Collection = collection, Id = id, Operation = "DELETE", RawJson = "null" }; }
        public static LocalMutation Patch(string collection, string id, JObject patch) { return new LocalMutation { Collection = collection, Id = id, Operation = "PATCH", RawJson = patch.ToString(Formatting.None) }; }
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
    }
}
