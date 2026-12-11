using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Infrastructure;
using Rashidi.Accountant.Windows.Models;

namespace Rashidi.Accountant.Windows.Services
{
    public sealed class CloudSyncService
    {
        private readonly FirebaseRestClient _db;
        private readonly SessionService _sessions;
        private readonly LocalStore _local;
        private readonly SemaphoreSlim _syncLock = new SemaphoreSlim(1, 1);
        private FirebaseSession _activeSession;
        private bool _localOnly;
        public event EventHandler SyncCompleted;
        public event Action<string> SyncError;
        public event Action<string> SyncWarning;
        public bool IsLocalOnly { get { return _localOnly; } }
        public bool IsOnline { get; private set; }
        public int PendingCount { get { return _local.PendingCount; } }
        public CloudSyncService(FirebaseRestClient db, SessionService sessions, LocalStore local) { _db = db; _sessions = sessions; _local = local; }

        public void ActivateLocalOnlySession(FirebaseSession session)
        {
            if (session == null || !session.IsLocal) throw new ArgumentException("جلسة الوضع المحلي غير صالحة.", "session");
            _activeSession = session;
            _localOnly = true;
            IsOnline = false;
        }

        public void QueueUpsert(string collection, string id, JObject node)
        {
            if (_localOnly) { CommitBatch(new List<LocalMutation> { LocalMutation.Upsert(collection, id, node) }); return; }
            EnsureWritePermission(collection);
            if (String.IsNullOrWhiteSpace(collection) || String.IsNullOrWhiteSpace(id)) throw new ArgumentException("اسم المجموعة والمعرف مطلوبان.");
            if (node["id"] == null) node["id"] = id;
            if (node["updatedAt"] == null) node["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var raw = node.ToString(Newtonsoft.Json.Formatting.None);
            _local.SaveNode(collection, id, raw, ReadUpdatedAt(node));
            _local.Enqueue(collection, id, "UPSERT", raw);
        }
        public void QueueStorePatch(JObject patch)
        {
            if (_localOnly) { CommitBatch(new List<LocalMutation> { LocalMutation.Patch("store", "__root__", patch) }); return; }
            EnsureWritePermission("store");
            if (patch == null || !patch.HasValues) throw new ArgumentException("تحديث إعداد المحل فارغ.");
            var currentRaw = _local.GetNode("store", "__root__");
            JObject current;
            try { current = String.IsNullOrWhiteSpace(currentRaw) ? new JObject() : JObject.Parse(currentRaw); }
            catch { current = new JObject(); }
            current.Merge(patch, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace, MergeNullValueHandling = MergeNullValueHandling.Merge });
            _local.SaveNode("store", "__root__", current.ToString(Newtonsoft.Json.Formatting.None), ReadUpdatedAt(current));
            _local.Enqueue("store", "__root__", "PATCH", patch.ToString(Newtonsoft.Json.Formatting.None));
        }

