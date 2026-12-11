using System;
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
    public sealed class LocalStore
    {
        private readonly string _dbPath;
        private readonly string _sessionPath;
        private readonly string _connectionString;
        public LocalStore(string storageScope = null)
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RashidiAccountant");
            Directory.CreateDirectory(folder);
            var safeScope = String.IsNullOrWhiteSpace(storageScope) ? "auth" : System.Text.RegularExpressions.Regex.Replace(storageScope, @"[^A-Za-z0-9_-]", "_");
            _dbPath = Path.Combine(folder, "rashidi-local-" + safeScope + "-x86.db");
            _sessionPath = Path.Combine(folder, "session.dpapi");
            _connectionString = "Data Source=" + _dbPath + ";Version=3;Journal Mode=WAL;Pooling=True;";
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE IF NOT EXISTS cloud_nodes (collection TEXT NOT NULL, node_id TEXT NOT NULL, raw_json TEXT NOT NULL, updated_at INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(collection,node_id));" +
                                  "CREATE TABLE IF NOT EXISTS sync_outbox (seq INTEGER PRIMARY KEY AUTOINCREMENT, collection TEXT NOT NULL, node_id TEXT NOT NULL, operation TEXT NOT NULL, raw_json TEXT NOT NULL, created_at INTEGER NOT NULL, room_wipe_epoch INTEGER NOT NULL DEFAULT 0);" +
                                  "CREATE TABLE IF NOT EXISTS local_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);";
                cmd.ExecuteNonQuery();
                // Add the wipe-epoch column when opening a cache made by an earlier desktop build.
                bool hasEpoch = false;
                using (var check = db.CreateCommand())
                {
                    check.CommandText = "PRAGMA table_info(sync_outbox)";
                    using (var reader = check.ExecuteReader()) while (reader.Read()) if (String.Equals(Convert.ToString(reader[1]), "room_wipe_epoch", StringComparison.OrdinalIgnoreCase)) hasEpoch = true;
                }
                if (!hasEpoch) using (var migrate = db.CreateCommand()) { migrate.CommandText = "ALTER TABLE sync_outbox ADD COLUMN room_wipe_epoch INTEGER NOT NULL DEFAULT 0"; migrate.ExecuteNonQuery(); }
            }
        }
        private SQLiteConnection Open() { var c = new SQLiteConnection(_connectionString); c.Open(); using (var cmd = c.CreateCommand()) { cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;"; cmd.ExecuteNonQuery(); } return c; }
        public void SaveNode(string collection, string id, string rawJson, long updatedAt)
        {
            using (var db = Open()) using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "INSERT OR REPLACE INTO cloud_nodes(collection,node_id,raw_json,updated_at) VALUES(@c,@i,@j,@u)";
                cmd.Parameters.AddWithValue("@c", collection); cmd.Parameters.AddWithValue("@i", id); cmd.Parameters.AddWithValue("@j", rawJson); cmd.Parameters.AddWithValue("@u", updatedAt); cmd.ExecuteNonQuery();
            }
        }
        public string GetNode(string collection, string id)
        {
            using (var db = Open()) using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT raw_json FROM cloud_nodes WHERE collection=@c AND node_id=@i"; cmd.Parameters.AddWithValue("@c", collection); cmd.Parameters.AddWithValue("@i", id);
                return Convert.ToString(cmd.ExecuteScalar());
            }
        }
        public Dictionary<string, string> GetCollection(string collection)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var db = Open()) using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT node_id,raw_json FROM cloud_nodes WHERE collection=@c ORDER BY node_id"; cmd.Parameters.AddWithValue("@c", collection);
                using (var r = cmd.ExecuteReader()) while (r.Read()) result[Convert.ToString(r[0])] = Convert.ToString(r[1]);
            }
            return result;
        }
        public void RemoveNode(string collection, string id)
        {
            using (var db = Open()) using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM cloud_nodes WHERE collection=@c AND node_id=@i";
                cmd.Parameters.AddWithValue("@c", collection); cmd.Parameters.AddWithValue("@i", id); cmd.ExecuteNonQuery();
            }
        }
        public void Enqueue(string collection, string id, string operation, string rawJson)
        {
            using (var db = Open())
            {
                long wipeEpoch = 0;
                using (var meta = db.CreateCommand())
                {
                    meta.CommandText = "SELECT value FROM local_meta WHERE key='roomWipeEpoch'";
                    Int64.TryParse(Convert.ToString(meta.ExecuteScalar()), out wipeEpoch);
                }
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "INSERT INTO sync_outbox(collection,node_id,operation,raw_json,created_at,room_wipe_epoch) VALUES(@c,@i,@o,@j,@t,@e)";
                    cmd.Parameters.AddWithValue("@c", collection); cmd.Parameters.AddWithValue("@i", id); cmd.Parameters.AddWithValue("@o", operation); cmd.Parameters.AddWithValue("@j", rawJson ?? "null"); cmd.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); cmd.Parameters.AddWithValue("@e", wipeEpoch); cmd.ExecuteNonQuery();
                }
            }
        }
        public List<PendingOperation> GetPending(int maxCount)
        {
            var list = new List<PendingOperation>();
            using (var db = Open()) using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT seq,collection,node_id,operation,raw_json,created_at,room_wipe_epoch FROM sync_outbox ORDER BY seq LIMIT @n"; cmd.Parameters.AddWithValue("@n", maxCount);
                using (var r = cmd.ExecuteReader()) while (r.Read()) list.Add(new PendingOperation { Seq = Convert.ToInt64(r[0]), Collection = Convert.ToString(r[1]), Id = Convert.ToString(r[2]), Operation = Convert.ToString(r[3]), RawJson = Convert.ToString(r[4]), CreatedAt = Convert.ToInt64(r[5]), RoomWipeEpoch = Convert.ToInt64(r[6]) });
            }
            return list;
        }
        public bool HasPending(string collection, string id)
        {
            using (var db = Open()) using (var cmd = db.CreateCommand()) { cmd.CommandText = "SELECT COUNT(*) FROM sync_outbox WHERE collection=@c AND node_id=@i"; cmd.Parameters.AddWithValue("@c", collection); cmd.Parameters.AddWithValue("@i", id); return Convert.ToInt32(cmd.ExecuteScalar()) > 0; }
        }
        public void RemovePending(long seq)
        {
            using (var db = Open()) using (var cmd = db.CreateCommand()) { cmd.CommandText = "DELETE FROM sync_outbox WHERE seq=@s"; cmd.Parameters.AddWithValue("@s", seq); cmd.ExecuteNonQuery(); }
        }
        public int PendingCount
        {
            get { using (var db = Open()) using (var cmd = db.CreateCommand()) { cmd.CommandText = "SELECT COUNT(*) FROM sync_outbox"; return Convert.ToInt32(cmd.ExecuteScalar()); } }
        }
        public void SetMeta(string key, string value)
        {
            using (var db = Open()) using (var cmd = db.CreateCommand()) { cmd.CommandText = "INSERT OR REPLACE INTO local_meta(key,value) VALUES(@k,@v)"; cmd.Parameters.AddWithValue("@k", key); cmd.Parameters.AddWithValue("@v", value ?? ""); cmd.ExecuteNonQuery(); }
        }
        public string GetMeta(string key)
        {
            using (var db = Open()) using (var cmd = db.CreateCommand()) { cmd.CommandText = "SELECT value FROM local_meta WHERE key=@k"; cmd.Parameters.AddWithValue("@k", key); return Convert.ToString(cmd.ExecuteScalar()); }
        }

        public string IntegrityCheck()
        {
            using (var db = Open()) using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "PRAGMA integrity_check";
                var result = Convert.ToString(cmd.ExecuteScalar());
                return String.IsNullOrWhiteSpace(result) ? "لم تُرجع SQLite نتيجة" : result;
            }
        }
        public string DatabasePath { get { return _dbPath; } }
        public long DatabaseSizeBytes
        {
            get { try { return File.Exists(_dbPath) ? new FileInfo(_dbPath).Length : 0L; } catch { return 0L; } }
        }

        public void ClearCollections(IEnumerable<string> collections, long newWipeEpoch)
        {
            var names = (collections ?? new string[0]).Where(x => !String.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
            using (var db = Open()) using (var tx = db.BeginTransaction())
            {
                foreach (var name in names)
                {
                    using (var nodes = db.CreateCommand()) { nodes.Transaction = tx; nodes.CommandText = "DELETE FROM cloud_nodes WHERE collection=@c"; nodes.Parameters.AddWithValue("@c", name); nodes.ExecuteNonQuery(); }
                    using (var pending = db.CreateCommand()) { pending.Transaction = tx; pending.CommandText = "DELETE FROM sync_outbox WHERE collection=@c"; pending.Parameters.AddWithValue("@c", name); pending.ExecuteNonQuery(); }
                }
                using (var meta = db.CreateCommand()) { meta.Transaction = tx; meta.CommandText = "INSERT OR REPLACE INTO local_meta(key,value) VALUES('roomWipeEpoch',@v)"; meta.Parameters.AddWithValue("@v", newWipeEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)); meta.ExecuteNonQuery(); }
                tx.Commit();
            }
        }

        public void ClearAllCloudData()
        {
            using (var db = Open()) using (var tx = db.BeginTransaction())
            {
                using (var nodes = db.CreateCommand()) { nodes.Transaction = tx; nodes.CommandText = "DELETE FROM cloud_nodes"; nodes.ExecuteNonQuery(); }
                using (var pending = db.CreateCommand()) { pending.Transaction = tx; pending.CommandText = "DELETE FROM sync_outbox"; pending.ExecuteNonQuery(); }
                using (var meta = db.CreateCommand()) { meta.Transaction = tx; meta.CommandText = "DELETE FROM local_meta WHERE key <> 'deviceId'"; meta.ExecuteNonQuery(); }
                tx.Commit();
            }
            SaveProtectedSession(null);
        }

        /// <summary>Apply local node changes and enqueue every remote operation in one SQLite transaction.</summary>
        public void ApplyBatch(IList<LocalMutation> mutations, bool enqueueToCloud = true)
        {
            if (mutations == null || mutations.Count == 0) return;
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
                        var current = String.IsNullOrWhiteSpace(currentRaw) ? new JObject() : JObject.Parse(currentRaw);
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
                        var tombstone = String.IsNullOrWhiteSpace(currentRaw) ? new JObject() : JObject.Parse(currentRaw);
                        tombstone["isDeleted"] = true; tombstone["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        raw = tombstone.ToString(Formatting.None);
                    }
                    long updatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    try { var parsed = JObject.Parse(raw); if (parsed["updatedAt"] != null) Int64.TryParse(parsed["updatedAt"].ToString(), out updatedAt); } catch { }
                    using (var save = db.CreateCommand())
                    {
                        save.Transaction = tx; save.CommandText = "INSERT OR REPLACE INTO cloud_nodes(collection,node_id,raw_json,updated_at) VALUES(@c,@i,@j,@u)";
                        save.Parameters.AddWithValue("@c", mutation.Collection); save.Parameters.AddWithValue("@i", mutation.Id); save.Parameters.AddWithValue("@j", raw); save.Parameters.AddWithValue("@u", updatedAt); save.ExecuteNonQuery();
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
                            enqueue.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); enqueue.Parameters.AddWithValue("@e", wipeEpoch); enqueue.ExecuteNonQuery();
                        }
                    }
                }
                tx.Commit();
            }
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