        public void QueueDelete(string collection, string id)
        {
            if (_localOnly) { CommitBatch(new List<LocalMutation> { LocalMutation.Delete(collection, id) }); return; }
            EnsureWritePermission(collection);
            var raw = _local.GetNode(collection, id);
            if (String.IsNullOrWhiteSpace(raw)) throw new InvalidOperationException("العنصر غير موجود محلياً.");
            var node = JObject.Parse(raw); node["isDeleted"] = true; node["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var rawDeleted = node.ToString(Newtonsoft.Json.Formatting.None);
            _local.SaveNode(collection, id, rawDeleted, ReadUpdatedAt(node));
            _local.Enqueue(collection, id, "DELETE", rawDeleted);
        }
        public Dictionary<string, string> GetCollection(string collection) { return _local.GetCollection(collection); }
        public string GetNode(string collection, string id) { return _local.GetNode(collection, id); }

        public void CommitBatch(IList<LocalMutation> mutations)
        {
            if (_activeSession == null) throw new InvalidOperationException("يجب إتمام تسجيل الدخول قبل حفظ العمليات.");
            if (_localOnly)
            {
                // Local trial has its own SQLite database and deliberately creates no Firebase outbox entries.
                _local.ApplyBatch(mutations, false);
                return;
            }
            foreach (var mutation in mutations ?? new List<LocalMutation>())
            {
                if (mutation.Collection == "store" && mutation.Operation == "PATCH" && !(_activeSession.IsOwner && !_activeSession.IsSubUser))
                {
                    var patch = JObject.Parse(mutation.RawJson ?? "{}");
                    var keys = new HashSet<string>(patch.Properties().Select(x => x.Name), StringComparer.Ordinal);
                    var p = _activeSession.Permissions ?? new Dictionary<string, bool>();
                    Func<string, bool> has = key => p.ContainsKey(key) && p[key];
                    bool invoiceCounterOnly = keys.All(k => k == "nextInvoiceNum" || k == "storeUpdatedAt") && (has("create_sales") || has("create_purchases") || has("edit_delete_sales") || has("edit_delete_purchases") || has("manage_returns"));
                    bool categoryOnly = keys.All(k => k == "productCategories" || k == "deletedProductCategoriesV37" || k == "storeUpdatedAt") && has("manage_products");
                    bool closingArchiveOnly = keys.All(k => k == "deletedClosingIdsV37" || k == "storeUpdatedAt") && has("manage_daily_closing");
                    if (!invoiceCounterOnly && !categoryOnly && !closingArchiveOnly) throw new UnauthorizedAccessException("لا تملك صلاحية تحديث إعدادات المحل هذه.");
                }
                else if (!IsDailyServiceInvoiceMutationAllowed(mutation)) EnsureWritePermission(mutation.Collection);
            }
            _local.ApplyBatch(mutations);
        }

        private bool IsDailyServiceInvoiceMutationAllowed(LocalMutation mutation)
        {
            if (mutation == null || _activeSession == null) return false;
            var isOwner = _activeSession.IsOwner && !_activeSession.IsSubUser;
            var permissions = _activeSession.Permissions ?? new Dictionary<string, bool>();
            var canManageServices = isOwner || (permissions.ContainsKey("manage_service_orders") && permissions["manage_service_orders"]);
            if (!canManageServices) return false;
            if (mutation.Collection == "printingCopyRecordsV31") return true;
            if (mutation.Collection == "invoices" && (mutation.Id ?? String.Empty).StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal)) return true;
            if (mutation.Collection == "transactions" && (mutation.Id ?? String.Empty).StartsWith("TX-PRG-DAILY-", StringComparison.Ordinal)) return true;
            JObject node;
            try { node = String.IsNullOrWhiteSpace(mutation.RawJson) ? new JObject() : JObject.Parse(mutation.RawJson); }
            catch { return false; }
            if (mutation.Collection == "invoices") return MoneyMath.B(node, "isProgrammingAndPrintingDailyInvoiceV31");
            if (mutation.Collection == "transactions")
                return (node["invoiceId"]?.ToString() ?? String.Empty).StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal) &&
                    String.Equals(node["type"]?.ToString(), "sale_invoice", StringComparison.Ordinal);
            return false;
        }

        private void EnsureWritePermission(string collection)
        {
            var s = _activeSession;
            if (s == null) throw new InvalidOperationException("لم يتم التحقق من جلسة المستخدم بعد.");
            var isOwner = s.IsOwner && !s.IsSubUser;
            var p = s.Permissions ?? new Dictionary<string, bool>();
            Func<string, bool> has = key => p.ContainsKey(key) && p[key];
            bool invoiceWrite = has("create_sales") || has("edit_delete_sales") || has("create_purchases") || has("edit_delete_purchases") || has("manage_returns") || has("manage_wholesale_sales");
            bool paymentWrite = has("add_payments") || has("manage_accounts") || has("manage_cashboxes");
            bool allowed;
            switch (collection)
            {
                case "store": allowed = isOwner; break;
                case "invoices": allowed = isOwner || invoiceWrite; break;
                case "quotations": allowed = isOwner || has("create_sales") || has("edit_delete_sales"); break;
                case "products": allowed = isOwner || has("manage_products") || invoiceWrite || has("stock_adjustment"); break;
                case "warehouses": allowed = isOwner || has("manage_products"); break;
                case "stockMovements": allowed = isOwner || has("manage_products") || invoiceWrite || has("stock_adjustment"); break;
                case "transactions": allowed = isOwner || invoiceWrite || paymentWrite || has("manage_expenses") || has("manage_daily_journal") || has("manage_daily_closing") || has("manage_service_orders") || has("stock_adjustment"); break;
                case "accounts": allowed = isOwner || has("manage_accounts") || paymentWrite; break;
                case "stockAdjustments": allowed = isOwner || has("stock_adjustment"); break;
                case "dailyJournalEntries": allowed = isOwner || has("manage_daily_journal"); break;
                case "dailyClosings": allowed = isOwner || has("manage_daily_closing"); break;
                case "serviceOrders": allowed = isOwner || has("manage_service_orders"); break;
                case "printingCopyRecordsV31": allowed = isOwner || has("manage_service_orders"); break;
                case "users": allowed = isOwner || has("manage_users"); break;
                case "devices": allowed = isOwner || has("manage_cloud_devices"); break;
                case "auditLogs": allowed = isOwner; break;
                default: allowed = false; break;
            }
            if (!allowed) throw new UnauthorizedAccessException("لا تملك صلاحية تنفيذ هذه العملية؛ تم منعها قبل تعديل الكاش أو طابور المزامنة.");
        }

        public async Task SyncNowAsync(FirebaseSession session)
        {
            await _syncLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (session == null) return;
                _activeSession = session;
                if (session.IsLocal || _localOnly)
                {
                    IsOnline = false;
                    return; // Local demo mode must never probe Firebase or consume a cloud device slot.
                }
                var token = await _sessions.GetFreshTokenAsync(session).ConfigureAwait(false);
                IsOnline = false;
                await _db.ProbeAsync(token, FirebasePaths.RoomNode(session.OwnerRoomKey, "meta")).ConfigureAwait(false);
                IsOnline = true;
                // Fail closed: never upload pending writes before checking the room guard and device/user revocation.
                await CheckRemoteRevocationAsync(session, token).ConfigureAwait(false);
                var currentWipeEpoch = await GetServerRoomWipeEpochAsync(session, token).ConfigureAwait(false);
                _local.SetMeta("roomWipeEpoch", currentWipeEpoch.ToString());
                await PushPendingAsync(session, token).ConfigureAwait(false);
                await PullCollectionsAsync(session, token).ConfigureAwait(false);
                await CheckRemoteRevocationAsync(session, token).ConfigureAwait(false);
                SyncCompleted?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                IsOnline = false;
                SyncError?.Invoke(ex.GetBaseException() == null ? ex.Message : ex.GetBaseException().Message);
                throw;
            }
            finally { _syncLock.Release(); }
        }

        private async Task<long> GetServerRoomWipeEpochAsync(FirebaseSession session, string token)
        {
            // Both nodes are part of the original Android wipe protocol. Read failures propagate; zero is never guessed on network errors.
            var wipeMeta = await _db.GetAsync(FirebasePaths.RoomWipeEpoch(session.OwnerRoomKey), token).ConfigureAwait(false);
            var metaEpoch = await _db.GetAsync(FirebasePaths.MetaWipeEpoch(session.OwnerRoomKey), token).ConfigureAwait(false);
            long a = 0, b = 0;
            Int64.TryParse(wipeMeta == null ? null : wipeMeta.ToString(), out a);
            Int64.TryParse(metaEpoch == null ? null : metaEpoch.ToString(), out b);
            return Math.Max(a, b);
        }

        private async Task PushPendingAsync(FirebaseSession session, string token)
        {
            foreach (var item in _local.GetPending(300))
            {
                EnsureWritePermission(item.Collection);
                // Fail closed against V1.3.28+ room wipe epochs: a stale desktop outbox must never repopulate wiped data.
                var serverWipeEpoch = await GetServerRoomWipeEpochAsync(session, token).ConfigureAwait(false);
                var localKnownEpoch = 0L; Int64.TryParse(_local.GetMeta("roomWipeEpoch"), out localKnownEpoch);
                var stale = item.RoomWipeEpoch > 0
                    ? serverWipeEpoch > item.RoomWipeEpoch
                    : (localKnownEpoch > 0 && serverWipeEpoch > localKnownEpoch) || (serverWipeEpoch > 0 && (item.CreatedAt <= 0 || serverWipeEpoch >= item.CreatedAt));
                if (stale)
                {
                    _local.RemovePending(item.Seq);
                    if (!_local.HasPending(item.Collection, item.Id)) _local.RemoveNode(item.Collection, item.Id);
                    _local.SetMeta("roomWipeEpoch", serverWipeEpoch.ToString());
                    continue;
                }
                _local.SetMeta("roomWipeEpoch", serverWipeEpoch.ToString());
                var basePath = FirebasePaths.BaseRoom(session.OwnerRoomKey);
                if (item.Operation == "PATCH")
                {
                    if (item.Collection != "store" && item.Collection != "meta") throw new InvalidOperationException("PATCH محلي مسموح فقط لعقد store/meta.");
                    await _db.PatchAsync(basePath + "/" + item.Collection, token, JObject.Parse(item.RawJson)).ConfigureAwait(false);
                }
                else if (item.Operation == "DELETE")
                {
                    var updates = new JObject();
                    updates[FirebasePaths.Sanitize(item.Collection) + "/" + FirebasePaths.Sanitize(item.Id)] = JValue.CreateNull();
                    updates["deleted_items/" + FirebasePaths.Sanitize(item.Collection) + "/" + FirebasePaths.Sanitize(item.Id)] = new JObject { [".sv"] = "timestamp" };
                    // Firebase REST multi-location PATCH is atomic, matching the Android outbox contract.
                    await _db.PatchAsync(basePath, token, updates).ConfigureAwait(false);
                }
                else
                {
                    if (item.Collection != "store" && item.Collection != "meta")
                    {
                        var tombstone = await _db.GetAsync(FirebasePaths.RoomNode(session.OwnerRoomKey, "deleted_items/" + FirebasePaths.Sanitize(item.Collection) + "/" + FirebasePaths.Sanitize(item.Id)), token).ConfigureAwait(false);
                        if (tombstone != null && tombstone.Type != JTokenType.Null && tombstone.ToString() != "false")
                        {
                            _local.RemovePending(item.Seq);
                            continue; // Never resurrect a tombstoned node.
                        }
                    }
                    var path = item.Collection == "store" || item.Collection == "meta" ? basePath + "/" + item.Collection : FirebasePaths.RoomItem(session.OwnerRoomKey, item.Collection, item.Id);
                    var node = String.IsNullOrWhiteSpace(item.RawJson) ? JValue.CreateNull() : JToken.Parse(item.RawJson);
                    await _db.PutAsync(path, token, node).ConfigureAwait(false);
                }
                _local.RemovePending(item.Seq);
            }
        }

        private async Task PullCollectionsAsync(FirebaseSession session, string token)
        {
            var coreCollections = new HashSet<string>(new[] {
                "store", "accounts", "products", "warehouses", "invoices", "transactions",
                "stockMovements", "quotations", "dailyJournalEntries", "dailyClosings"
            }, StringComparer.Ordinal);
            var protocolCollections = new HashSet<string>(new[] { "meta", "roomWipeMeta", "deleted_items" }, StringComparer.Ordinal);
            var optionalCollections = new HashSet<string>(new[] {
                "notificationsV16", "auditLogs", "dailyRepaymentSchedules", "printingCopyRecordsV31", "serviceOrders"
            }, StringComparer.Ordinal);
            var collections = new HashSet<string>(FirebasePaths.ReadableCollections(session.IsOwner, session.Permissions), StringComparer.Ordinal);
            collections.UnionWith(coreCollections);
            collections.UnionWith(protocolCollections);
            // These versioned/restricted collections are deliberately best-effort. A PERMISSION_DENIED
            // response for one of them must never suppress the core invoices/accounts/stock/journal pull.
            collections.UnionWith(optionalCollections);
            var basePath = FirebasePaths.BaseRoom(session.OwnerRoomKey);
            foreach (var collection in collections)
            {
                JToken remote;
                try { remote = await _db.GetAsync(basePath + "/" + collection, token).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    if (coreCollections.Contains(collection) || protocolCollections.Contains(collection))
                        throw new InvalidOperationException("تعذر قراءة المجموعة الأساسية " + collection + " من Firebase: " + ex.GetBaseException().Message, ex);
                    var warning = "تم تجاوز المجموعة الاختيارية/المقيدة " + collection + " دون إيقاف بقية المزامنة: " + ex.GetBaseException().Message;
                    SyncWarning?.Invoke(warning);
                    continue;
                }
                if (collection == "store" || collection == "meta" || collection == "roomWipeMeta" || collection == "deleted_items")
                {
                    var id = "__root__";
                    if (!_local.HasPending(collection, id))
                        _local.SaveNode(collection, id, (remote ?? JValue.CreateNull()).ToString(Newtonsoft.Json.Formatting.None), ReadUpdatedAt(remote as JObject));
                    continue;
                }
                var obj = remote as JObject;
                if (obj == null) continue;
                foreach (var p in obj.Properties())
                {
                    var incoming = p.Value;
                    if (incoming.Type == JTokenType.String)
                    {
                        var str = incoming.Value<string>();
                        if (!String.IsNullOrWhiteSpace(str) && (str.StartsWith("{") || str.StartsWith("[")))
                        { try { incoming = JToken.Parse(str); } catch { } }
                    }
                    var existingRaw = _local.GetNode(collection, p.Name);
                    if (_local.HasPending(collection, p.Name)) continue;
                    if (existingRaw != null)
                    {
                        JObject existing = null;
                        try { existing = JObject.Parse(existingRaw); } catch { /* إصلاح الكاش المحلي التالف بكتابة النسخة السحابية بدلاً من إسقاط المزامنة كلها. */ }
                        if (existing != null && ReadUpdatedAt(existing) > ReadUpdatedAt(incoming as JObject)) continue;
                    }
                    _local.SaveNode(collection, p.Name, incoming.ToString(Newtonsoft.Json.Formatting.None), ReadUpdatedAt(incoming as JObject));
                }
            }
            // Reconcile the source room tombstone map with the local cache so a remotely deleted item is not shown again.
            var deletedRaw = _local.GetNode("deleted_items", "__root__");
            if (!String.IsNullOrWhiteSpace(deletedRaw))
            {
                JObject deleted;
                try { deleted = JObject.Parse(deletedRaw); } catch { deleted = new JObject(); }
                foreach (var collection in deleted.Properties())
                {
                    var ids = collection.Value as JObject; if (ids == null) continue;
                    foreach (var item in ids.Properties())
                    {
                        if (item.Value == null || item.Value.Type == JTokenType.Null || item.Value.ToString() == "false") continue;
                        if (!_local.HasPending(collection.Name, item.Name)) _local.RemoveNode(collection.Name, item.Name);
                    }
                }
            }
        }

        private async Task CheckRemoteRevocationAsync(FirebaseSession session, string token)
        {
            var guard = await _db.GetAsync(FirebasePaths.DeletedRoomGuard(session.OwnerRoomKey), token).ConfigureAwait(false) as JObject;
            if (guard?["deleted"]?.Value<bool>() == true) throw new InvalidOperationException("تم حذف هذه الغرفة السحابية؛ تم إيقاف المزامنة لحماية البيانات.");
            var deviceId = _sessions.CurrentDeviceId;
            var device = await _db.GetAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "devices", deviceId), token).ConfigureAwait(false) as JObject;
            if (device?["forceLogout"]?.Value<bool>() == true) throw new InvalidOperationException("تم تسجيل خروج جهاز الكمبيوتر عن بُعد من قبل المالك.");
            var kicked = await _db.GetAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "kicked_devices", deviceId), token).ConfigureAwait(false);
            if (kicked != null && kicked.Type != JTokenType.Null && kicked.ToString() != "false") throw new InvalidOperationException("تم إلغاء تفويض جهاز الكمبيوتر من قبل المالك.");
            if (session.IsSubUser)
            {
                var user = await _db.GetAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "users", session.Uid), token).ConfigureAwait(false) as JObject;
                if (user == null || user["isDeleted"]?.Value<bool>() == true || user["isSuspended"]?.Value<bool>() == true || user["active"]?.Value<bool>() == false || user["forceLogout"]?.Value<bool>() == true || user["canAccess"]?.Value<bool>() == false)
                    throw new InvalidOperationException("تم إيقاف المستخدم الفرعي أو إلغاء صلاحياته.");
            }
            // تحديث heartbeat مع الاحتفاظ بحقول جهاز الكمبيوتر القائمة.
            if (device != null)
            {
                device["online"] = true; device["lastSeen"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await _db.PutAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "devices", deviceId), token, device).ConfigureAwait(false);
            }
        }

        public async Task ExportBackupAsync(FirebaseSession session, string path)
        {
            var obj = new JObject { ["projectId"] = FirebasePaths.ProjectId, ["ownerRoomKey"] = session.OwnerRoomKey, ["exportedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            var collections = FirebasePaths.ReadableCollections(session.IsOwner, session.Permissions);
            foreach (var c in collections)
            {
                var dict = _local.GetCollection(c); var node = new JObject();
                foreach (var kv in dict) { try { node[kv.Key] = JToken.Parse(kv.Value); } catch { node[kv.Key] = kv.Value; } }
                obj[c] = node;
            }
            System.IO.File.WriteAllText(path, obj.ToString(Newtonsoft.Json.Formatting.Indented), new System.Text.UTF8Encoding(false));
        }

        /// <summary>
        /// Owner-only, same-project/same-room JSON restore. This is a merge: absent IDs are not deleted.
        /// Existing deleted_items tombstones win so an old backup cannot resurrect deleted records.
        /// Device state and wipe metadata are deliberately not restored.
        /// </summary>
        public int ImportBackup(FirebaseSession session, string path)
        {
            if (session == null || !session.IsOwner || session.IsSubUser) throw new UnauthorizedAccessException("استعادة النسخة الاحتياطية متاحة لمالك الغرفة فقط.");
            if (String.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) throw new InvalidOperationException("ملف النسخة الاحتياطية غير موجود.");
            JObject backup;
            try { backup = JObject.Parse(System.IO.File.ReadAllText(path)); }
            catch (Exception ex) { throw new InvalidOperationException("ملف JSON غير صالح: " + ex.Message, ex); }
            if (backup["projectId"] == null || backup["projectId"].ToString() != FirebasePaths.ProjectId)
                throw new InvalidOperationException("هذه النسخة لا تنتمي إلى مشروع Firebase نفسه.");
            var sourceRoom = FirebasePaths.NormalizeRoomKey(backup["ownerRoomKey"] == null ? "" : backup["ownerRoomKey"].ToString());
            if (!String.Equals(sourceRoom, FirebasePaths.NormalizeRoomKey(session.OwnerRoomKey), StringComparison.Ordinal))
                throw new InvalidOperationException("هذه النسخة تخص غرفة سحابية مختلفة؛ تم رفض الاستيراد منعاً لخلط بيانات المحلات.");

            var allow = new HashSet<string>(FirebasePaths.OwnerCollections, StringComparer.Ordinal);
            allow.Add("store");
            var tombstoneRaw = _local.GetNode("deleted_items", "__root__");
            JObject tombstones;
            try { tombstones = String.IsNullOrWhiteSpace(tombstoneRaw) ? new JObject() : JObject.Parse(tombstoneRaw); }
            catch { tombstones = new JObject(); }
            var changes = new List<LocalMutation>();
            foreach (var property in backup.Properties())
            {
                var collection = property.Name;
                if (!allow.Contains(collection)) continue;
                var node = property.Value as JObject;
                if (node == null) continue;
                if (collection == "store")
                {
                    JObject store = node["__root__"] as JObject ?? node;
                    if (store.HasValues) changes.Add(LocalMutation.Patch("store", "__root__", (JObject)store.DeepClone()));
                    continue;
                }
                if (collection == "devices") continue; // Preserve this desktop's current registration and remote-kick state.
                var deletedIds = tombstones[collection] as JObject;
                foreach (var child in node.Properties())
                {
                    var item = child.Value as JObject;
                    if (item == null) continue;
                    if (deletedIds != null && deletedIds[child.Name] != null && deletedIds[child.Name].Type != JTokenType.Null && deletedIds[child.Name].ToString() != "false") continue;
                    var copy = (JObject)item.DeepClone();
                    if (copy["id"] == null) copy["id"] = child.Name;
                    if (!String.Equals(copy["id"].ToString(), child.Name, StringComparison.Ordinal))
                        throw new InvalidOperationException("معرف عنصر لا يطابق مفتاحه في المجموعة " + collection + ": " + child.Name);
                    if (MoneyMath.B(copy, "isDeleted")) continue;
                    changes.Add(LocalMutation.Upsert(collection, child.Name, copy));
                }
            }
            if (changes.Count == 0) throw new InvalidOperationException("لا توجد سجلات صالحة للاستعادة في هذه النسخة.");
            CommitBatch(changes);
            return changes.Count;
        }
        private static long ReadUpdatedAt(JObject o)
        {
            if (o == null) return 0; long v; return Int64.TryParse(o["updatedAt"]?.ToString(), out v) ? v : 0;
        }
    }
}
