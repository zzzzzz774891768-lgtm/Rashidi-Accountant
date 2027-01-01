using System;
using System.Collections.Generic;
using System.Globalization;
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
        private volatile FirebaseSession _activeSession;
        private volatile bool _localOnly;
        private volatile bool _isOnline;
        public event EventHandler SyncCompleted;
        public event Action<string> SyncError;
        public event Action<string> SyncWarning;
        public bool IsLocalOnly { get { return _localOnly; } }
        public bool IsOnline { get { return _isOnline; } private set { _isOnline = value; } }
        public bool IsOwnerSession { get { var s = _activeSession; return s != null && s.IsOwner && !s.IsSubUser; } }
        public bool HasPermission(string key)
        {
            var s = _activeSession;
            if (s == null) return false;
            if (s.IsOwner && !s.IsSubUser) return true;
            bool value;
            return s.Permissions != null && !String.IsNullOrWhiteSpace(key) && s.Permissions.TryGetValue(key, out value) && value;
        }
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
            if (String.IsNullOrWhiteSpace(collection) || String.IsNullOrWhiteSpace(id))
                throw new ArgumentException("اسم المجموعة والمعرف مطلوبان.");
            if (node == null) throw new ArgumentNullException("node");
            if (node["id"] == null) node["id"] = id;
            if (node["updatedAt"] == null) node["updatedAt"] = FirebaseRestClient.TrustedServerNowMs();
            // The local row and its cloud outbox operation must commit together.
            // Separate SaveNode/Enqueue calls could leave an unsynchronized local record.
            CommitBatch(new List<LocalMutation> { LocalMutation.Upsert(collection, id, node) });
        }

        public void QueueStorePatch(JObject patch, bool enqueueToCloud = true)
        {
            if (patch == null || !patch.HasValues) throw new ArgumentException("تحديث إعداد المحل فارغ.");
            var cloned = (JObject)patch.DeepClone();
            if (enqueueToCloud && IsOwnerSession && cloned["storeUpdatedAt"] == null)
            {
                long currentStoreUpdatedAt = 0L;
                try
                {
                    var currentRaw = _local.GetNode("store", "__root__");
                    var currentStore = String.IsNullOrWhiteSpace(currentRaw) ? null : JObject.Parse(currentRaw);
                    if (currentStore != null) Int64.TryParse(currentStore["storeUpdatedAt"] == null ? null : currentStore["storeUpdatedAt"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out currentStoreUpdatedAt);
                }
                catch (Newtonsoft.Json.JsonException ex) { throw new InvalidOperationException("تعذر قراءة طابع إعدادات المحل قبل المزامنة.", ex); }
                cloned["storeUpdatedAt"] = Math.Max(FirebaseRestClient.TrustedServerNowMs(), currentStoreUpdatedAt + 1L);
            }
            var mutation = LocalMutation.Patch("store", "__root__", cloned);
            mutation.EnqueueToCloud = enqueueToCloud;
            if (!enqueueToCloud)
            {
                _local.ApplyBatch(new List<LocalMutation> { mutation }, false);
                return;
            }
            // LocalStore merges the patch and inserts its outbox record in one transaction.
            CommitBatch(new List<LocalMutation> { mutation });
        }

        public void QueueDelete(string collection, string id)
        {
            if (String.IsNullOrWhiteSpace(collection) || String.IsNullOrWhiteSpace(id))
                throw new ArgumentException("اسم المجموعة والمعرف مطلوبان.");
            if (String.IsNullOrWhiteSpace(_local.GetNode(collection, id)))
                throw new InvalidOperationException("العنصر غير موجود محلياً.");
            // DELETE is represented locally as a soft-delete tombstone and uploaded through
            // Firebase's atomic multi-location delete_items protocol.
            CommitBatch(new List<LocalMutation> { LocalMutation.Delete(collection, id) });
        }

        public Dictionary<string, string> GetCollection(string collection) { return _local.GetCollection(collection); }
        public Dictionary<string, Dictionary<string, string>> GetCollections(IEnumerable<string> collections) { return _local.GetCollections(collections); }
        public Dictionary<string, int> GetCollectionCounts(IEnumerable<string> collections) { return _local.GetCollectionCounts(collections); }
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
            var batch = mutations ?? new List<LocalMutation>();
            var session = _activeSession;
            foreach (var mutation in batch)
            {
                EnsureMutationAllowed(mutation, batch, session, false);
            }
            _local.ApplyBatch(mutations);
        }

        private void EnsureMutationAllowed(LocalMutation mutation, IList<LocalMutation> batch, FirebaseSession session, bool fromOutbox)
        {
            if (mutation == null) return;
            if (session == null) throw new InvalidOperationException("لم يتم التحقق من جلسة المستخدم بعد.");
            if (mutation.Collection == "store" && mutation.Operation == "PATCH" && !(session.IsOwner && !session.IsSubUser))
            {
                JObject patch;
                try { patch = JObject.Parse(mutation.RawJson ?? "{}"); }
                catch (Newtonsoft.Json.JsonException ex)
                {
                    throw new InvalidOperationException("بيانات تحديث إعدادات المحل غير صالحة: " + ex.Message, ex);
                }
                var keys = new HashSet<string>(patch.Properties().Select(x => x.Name), StringComparer.Ordinal);
                if (!mutation.EnqueueToCloud && IsAllowedLocalOnlyStorePatch(keys)) return;
                var p = session.Permissions ?? new Dictionary<string, bool>();
                Func<string, bool> has = key => p.ContainsKey(key) && p[key];
                if (!IsAllowedSubUserStorePatch(keys, has))
                    throw new UnauthorizedAccessException("لا تملك صلاحية تحديث إعدادات المحل هذه.");
                return;
            }
            if ((mutation.Collection == "notifications_outbox" || mutation.Collection == "notificationsReadState") &&
                IsNotificationMutationAllowed(mutation, session, fromOutbox))
            {
                return;
            }
            if (IsDailyServiceInvoiceMutationAllowed(mutation, batch, session) ||
                IsArchiveRestoreMutationAllowed(mutation, session, fromOutbox) ||
                IsInvoiceRestoreLinkedMutationAllowed(mutation, batch, session, fromOutbox) ||
                IsAnnualClosingMutationAllowed(mutation, batch, session, fromOutbox) ||
                IsDailyClosingRefreshMutationAllowed(mutation, batch, session, fromOutbox))
            {
                return;
            }
            if (mutation.Collection == "quotations" && !(session.IsOwner && !session.IsSubUser))
            {
                var qp = session.Permissions ?? new Dictionary<string, bool>();
                Func<string, bool> qhas = key => qp.ContainsKey(key) && qp[key];
                var isDel = String.Equals(mutation.Operation, "DELETE", StringComparison.OrdinalIgnoreCase);
                if (!qhas("edit_delete_sales"))
                {
                    if (isDel || !qhas("create_sales"))
                        throw new UnauthorizedAccessException("تعديل أو حذف عرض السعر يتطلب صلاحية تعديل/حذف المبيعات.");
                    if (!fromOutbox)
                    {
                        var existingQ = _local.GetNode("quotations", mutation.Id);
                        if (!String.IsNullOrWhiteSpace(existingQ))
                            throw new UnauthorizedAccessException("لا تملك صلاحية تعديل عرض سعر موجود؛ الصلاحية للإنشاء فقط.");
                    }
                    return;
                }
            }
            EnsureWritePermission(mutation.Collection, mutation.Operation, session);
        }

        private static bool IsAllowedLocalOnlyStorePatch(HashSet<string> keys)
        {
            return keys != null && keys.Count > 0 && keys.All(k =>
                k == "nextInvoiceNum" || k == "nextQuotationNum" ||
                k == "productCategories" || k == "storeUpdatedAt");
        }

        private static bool IsAllowedSubUserStorePatch(HashSet<string> keys, Func<string, bool> has)
        {
            if (keys == null || keys.Count == 0) return false;
            // Match Android 1.3.80 database.rules.json:22-34: store sub-user writes are restricted strictly
            // to closedUpToDate and annualClosings for users with perform_annual_closing permission.
            return keys.All(k => k == "closedUpToDate" || k == "annualClosings") && has("perform_annual_closing");
        }

        private bool IsOutboxStorePatchAllowed(FirebaseSession session, string rawJson)
        {
            if (session != null && session.IsOwner && !session.IsSubUser) return true;
            if (session == null) return false;
            JObject patch;
            try { patch = JObject.Parse(rawJson ?? "{}"); }
            catch { return false; }
            var keys = new HashSet<string>(patch.Properties().Select(x => x.Name), StringComparer.Ordinal);
            var p = session.Permissions ?? new Dictionary<string, bool>();
            Func<string, bool> has = key => p.ContainsKey(key) && p[key];
            return IsAllowedSubUserStorePatch(keys, has);
        }

        private bool IsNotificationMutationAllowed(LocalMutation mutation, FirebaseSession session, bool fromOutbox = false)
        {
            if (mutation == null || session == null) return false;
            if (mutation.Collection == "notifications_outbox" && mutation.Operation == "UPSERT" && !String.IsNullOrWhiteSpace(mutation.RawJson))
            {
                try
                {
                    var objCheck = JToken.Parse(mutation.RawJson) as JObject;
                    if (objCheck != null && String.Equals((string)objCheck["source"], "system_scheduler", StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                catch { return false; }
            }
            if (session.IsOwner && !session.IsSubUser) return true;
            var p = session.Permissions ?? new Dictionary<string, bool>();
            Func<string, bool> has = key => p.ContainsKey(key) && p[key];
            if (mutation.Collection == "notificationsReadState")
            {
                if (!String.Equals(mutation.Id, session.Uid, StringComparison.Ordinal) &&
                    !String.Equals(mutation.Id, "shared", StringComparison.Ordinal)) return false;
                if (mutation.Operation == "UPSERT")
                {
                    JToken stateToken;
                    try { stateToken = String.IsNullOrWhiteSpace(mutation.RawJson) ? JValue.CreateNull() : JToken.Parse(mutation.RawJson); }
                    catch { return false; }
                    var stateObj = stateToken as JObject;
                    if (stateObj != null && stateObj["updatedAt"] != null && stateObj["updatedAt"].Type != JTokenType.Null)
                    {
                        var ut = stateObj["updatedAt"].Type;
                        if (ut != JTokenType.Integer && ut != JTokenType.Float) return false;
                    }
                }
                return true;
            }
            if (mutation.Collection == "notifications_outbox")
            {
                if (mutation.Operation == "DELETE")
                    return (mutation.Id ?? String.Empty).StartsWith("NOTIF_DJ_", StringComparison.Ordinal) && has("manage_daily_journal");
                if (mutation.Operation == "UPSERT")
                {
                    if (!fromOutbox && !String.IsNullOrWhiteSpace(_local.GetNode("notifications_outbox", mutation.Id)))
                        return false;
                    JObject obj;
                    try { obj = JObject.Parse(mutation.RawJson ?? "{}"); }
                    catch { return false; }
                    var createdBy = (string)obj["createdByUid"] ?? String.Empty;
                    var createdAt = obj["createdAt"];
                    var hasNumericCreatedAt = createdAt != null && (createdAt.Type == JTokenType.Integer || createdAt.Type == JTokenType.Float);
                    var type = ((string)obj["type"] ?? String.Empty).ToLowerInvariant();
                    var title = (string)obj["title"] ?? String.Empty;
                    var body = (string)obj["body"] ?? String.Empty;
                    var source = (string)obj["source"] ?? String.Empty;
                    var allowedType = type == "debt_limit_exceeded" || type == "debt_limit" || type == "journal_overdue" || type == "low_stock";
                    return hasNumericCreatedAt &&
                        String.Equals(createdBy, session.Uid, StringComparison.Ordinal) &&
                        !IsTrueToken(obj["isAdminBroadcast"]) &&
                        allowedType &&
                        title.Length <= 120 &&
                        body.Length <= 500 &&
                        !String.Equals(source, "system_scheduler", StringComparison.Ordinal);
                }
            }
            return false;
        }

        private static bool IsTrueToken(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return false;
            if (token.Type == JTokenType.Boolean) return token.Value<bool>();
            if (token.Type == JTokenType.Integer) return token.Value<long>() != 0L;
            if (token.Type == JTokenType.Float) return Math.Abs(token.Value<double>()) > 0d;
            bool parsed;
            if (Boolean.TryParse(token.ToString(), out parsed)) return parsed;
            long num;
            if (Int64.TryParse(token.ToString(), out num)) return num != 0L;
            return false;
        }

        private static bool IsFalseToken(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return false;
            if (token.Type == JTokenType.Boolean) return !token.Value<bool>();
            if (token.Type == JTokenType.Integer) return token.Value<long>() == 0L;
            if (token.Type == JTokenType.Float) return Math.Abs(token.Value<double>()) == 0d;
            bool parsed;
            if (Boolean.TryParse(token.ToString(), out parsed)) return !parsed;
            long num;
            if (Int64.TryParse(token.ToString(), out num)) return num == 0L;
            return false;
        }

        private bool IsInvoiceRestoreLinkedMutationAllowed(LocalMutation mutation, IList<LocalMutation> batch, FirebaseSession session, bool fromOutbox = false)
        {
            if (mutation == null || mutation.Operation != "UPSERT" || session == null) return false;
            var permissions = session.Permissions ?? new Dictionary<string, bool>();
            if (!(session.IsOwner && !session.IsSubUser) &&
                !(permissions.ContainsKey("manage_trash_archive") && permissions["manage_trash_archive"])) return false;

            // Only genuine archive restores in this same batch may authorize their dependent
            // records. Date matching is required for daily-close refreshes; invoice product and
            // movement mutations additionally require an exact invoice/component relationship.
            var anchors = (batch ?? new List<LocalMutation>()).Where(x => x != null && x.Operation == "UPSERT" &&
                (x.Collection == "invoices" || x.Collection == "dailyJournalEntries" || x.Collection == "transactions" || x.Collection == "serviceOrders") &&
                IsArchiveRestoreMutationAllowed(x, session, fromOutbox)).ToList();
            if (anchors.Count == 0) return false;
            var anchorRows = new List<Tuple<string, JObject>>();
            foreach (var anchor in anchors)
            {
                try { anchorRows.Add(Tuple.Create(anchor.Collection, JObject.Parse(anchor.RawJson ?? "{}"))); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("CloudSyncService anchor parse failed (" + anchor.Collection + "/" + anchor.Id + "): " + ex.Message); }
            }
            var anchorDates = new HashSet<string>(anchorRows.Select(x => ServiceDailyInvoiceEngine.NormalizeDate(
                x.Item1 == "serviceOrders" && !String.IsNullOrWhiteSpace((string)x.Item2["deliveredDate"])
                    ? (string)x.Item2["deliveredDate"] : (string)x.Item2["date"]))
                .Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var restoredInvoices = anchorRows.Where(x => x.Item1 == "invoices").ToList();

            if (mutation.Collection == "products")
            {
                var raw = _local.GetNode("products", mutation.Id);
                if (String.IsNullOrWhiteSpace(raw)) return false;
                var productId = mutation.Id ?? String.Empty;
                foreach (var entry in restoredInvoices)
                {
                    var invoice = entry.Item2;
                    foreach (var line in (invoice["items"] as JArray ?? new JArray()).OfType<JObject>())
                    {
                        if (String.Equals((string)line["productId"], productId, StringComparison.Ordinal)) return true;
                        var components = line["compositeComponents"] as JArray;
                        if (components == null || components.Count == 0)
                        {
                            var baseId = (string)line["productId"] ?? String.Empty;
                            var baseRaw = _local.GetNode("products", baseId);
                            try
                            {
                                var baseProduct = String.IsNullOrWhiteSpace(baseRaw) ? null : JObject.Parse(baseRaw);
                                if (MoneyMath.B(baseProduct, "isComposite")) components = baseProduct["compositeComponents"] as JArray;
                            }
                            catch { components = null; }
                        }
                        if ((components ?? new JArray()).OfType<JObject>().Any(component =>
                            String.Equals((string)component["productId"], productId, StringComparison.Ordinal))) return true;
                    }
                }
            }
            else if (mutation.Collection == "stockMovements")
            {
                var movementId = mutation.Id ?? String.Empty;
                return restoredInvoices.Any(entry =>
                {
                    var invoiceId = (string)entry.Item2["id"] ?? String.Empty;
                    return movementId.StartsWith("MOV-INV-" + invoiceId + "-", StringComparison.Ordinal) ||
                        movementId.StartsWith("MOV-RET-" + invoiceId + "-", StringComparison.Ordinal);
                });
            }
            else if (mutation.Collection == "dailyClosings")
            {
                try
                {
                    var oldRaw = _local.GetNode("dailyClosings", mutation.Id);
                    if (String.IsNullOrWhiteSpace(oldRaw)) return false;
                    var oldClose = JObject.Parse(oldRaw);
                    var newClose = JObject.Parse(mutation.RawJson ?? "{}");
                    var closeDate = ServiceDailyInvoiceEngine.NormalizeDate((string)oldClose["date"]);
                    return anchorDates.Contains(closeDate) && !MoneyMath.B(oldClose, "isDeleted") && !MoneyMath.B(oldClose, "isArchived") &&
                        !MoneyMath.B(newClose, "isDeleted") && !MoneyMath.B(newClose, "isArchived") &&
                        ServiceDailyInvoiceEngine.NormalizeDate((string)newClose["date"]) == closeDate &&
                        String.Equals((string)newClose["id"], mutation.Id, StringComparison.Ordinal);
                }
                catch { return false; }
            }
            else if (mutation.Collection == "transactions")
            {
                try
                {
                    var oldRaw = _local.GetNode("transactions", mutation.Id);
                    if (!String.IsNullOrWhiteSpace(oldRaw))
                    {
                        var oldTx = JObject.Parse(oldRaw);
                        foreach (var entry in restoredInvoices)
                        {
                            var invoice = entry.Item2;
                            var invoiceId = (string)invoice["id"] ?? String.Empty;
                            var invoiceTx = (string)invoice["txId"] ?? String.Empty;
                            var paymentTx = (string)invoice["paymentTxId"] ?? String.Empty;
                            if (String.Equals((string)oldTx["invoiceId"], invoiceId, StringComparison.Ordinal) ||
                                String.Equals(mutation.Id, invoiceTx, StringComparison.Ordinal) ||
                                (!String.IsNullOrWhiteSpace(paymentTx) && String.Equals(mutation.Id, paymentTx, StringComparison.Ordinal))) return true;
                        }
                    }

                    // Settlement updates are allowed only when an active daily close on a restored
                    // source date is also updated in this exact batch and the voucher is linked to it.
                    var transaction = JObject.Parse(mutation.RawJson ?? "{}");
                    var closingId = (string)transaction["dailyClosingId"] ?? String.Empty;
                    if (String.IsNullOrWhiteSpace(closingId)) return false;
                    var closingMutation = (batch ?? new List<LocalMutation>()).FirstOrDefault(x => x != null &&
                        x.Collection == "dailyClosings" && x.Operation == "UPSERT" && x.Id == closingId);
                    if (closingMutation == null) return false;
                    var oldCloseRaw = _local.GetNode("dailyClosings", closingId);
                    if (String.IsNullOrWhiteSpace(oldCloseRaw)) return false;
                    var oldClose = JObject.Parse(oldCloseRaw);
                    var newClose = JObject.Parse(closingMutation.RawJson ?? "{}");
                    var closeDate = ServiceDailyInvoiceEngine.NormalizeDate((string)oldClose["date"]);
                    var isLinkedVoucher = String.Equals(mutation.Id, (string)newClose["settlementTxId"], StringComparison.Ordinal) ||
                        String.Equals(mutation.Id, "TX-DC-" + closingId, StringComparison.Ordinal);
                    return isLinkedVoucher && anchorDates.Contains(closeDate) &&
                        !MoneyMath.B(oldClose, "isDeleted") && !MoneyMath.B(oldClose, "isArchived") &&
                        !MoneyMath.B(newClose, "isDeleted") && !MoneyMath.B(newClose, "isArchived") &&
                        ServiceDailyInvoiceEngine.NormalizeDate((string)newClose["date"]) == closeDate;
                }
                catch { return false; }
            }
            return false;
        }

        private bool IsArchiveRestoreMutationAllowed(LocalMutation mutation, FirebaseSession session, bool fromOutbox = false)
        {
            if (mutation == null || mutation.Operation != "UPSERT" || session == null) return false;
            var permissions = session.Permissions ?? new Dictionary<string, bool>();
            var canArchive = (session.IsOwner && !session.IsSubUser) || (permissions.ContainsKey("manage_trash_archive") && permissions["manage_trash_archive"]);
            if (!canArchive) return false;
            var allowed = new HashSet<string>(new[] { "accounts", "invoices", "products", "transactions", "dailyJournalEntries", "dailyClosings", "serviceOrders" }, StringComparer.Ordinal);
            if (!allowed.Contains(mutation.Collection ?? String.Empty)) return false;
            try
            {
                var restored = JObject.Parse(mutation.RawJson ?? "{}");
                if (MoneyMath.B(restored, "isArchived") || MoneyMath.B(restored, "isDeleted")) return false;
                if (!String.Equals((string)restored["id"], mutation.Id, StringComparison.Ordinal)) return false;
                // When re-checking an item already committed into sync_outbox, ApplyBatch has already
                // updated cloud_nodes with isArchived=false. Validate against the pre-mutation node
                // only during CommitBatch (!fromOutbox).
                if (fromOutbox) return true;
                var previousRaw = _local.GetNode(mutation.Collection, mutation.Id);
                if (String.IsNullOrWhiteSpace(previousRaw)) return false;
                var previous = JObject.Parse(previousRaw);
                var isArchivedRestore = MoneyMath.B(previous, "isArchived");
                var isServiceSoftDeleteRestore = String.Equals(mutation.Collection, "serviceOrders", StringComparison.Ordinal) &&
                    MoneyMath.B(previous, "isDeleted") && !MoneyMath.B(previous, "isArchived");
                return isArchivedRestore || isServiceSoftDeleteRestore;
            }
            catch { return false; }
        }

        private bool IsDailyServiceInvoiceMutationAllowed(LocalMutation mutation, IList<LocalMutation> batch, FirebaseSession session)
        {
            if (mutation == null || session == null) return false;
            var isOwner = session.IsOwner && !session.IsSubUser;
            var permissions = session.Permissions ?? new Dictionary<string, bool>();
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
            {
                if ((node["invoiceId"]?.ToString() ?? String.Empty).StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal) &&
                    String.Equals(node["type"]?.ToString(), "sale_invoice", StringComparison.Ordinal))
                    return true;
                var txId = mutation.Id ?? String.Empty;
                var hasServiceInBatch = (batch ?? new List<LocalMutation>()).Any(x => x != null &&
                    (x.Collection == "serviceOrders" || x.Collection == "printingCopyRecordsV31"));
                if (hasServiceInBatch && (txId.StartsWith("TX-DC-", StringComparison.Ordinal) ||
                    (node["type"]?.ToString() ?? String.Empty).StartsWith("daily_closing", StringComparison.Ordinal)))
                {
                    var dcId = (string)node["dailyClosingId"] ?? String.Empty;
                    if (!String.IsNullOrWhiteSpace(dcId) && (batch ?? new List<LocalMutation>()).Any(x => x != null && x.Collection == "dailyClosings" && x.Id == dcId))
                        return true;
                }
            }
            if (mutation.Collection == "dailyClosings" && mutation.Operation == "UPSERT")
            {
                var hasServiceInBatch = (batch ?? new List<LocalMutation>()).Any(x => x != null &&
                    (x.Collection == "serviceOrders" || x.Collection == "printingCopyRecordsV31"));
                if (hasServiceInBatch && !MoneyMath.B(node, "isDeleted") && !MoneyMath.B(node, "isArchived"))
                    return true;
            }
            return false;
        }

        private bool IsAnnualClosingMutationAllowed(LocalMutation mutation, IList<LocalMutation> batch, FirebaseSession session, bool fromOutbox)
        {
            if (mutation == null || session == null || !String.Equals(mutation.Operation, "PATCH", StringComparison.OrdinalIgnoreCase)) return false;
            var p = session.Permissions ?? new Dictionary<string, bool>();
            if (!((session.IsOwner && !session.IsSubUser) || (p.ContainsKey("perform_annual_closing") && p["perform_annual_closing"]))) return false;
            if (!fromOutbox)
            {
                var hasStoreClosing = (batch ?? new List<LocalMutation>()).Any(x => x != null && x.Collection == "store" && x.Operation == "PATCH" && !String.IsNullOrWhiteSpace(x.RawJson) && x.RawJson.IndexOf("annualClosings", StringComparison.Ordinal) >= 0);
                if (!hasStoreClosing) return false;
            }
            JObject patch;
            try { patch = JObject.Parse(mutation.RawJson ?? "{}"); }
            catch { return false; }
            var keys = patch.Properties().Select(x => x.Name).ToList();
            if (keys.Count == 0) return false;
            if (mutation.Collection == "accounts")
                return keys.All(k => k == "openingBalance" || k == "updatedAt");
            if (mutation.Collection == "invoices" || mutation.Collection == "transactions" || mutation.Collection == "dailyClosings")
                return keys.All(k => k == "annualClosingId" || k == "closedFiscalYear" || k == "updatedAt");
            return false;
        }

        private bool IsDailyClosingRefreshMutationAllowed(LocalMutation mutation, IList<LocalMutation> batch, FirebaseSession session, bool fromOutbox)
        {
            if (mutation == null || session == null) return false;
            if (!String.Equals(mutation.Operation, "UPSERT", StringComparison.OrdinalIgnoreCase)) return false;
            if (session.IsOwner && !session.IsSubUser) return true;

            bool isClosingDoc = String.Equals(mutation.Collection, "dailyClosings", StringComparison.Ordinal);
            bool isSettlementTx = String.Equals(mutation.Collection, "transactions", StringComparison.Ordinal) &&
                                  !String.IsNullOrEmpty(mutation.Id) &&
                                  mutation.Id.StartsWith("TX-DC-", StringComparison.Ordinal);
            if (!isClosingDoc && !isSettlementTx) return false;

            var p = session.Permissions ?? new Dictionary<string, bool>();
            Func<string, bool> has = key => p.ContainsKey(key) && p[key];
            if (has("manage_daily_closing")) return true;
            if (mutation.EnqueueToCloud && !has("manage_cashboxes")) return false;

            bool hasRelatedWrite =
                has("create_sales") || has("edit_delete_sales") ||
                has("create_purchases") || has("edit_delete_purchases") ||
                has("manage_returns") || has("manage_wholesale_sales") ||
                has("add_payments") || has("manage_accounts") || has("manage_cashboxes") ||
                has("manage_expenses") || has("manage_daily_journal") ||
                has("manage_service_orders") || has("stock_adjustment");
            if (!hasRelatedWrite) return false;

            if (isClosingDoc)
            {
                var existing = _local.GetNode("dailyClosings", mutation.Id);
                if (String.IsNullOrWhiteSpace(existing)) return false;
            }
            if (isSettlementTx)
            {
                JObject tx;
                try { tx = JObject.Parse(mutation.RawJson ?? "{}"); }
                catch { return false; }
                var txType = Convert.ToString(tx["type"] ?? "", CultureInfo.InvariantCulture);
                if (!String.Equals(txType, "daily_closing_settlement", StringComparison.Ordinal)) return false;
                var closingId = Convert.ToString(tx["dailyClosingId"] ?? tx["docRef"] ?? "", CultureInfo.InvariantCulture);
                if (String.IsNullOrWhiteSpace(closingId)) return false;
                var existingClosing = _local.GetNode("dailyClosings", closingId);
                if (String.IsNullOrWhiteSpace(existingClosing)) return false;
            }

            if (!fromOutbox)
            {
                var hasSourceMutation = (batch ?? new List<LocalMutation>()).Any(x =>
                    x != null &&
                    !String.Equals(x.Collection, "dailyClosings", StringComparison.Ordinal) &&
                    !(String.Equals(x.Collection, "transactions", StringComparison.Ordinal) &&
                      !String.IsNullOrEmpty(x.Id) && x.Id.StartsWith("TX-DC-", StringComparison.Ordinal)) &&
                    (x.Collection == "invoices" || x.Collection == "transactions" ||
                     x.Collection == "dailyJournalEntries" || x.Collection == "serviceOrders" ||
                     x.Collection == "quotations"));
                if (!hasSourceMutation) return false;
            }

            return true;
        }

        private void EnsureWritePermission(string collection, string operation, FirebaseSession session)
        {
            var s = session;
            if (s == null) throw new InvalidOperationException("لم يتم التحقق من جلسة المستخدم بعد.");
            var isOwner = s.IsOwner && !s.IsSubUser;
            var isDelete = String.Equals(operation, "DELETE", StringComparison.OrdinalIgnoreCase);
            var p = s.Permissions ?? new Dictionary<string, bool>();
            Func<string, bool> has = key => p.ContainsKey(key) && p[key];
            bool invoiceWrite = has("create_sales") || has("edit_delete_sales") || has("create_purchases") || has("edit_delete_purchases") || has("manage_returns") || has("manage_wholesale_sales");
            bool paymentWrite = has("add_payments") || has("manage_accounts") || has("manage_cashboxes");
            bool allowed;
            switch (collection)
            {
                case "store": allowed = isOwner; break;
                case "invoices": allowed = isOwner || (isDelete ? (has("edit_delete_sales") || has("edit_delete_purchases")) : invoiceWrite); break;
                case "quotations": allowed = isOwner || (isDelete ? has("edit_delete_sales") : (has("create_sales") || has("edit_delete_sales"))); break;
                case "products": allowed = isOwner || has("manage_products") || (!isDelete && (invoiceWrite || has("stock_adjustment"))); break;
                case "warehouses": allowed = isOwner || has("manage_products"); break;
                case "stockMovements": allowed = isOwner || has("manage_products") || has("stock_adjustment") || has("edit_delete_sales") || has("edit_delete_purchases") || (!isDelete && (has("create_sales") || has("create_purchases") || has("manage_returns") || has("manage_wholesale_sales"))); break;
                case "transactions": allowed = isOwner || invoiceWrite || paymentWrite || has("manage_expenses") || has("manage_daily_journal") || has("manage_daily_closing") || has("manage_service_orders") || has("stock_adjustment"); break;
                case "accounts": allowed = isOwner || has("manage_accounts") || has("manage_cashboxes"); break;
                case "stockAdjustments": allowed = isOwner || has("stock_adjustment"); break;
                case "dailyJournalEntries": allowed = isOwner || has("manage_daily_journal"); break;
                case "dailyClosings": allowed = isOwner || has("manage_daily_closing") || has("delete_daily_closing") || has("manage_cashboxes"); break;
                case "serviceOrders": allowed = isOwner || has("manage_service_orders") || (!p.ContainsKey("manage_service_orders") && (isDelete ? has("edit_delete_sales") : (has("create_sales") || has("edit_delete_sales")))); break;
                case "printingCopyRecordsV31": allowed = isOwner || has("manage_service_orders") || has("edit_delete_sales") || (!isDelete && has("create_sales")); break;
                case "users": allowed = isOwner || has("manage_users"); break;
                case "devices": allowed = isOwner; break;
                // Notification read state is a shared room property for the owner. Sub-users
                // keep their read markers in their local profile and never write this collection.
                case "notifications_outbox": case "notificationsReadState": allowed = isOwner; break;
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
                var localKnownEpoch = 0L;
                Int64.TryParse(_local.GetMeta("roomWipeEpoch"), out localKnownEpoch);
                var currentWipeEpoch = await GetServerRoomWipeEpochAsync(session, token).ConfigureAwait(false);
                if (currentWipeEpoch > 0 && currentWipeEpoch > localKnownEpoch)
                {
                    _local.ClearCollections(RemoteWipeLocalCollections(), currentWipeEpoch);
                }
                var pushResult = await PushPendingAsync(session, token, currentWipeEpoch, localKnownEpoch).ConfigureAwait(false);
                if (pushResult == PendingPushResult.RetryPending)
                    throw new InvalidOperationException("توجد عمليات محلية لم يؤكد الخادم تنفيذها؛ أوقفنا سحب البيانات السحابية حتى لا تُستبدل تعديلات أحدث بنسخة قديمة. ستبقى العمليات محفوظة لإعادة المحاولة.");
                if (pushResult == PendingPushResult.RemoteWipeApplied)
                    throw new InvalidOperationException("اكتُشف مسح حديث للغرفة أثناء الرفع؛ أوقفنا بقية المزامنة ونظفنا البيانات المحلية القديمة. أعد المزامنة بعد مراجعة الجهاز الرئيسي.");
                if (currentWipeEpoch > localKnownEpoch)
                    _local.SetMeta("roomWipeEpoch", currentWipeEpoch.ToString());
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

        /// <summary>
        /// Lightweight best-effort notification refresh. Android receives these through live
        /// Firebase listeners; the Windows desktop polls this single optional collection more
        /// frequently than the full accounting sync so new alerts appear without a 30s delay.
        /// A notification-read outage never blocks accounting or changes session state.
        /// </summary>
        public async Task RefreshNotificationsAsync(FirebaseSession session)
        {
            if (session == null || session.IsLocal || _localOnly) return;
            if (!await _syncLock.WaitAsync(0).ConfigureAwait(false)) return;
            try
            {
                var token = await _sessions.GetFreshTokenAsync(session).ConfigureAwait(false);
                var remoteOutboxToken = await _db.GetAsync(FirebasePaths.RoomNode(session.OwnerRoomKey, "notifications_outbox"), token).ConfigureAwait(false);
                var remoteOutbox = remoteOutboxToken as JObject;
                if (remoteOutbox != null)
                {
                    var nodes = new List<KeyValuePair<string, string>>();
                    var completeSnapshot = true;
                    foreach (var property in remoteOutbox.Properties())
                    {
                        var incoming = property.Value;
                        if (incoming == null || incoming.Type == JTokenType.Null) { completeSnapshot = false; continue; }
                        if (incoming.Type == JTokenType.String)
                        {
                            var raw = (incoming.Value<string>() ?? String.Empty).Trim();
                            if (raw.StartsWith("{"))
                            {
                                try { incoming = JToken.Parse(raw); } catch (Newtonsoft.Json.JsonException parseError) { completeSnapshot = false; System.Diagnostics.Trace.TraceWarning("Notification snapshot contains invalid JSON: " + parseError.Message); continue; }
                            }
                            else { completeSnapshot = false; continue; }
                        }
                        if (incoming.Type != JTokenType.Object) { completeSnapshot = false; continue; }
                        nodes.Add(new KeyValuePair<string, string>(property.Name, incoming.ToString(Newtonsoft.Json.Formatting.None)));
                    }
                    if (nodes.Count > 0) _local.ApplyRemoteNodes("notifications_outbox", nodes, completeSnapshot);
                    else if (completeSnapshot && !remoteOutbox.Properties().Any())
                        _local.ApplyRemoteNodes("notifications_outbox", nodes, true);
                    else SyncWarning?.Invoke("أعادت Firebase مجموعة إشعارات جزئية أو غير صالحة؛ احتُفظ بذاكرة الإشعارات المحلية.");
                }
                else if (remoteOutboxToken == null || remoteOutboxToken.Type == JTokenType.Null)
                {
                    // Empty/missing optional notification node on Firebase is normal.
                    // Preserve local cache silently without showing a sync error banner.
                    System.Diagnostics.Trace.TraceInformation("Firebase returned empty notifications_outbox; keeping local cache.");
                }
                var remoteReadStateToken = await _db.GetAsync(FirebasePaths.RoomNode(session.OwnerRoomKey, "notificationsReadState"), token).ConfigureAwait(false);
                var remoteReadState = remoteReadStateToken as JObject;
                if (remoteReadState != null)
                {
                    var stateNodes = new List<KeyValuePair<string, string>>();
                    var completeReadSnapshot = true;
                    foreach (var property in remoteReadState.Properties())
                    {
                        if (property.Value == null || property.Value.Type == JTokenType.Null) { completeReadSnapshot = false; continue; }
                        stateNodes.Add(new KeyValuePair<string, string>(property.Name, property.Value.ToString(Newtonsoft.Json.Formatting.None)));
                    }
                    if (stateNodes.Count > 0) _local.ApplyRemoteNodes("notificationsReadState", stateNodes, completeReadSnapshot);
                    else if (completeReadSnapshot && !remoteReadState.Properties().Any())
                        _local.ApplyRemoteNodes("notificationsReadState", stateNodes, true);
                    else SyncWarning?.Invoke("أعادت Firebase حالة قراءة جزئية أو غير صالحة؛ احتُفظ بالحالة المحلية.");
                }
                else if (remoteReadStateToken == null || remoteReadStateToken.Type == JTokenType.Null)
                {
                    // Empty/missing optional read-state node on Firebase is normal.
                    // Preserve local state silently without showing a sync error banner.
                    System.Diagnostics.Trace.TraceInformation("Firebase returned empty notificationsReadState; keeping local state.");
                }
            }
            finally
            {
                _syncLock.Release();
            }
        }

        /// <summary>
        /// Writes an entity only against the ETag of the exact remote version observed, and
        /// resolves tombstones before the write. Firebase REST has no cross-path transaction;
        /// the post-write tombstone check plus conditional rollback makes a concurrent delete
        /// authoritative without deleting a newer concurrent node edit.
        /// </summary>
        private async Task<bool> PutNodeUnlessTombstonedAsync(string roomKey, string collection, string id,
            string token, JToken node, bool allowRecurringRecreate, string expectedNodeEtag = null)
        {
            var safeCollection = FirebasePaths.Sanitize(collection);
            var safeId = FirebasePaths.Sanitize(id ?? String.Empty);
            var tombstonePath = FirebasePaths.RoomNode(roomKey, "deleted_items/" + safeCollection + "/" + safeId);
            var nodePath = FirebasePaths.RoomItem(roomKey, collection, id);
            var tombstoneRead = await _db.GetWithEtagAsync(tombstonePath, token).ConfigureAwait(false);
            var tombstoneValue = tombstoneRead["value"];
            var hasTombstone = tombstoneValue != null && tombstoneValue.Type != JTokenType.Null &&
                !String.Equals(tombstoneValue.ToString(), "false", StringComparison.OrdinalIgnoreCase);
            JToken previousTombstone = null;
            string tombstoneEtag = tombstoneRead["etag"] == null ? null : tombstoneRead["etag"].ToString();
            if (hasTombstone)
            {
                if (!allowRecurringRecreate) return false;
                if (String.IsNullOrWhiteSpace(tombstoneEtag) ||
                    !await _db.PutIfMatchAsync(tombstonePath, token, JValue.CreateNull(), tombstoneEtag).ConfigureAwait(false))
                    throw new InvalidOperationException("تغير ختم الحذف بالتزامن؛ لم تتم إعادة إنشاء السجل المتكرر.");
                previousTombstone = tombstoneValue.DeepClone();
            }

            string nodeEtag = expectedNodeEtag;
            if (String.IsNullOrWhiteSpace(nodeEtag))
            {
                var nodeRead = await _db.GetWithEtagAsync(nodePath, token).ConfigureAwait(false);
                nodeEtag = nodeRead["etag"] == null ? null : nodeRead["etag"].ToString();
            }
            if (String.IsNullOrWhiteSpace(nodeEtag))
                throw new InvalidOperationException("لم تُرجع Firebase ETag للعقدة؛ أُوقفت الكتابة غير المشروطة منعاً لسباق الحذف أو التعديل.");
            bool saved;
            try
            {
                saved = await _db.PutIfMatchAsync(nodePath, token, node, nodeEtag).ConfigureAwait(false);
            }
            catch
            {
                // Transient network/timeout/5xx failures must retry; never swallow them as a
                // successful recurrence. Restore the prior tombstone conditionally first.
                if (previousTombstone != null) await RestoreTombstoneIfStillAbsentAsync(tombstonePath, token, previousTombstone).ConfigureAwait(false);
                throw;
            }
            if (!saved)
            {
                if (previousTombstone != null) await RestoreTombstoneIfStillAbsentAsync(tombstonePath, token, previousTombstone).ConfigureAwait(false);
                throw new InvalidOperationException("تغيرت العقدة على Firebase أثناء المزامنة؛ أُبقيت العملية في الطابور لإعادة المحاولة.");
            }

            var after = await _db.GetWithEtagAsync(tombstonePath, token).ConfigureAwait(false);
            var afterValue = after["value"];
            if (afterValue != null && afterValue.Type != JTokenType.Null &&
                !String.Equals(afterValue.ToString(), "false", StringComparison.OrdinalIgnoreCase))
            {
                var currentNode = await _db.GetWithEtagAsync(nodePath, token).ConfigureAwait(false);
                var currentNodeEtag = currentNode["etag"] == null ? null : currentNode["etag"].ToString();
                if (!String.IsNullOrWhiteSpace(currentNodeEtag) &&
                    await _db.PutIfMatchAsync(nodePath, token, JValue.CreateNull(), currentNodeEtag).ConfigureAwait(false))
                    return false;
                throw new InvalidOperationException("ظهر tombstone أحدث بعد الكتابة وتعذر التراجع دون المساس بتعديل متزامن أحدث؛ سيبقى tombstone هو المرجع وتُعاد العملية للمراجعة.");
            }
            return true;
        }

        private async Task RestoreTombstoneIfStillAbsentAsync(string tombstonePath, string token, JToken previousTombstone)
        {
            var current = await _db.GetWithEtagAsync(tombstonePath, token).ConfigureAwait(false);
            var value = current["value"];
            if (value != null && value.Type != JTokenType.Null && !String.Equals(value.ToString(), "false", StringComparison.OrdinalIgnoreCase)) return;
            var etag = current["etag"] == null ? null : current["etag"].ToString();
            if (String.IsNullOrWhiteSpace(etag) || !await _db.PutIfMatchAsync(tombstonePath, token, previousTombstone, etag).ConfigureAwait(false))
                throw new InvalidOperationException("تعذر إعادة ختم الحذف بعد تعارض متزامن؛ يلزم مزامنة الغرفة قبل إعادة المحاولة.");
        }

        private static long ParseEpochToken(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return 0L;
            if (token.Type == JTokenType.Integer) return token.Value<long>();
            if (token.Type == JTokenType.Float)
            {
                var d = token.Value<double>();
                return Double.IsNaN(d) || Double.IsInfinity(d) || d <= 0d ? 0L : (long)Math.Floor(d);
            }
            long parsed;
            if (Int64.TryParse(token.ToString().Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) && parsed > 0L)
                return parsed;
            double parsedDouble;
            if (Double.TryParse(token.ToString().Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsedDouble) &&
                !Double.IsNaN(parsedDouble) && !Double.IsInfinity(parsedDouble) && parsedDouble > 0d)
                return (long)Math.Floor(parsedDouble);
            return 0L;
        }

        private async Task<long> GetServerRoomWipeEpochAsync(FirebaseSession session, string token)
        {
            // Both nodes are part of the original Android wipe protocol. Read failures propagate; zero is never guessed on network errors.
            var wipeTask = _db.GetAsync(FirebasePaths.RoomWipeEpoch(session.OwnerRoomKey), token);
            var metaTask = _db.GetAsync(FirebasePaths.MetaWipeEpoch(session.OwnerRoomKey), token);
            await Task.WhenAll(wipeTask, metaTask).ConfigureAwait(false);
            return Math.Max(ParseEpochToken(wipeTask.Result), ParseEpochToken(metaTask.Result));
        }

        private const int MaxOutboxRetries = 5;

        private enum PendingPushResult
        {
            Completed,
            RetryPending,
            RemoteWipeApplied
        }

        private static string[] RemoteWipeLocalCollections()
        {
            return SessionService.WipeCollections()
                .Concat(new[] { "notifications_outbox", "notificationsReadState" })
                .Distinct(StringComparer.Ordinal).ToArray();
        }

        private async Task<PendingPushResult> PushPendingAsync(FirebaseSession session, string token, long serverWipeEpoch, long localKnownEpoch)
        {
            var basePath = FirebasePaths.BaseRoom(session.OwnerRoomKey);
            var completedBatches = 0;
            var pushedSinceEpochCheck = 0;
            var lastEpochCheckUtc = DateTime.UtcNow;
            while (completedBatches < 1000)
            {
                var pending = _local.GetPending(300);
                if (pending.Count == 0) return PendingPushResult.Completed;
                var allUnquarantined = _local.GetAllUnquarantinedPending();
                var batch = allUnquarantined.Select(x => new LocalMutation
                {
                    Collection = x.Collection,
                    Id = x.Id,
                    Operation = x.Operation,
                    RawJson = x.RawJson,
                    EnqueueToCloud = true
                }).ToList();
                var batchRetryableFailure = false;
                for (var idx = 0; idx < pending.Count; idx++)
                {
                    var item = pending[idx];
                var mutation = new LocalMutation
                {
                    Collection = item.Collection,
                    Id = item.Id,
                    Operation = item.Operation,
                    RawJson = item.RawJson,
                    EnqueueToCloud = true
                };
                try
                {
                    if (item.Collection == "store" && item.Operation == "PATCH")
                    {
                        JObject testPatch;
                        try { testPatch = JObject.Parse(item.RawJson ?? "{}"); }
                        catch (Newtonsoft.Json.JsonException ex)
                        {
                            SyncWarning?.Invoke("تم تجاهل عملية PATCH تالفة في طابور المزامنة (" + item.Collection + "/" + item.Id + "): " + ex.Message);
                            _local.RemovePending(item.Seq);
                            continue;
                        }
                        if (!IsOutboxStorePatchAllowed(session, testPatch.ToString(Newtonsoft.Json.Formatting.None)))
                            throw new UnauthorizedAccessException("لا تملك صلاحية مزامنة تحديث إعدادات المحل هذا.");
                    }
                    else
                    {
                        EnsureMutationAllowed(mutation, batch, session, true);
                    }
                    // Re-check at each batch start, every 25 uploads, or every 10 seconds.
                    if (idx == 0 || pushedSinceEpochCheck >= 25 || (DateTime.UtcNow - lastEpochCheckUtc).TotalSeconds >= 10d)
                    {
                        var latestWipeEpoch = await GetServerRoomWipeEpochAsync(session, token).ConfigureAwait(false);
                        pushedSinceEpochCheck = 0;
                        lastEpochCheckUtc = DateTime.UtcNow;
                        if (latestWipeEpoch > serverWipeEpoch)
                        {
                            _local.ClearCollections(RemoteWipeLocalCollections(), latestWipeEpoch);
                            _local.SetMeta("roomWipeEpoch", latestWipeEpoch.ToString());
                            SyncWarning?.Invoke("تم اكتشاف مسح للغرفة السحابية أثناء رفع المزامنة؛ أُوقف الرفع وتم تنظيف النسخة المحلية.");
                            return PendingPushResult.RemoteWipeApplied;
                        }
                    }
                    // Fail closed against V1.3.28+ room wipe epochs: a stale desktop outbox must never repopulate wiped data.
                    var stale = (serverWipeEpoch > 0L && item.RoomWipeEpoch < serverWipeEpoch)
                        || (serverWipeEpoch > 0L && item.RoomWipeEpoch <= 0L && (item.CreatedAt <= 0L || serverWipeEpoch >= item.CreatedAt));
                    if (stale)
                    {
                        _local.RemovePendingAndNodeIfNoNewer(item.Seq, item.Collection, item.Id, serverWipeEpoch);
                        continue;
                    }
                    if (item.Operation == "PATCH")
                    {
                        var allowEntityPatch = item.Collection == "accounts" || item.Collection == "invoices" || item.Collection == "transactions" || item.Collection == "dailyClosings" || item.Collection == "products" || item.Collection == "dailyJournalEntries" || item.Collection == "serviceOrders";
                        if (item.Collection != "store" && item.Collection != "meta" && !allowEntityPatch)
                            throw new InvalidOperationException("PATCH محلي غير مسموح للمجموعة: " + item.Collection);
                        JObject patchObj;
                        try { patchObj = JObject.Parse(item.RawJson ?? "{}"); }
                        catch (Newtonsoft.Json.JsonException ex)
                        {
                            SyncWarning?.Invoke("تم تجاهل عملية PATCH تالفة في طابور المزامنة (" + item.Collection + "/" + item.Id + "): " + ex.Message);
                            _local.RemovePending(item.Seq);
                            continue;
                        }
                        if (allowEntityPatch)
                        {
                            var patchNodePath = FirebasePaths.RoomItem(session.OwnerRoomKey, item.Collection, item.Id);
                            if (session.IsSubUser && !session.IsOwner)
                            {
                                var tombstone = await _db.GetAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "deleted_items/" + item.Collection, item.Id), token).ConfigureAwait(false);
                                if (tombstone != null && tombstone.Type != JTokenType.Null)
                                {
                                    _local.RemovePendingAndNodeIfNoNewer(item.Seq, item.Collection, item.Id, serverWipeEpoch);
                                    continue;
                                }
                                await _db.PatchAsync(patchNodePath, token, patchObj).ConfigureAwait(false);
                            }
                            else
                            {
                                var remoteNode = await _db.GetWithEtagAsync(patchNodePath, token).ConfigureAwait(false);
                                var remoteObject = remoteNode["value"] as JObject;
                                if (remoteObject == null)
                                    throw new InvalidOperationException("تعذر تطبيق PATCH على عقدة غير موجودة أو ليست كائناً؛ ستُعاد المحاولة دون إنشاء سجل بديل.");
                                remoteObject.Merge(patchObj, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace, MergeNullValueHandling = MergeNullValueHandling.Merge });
                                var patchEtag = remoteNode["etag"] == null ? null : remoteNode["etag"].ToString();
                                if (String.IsNullOrWhiteSpace(patchEtag))
                                    throw new InvalidOperationException("لم تُرجع Firebase ETag لعقدة PATCH؛ أُوقف التحديث لمنع الكتابة فوق تعديل متزامن.");
                                var patched = await PutNodeUnlessTombstonedAsync(session.OwnerRoomKey, item.Collection, item.Id, token, remoteObject, false, patchEtag).ConfigureAwait(false);
                                if (!patched)
                                {
                                    _local.RemovePendingAndNodeIfNoNewer(item.Seq, item.Collection, item.Id, serverWipeEpoch);
                                    continue;
                                }
                            }
                        }
                        else
                        {
                            await _db.PatchAsync(basePath + "/" + item.Collection, token, patchObj).ConfigureAwait(false);
                        }
                    }
                    else if (item.Operation == "DELETE")
                    {
                        if (String.Equals(item.Collection, "notifications_outbox", StringComparison.Ordinal))
                        {
                            // database.rules.json has no deleted_items/notifications_outbox rule; delete directly (matches Android 1.3.80).
                            await _db.DeleteAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, item.Collection, item.Id), token).ConfigureAwait(false);
                        }
                        else
                        {
                            var updates = new JObject();
                            updates[FirebasePaths.Sanitize(item.Collection) + "/" + FirebasePaths.Sanitize(item.Id)] = JValue.CreateNull();
                            updates["deleted_items/" + FirebasePaths.Sanitize(item.Collection) + "/" + FirebasePaths.Sanitize(item.Id)] = new JObject { [".sv"] = "timestamp" };
                            // Firebase REST multi-location PATCH is atomic, matching the Android outbox contract.
                            await _db.PatchAsync(basePath, token, updates).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        var cleanId = item.Id ?? String.Empty;
                        var isAutoRecurringRecreate =
                            cleanId.StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal) ||
                            cleanId.StartsWith("TX-PRG-", StringComparison.Ordinal) ||
                            cleanId.StartsWith("TX-DC-", StringComparison.Ordinal);
                        JToken node;
                        try { node = String.IsNullOrWhiteSpace(item.RawJson) ? JValue.CreateNull() : JToken.Parse(item.RawJson); }
                        catch (Newtonsoft.Json.JsonException ex)
                        {
                            SyncWarning?.Invoke("تم تجاهل عملية UPSERT تالفة في طابور المزامنة (" + item.Collection + "/" + item.Id + "): " + ex.Message);
                            _local.RemovePending(item.Seq);
                            continue;
                        }
                        if (item.Collection == "store" || item.Collection == "meta")
                        {
                            var objectNode = node as JObject;
                            if (objectNode != null)
                                await _db.PatchAsync(basePath + "/" + item.Collection, token, objectNode).ConfigureAwait(false);
                            else
                                await _db.PutAsync(basePath + "/" + item.Collection, token, node).ConfigureAwait(false);
                        }
                        else
                        {
                            var written = await PutNodeUnlessTombstonedAsync(session.OwnerRoomKey, item.Collection, cleanId, token, node, isAutoRecurringRecreate).ConfigureAwait(false);
                            if (!written)
                            {
                                _local.RemovePendingAndNodeIfNoNewer(item.Seq, item.Collection, item.Id, serverWipeEpoch);
                                continue;
                            }
                            _local.RemoveLocalTombstone(item.Collection, cleanId);
                        }
                    }
                    _local.RemovePending(item.Seq);
                    pushedSinceEpochCheck++;
                }
                catch (Exception ex)
                {
                    var baseEx = ex.GetBaseException() ?? ex;
                    var msg = baseEx.Message;
                    var httpEx = ex as FirebaseHttpException ?? baseEx as FirebaseHttpException;
                    var isBadRequest = httpEx != null && httpEx.StatusCode == System.Net.HttpStatusCode.BadRequest;
                    var isFatal = ex is UnauthorizedAccessException || IsPermissionDenied(ex) || isBadRequest;
                    if (isFatal)
                    {
                        _local.MovePendingToQuarantine(item, msg);
                        SyncWarning?.Invoke("تم عزل سجل مزامنة مرفوض في الحجر المحلي (" + item.Collection + "/" + item.Id + "): " + msg);
                        continue;
                    }
                    var nextRetry = item.RetryCount + 1;
                    if (nextRetry >= MaxOutboxRetries)
                    {
                        _local.MovePendingToQuarantine(item, msg);
                        SyncWarning?.Invoke("تم عزل سجل مزامنة في الحجر المحلي بعد " + nextRetry + " محاولات فاشلة (" + item.Collection + "/" + item.Id + "): " + msg);
                    }
                    else
                    {
                        _local.RecordPendingFailure(item.Seq, nextRetry, msg);
                        batchRetryableFailure = true;
                        SyncWarning?.Invoke("تعذرت مزامنة (" + item.Collection + "/" + item.Id + ") محاولة " + nextRetry + "/" + MaxOutboxRetries + ": " + msg);
                    }
                }
                    if (batchRetryableFailure) break;
                }
                completedBatches++;
                if (batchRetryableFailure) return PendingPushResult.RetryPending;
            }
            // Do not pull while a batch remains after the safety cap.
            return _local.GetPending(1).Count == 0
                ? PendingPushResult.Completed
                : PendingPushResult.RetryPending;
        }

        private async Task PullCollectionsAsync(FirebaseSession session, string token)
        {
            var coreCollections = new HashSet<string>(new[] {
                "store", "accounts", "products", "warehouses", "invoices", "transactions",
                "stockMovements", "dailyJournalEntries", "dailyClosings"
            }, StringComparer.Ordinal);
            var protocolCollections = new HashSet<string>(new[] { "meta", "roomWipeMeta", "deleted_items" }, StringComparer.Ordinal);
            var optionalCollections = new HashSet<string>(new[] {
                "notifications_outbox", "notificationsReadState", "auditLogs", "dailyRepaymentSchedules", "printingCopyRecordsV31", "serviceOrders"
            }, StringComparer.Ordinal);
            var readable = new HashSet<string>(FirebasePaths.ReadableCollections(session.IsOwner, session.IsSubUser, session.Permissions), StringComparer.Ordinal);
            var collections = new HashSet<string>(readable, StringComparer.Ordinal);
            collections.UnionWith(protocolCollections);
            // These versioned/restricted collections are deliberately best-effort. A PERMISSION_DENIED
            // response for one of them must never suppress the core invoices/accounts/stock/journal pull.
            collections.UnionWith(optionalCollections);
            var basePath = FirebasePaths.BaseRoom(session.OwnerRoomKey);
            foreach (var collection in collections)
            {
                JToken remote;
                var url = (collection == "user_devices" && session.IsSubUser)
                    ? FirebasePaths.RoomUserDevicesForUser(session.OwnerRoomKey, session.Uid)
                    : basePath + "/" + collection;
                try { remote = await _db.GetAsync(url, token).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    var required = (coreCollections.Contains(collection) && readable.Contains(collection)) ||
                        protocolCollections.Contains(collection) ||
                        (collection == "quotations" && readable.Contains("quotations"));
                    if (required)
                        throw new InvalidOperationException("تعذر قراءة المجموعة الأساسية " + collection + " من Firebase: " + ex.GetBaseException().Message, ex);
                    var warning = "تم تجاوز المجموعة الاختيارية/المقيدة " + collection + " دون إيقاف بقية المزامنة: " + ex.GetBaseException().Message;
                    SyncWarning?.Invoke(warning);
                    continue;
                }
                if (collection == "store" || collection == "meta" || collection == "roomWipeMeta" || collection == "deleted_items")
                {
                    var rootRaw = (remote == null || remote.Type == JTokenType.Null) ? "{}" : remote.ToString(Newtonsoft.Json.Formatting.None);
                    _local.ApplyRemoteNodes(collection, new List<KeyValuePair<string, string>> {
                        new KeyValuePair<string, string>("__root__", rootRaw)
                    });
                    continue;
                }
                if (remote == null || remote.Type == JTokenType.Null)
                {
                    if (collection == "notifications_outbox" || collection == "notificationsReadState")
                    {
                        System.Diagnostics.Trace.TraceInformation("Firebase returned empty optional collection " + collection + "; keeping local cache.");
                        continue;
                    }
                    _local.ClearCollectionNodes(collection);
                    continue;
                }
                var obj = remote as JObject;
                if (obj == null)
                    throw new InvalidOperationException("بنية المجموعة السحابية " + collection + " غير صالحة؛ كان المتوقع كائن JSON. أُوقف السحب قبل تغيير النسخة المحلية.");
                var remoteNodes = new List<KeyValuePair<string, string>>();
                foreach (var p in obj.Properties())
                {
                    var incoming = p.Value;
                    if (incoming == null || incoming.Type == JTokenType.Null) continue;
                    if (incoming.Type == JTokenType.String)
                    {
                        var str = (incoming.Value<string>() ?? String.Empty).Trim();
                        if (str.StartsWith("{") || str.StartsWith("["))
                        {
                            try { incoming = JToken.Parse(str); }
                            catch (Exception ex) { throw new InvalidOperationException("تعذر تحليل سجل سحابي في المجموعة " + collection + " والمعرّف " + p.Name + "; أُوقف السحب لمنع حذف النسخة المحلية الصحيحة.", ex); }
                        }
                        else throw new InvalidOperationException("نوع سجل سحابي غير متوقع في المجموعة " + collection + " والمعرّف " + p.Name + "; أُوقف السحب قبل مزامنة حذفية.");
                    }
                    if (collection == "user_devices" && incoming.Type == JTokenType.Boolean)
                    {
                        var isActive = incoming.Value<bool>();
                        incoming = new JObject
                        {
                            ["id"] = p.Name,
                            ["deviceId"] = p.Name,
                            ["firebaseUid"] = session.Uid,
                            ["online"] = isActive,
                            ["active"] = isActive
                        };
                    }
                    else if (collection == "user_devices" && incoming.Type == JTokenType.Integer)
                    {
                        incoming = new JObject
                        {
                            ["id"] = p.Name,
                            ["deviceId"] = p.Name,
                            ["firebaseUid"] = session.Uid,
                            ["online"] = incoming.Value<long>() > 0L,
                            ["active"] = incoming.Value<long>() > 0L,
                            ["lastSeen"] = incoming.Value<long>()
                        };
                    }
                    if (incoming.Type != JTokenType.Object && incoming.Type != JTokenType.Array)
                        throw new InvalidOperationException("بنية سجل سحابي غير صالحة في المجموعة " + collection + " والمعرّف " + p.Name + "; أُوقف السحب لمنع إسقاط سجل محلي.");
                    remoteNodes.Add(new KeyValuePair<string, string>(p.Name, incoming.ToString(Newtonsoft.Json.Formatting.None)));
                }
                _local.ApplyRemoteNodes(collection, remoteNodes, true);
            }
            // Reconcile pulled roomWipeEpoch against local_meta so a remote wipe clears stale cached collections.
            long pulledEpoch = 0L;
            foreach (var epochSource in new[] { Tuple.Create("roomWipeMeta", "wipeEpoch"), Tuple.Create("meta", "roomWipeEpochV15") })
            {
                var rawEpochDoc = _local.GetNode(epochSource.Item1, "__root__");
                if (String.IsNullOrWhiteSpace(rawEpochDoc)) continue;
                try
                {
                    var objEpoch = JToken.Parse(rawEpochDoc) as JObject;
                    if (objEpoch != null)
                        pulledEpoch = Math.Max(pulledEpoch, ParseEpochToken(objEpoch[epochSource.Item2]));
                }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("CloudSyncService epoch parse failed (" + epochSource.Item1 + "): " + ex.Message); }
            }
            long knownEpoch = 0L;
            Int64.TryParse(_local.GetMeta("roomWipeEpoch") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out knownEpoch);
            if (pulledEpoch > knownEpoch)
            {
                _local.ClearCollections(RemoteWipeLocalCollections(), pulledEpoch);
            }
            // Reconcile the source room tombstone map with the local cache so a remotely deleted item is not shown again.
            var deletedRaw = _local.GetNode("deleted_items", "__root__");
            if (!String.IsNullOrWhiteSpace(deletedRaw))
            {
                JObject deleted;
                try { deleted = (JToken.Parse(deletedRaw) as JObject) ?? new JObject(); } catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("CloudSyncService tombstone parse failed: " + ex.Message); deleted = new JObject(); }
                _local.ApplyRemoteTombstones(deleted);
            }
        }

        private async Task CheckRemoteRevocationAsync(FirebaseSession session, string token)
        {
            // Both tombstone records participate in Android's room wipe/deletion protocol.
            // Check them before pushing any queued desktop mutations.
            var tombstone = await _db.GetAsync(FirebasePaths.RoomTombstone(session.OwnerRoomKey), token).ConfigureAwait(false) as JObject;
            if (tombstone != null && IsTrueToken(tombstone["deleted"]))
                throw new UnauthorizedAccessException("تم مسح أو إغلاق الغرفة السحابية من قِبل المالك.");
            var guard = await _db.GetAsync(FirebasePaths.DeletedRoomGuard(session.OwnerRoomKey), token).ConfigureAwait(false) as JObject;
            if (guard != null && IsTrueToken(guard["deleted"]))
                throw new UnauthorizedAccessException("تم حذف هذه الغرفة السحابية؛ تم إيقاف المزامنة لحماية البيانات.");
            var deviceId = _sessions.CurrentDeviceId;
            JObject device = null;
            bool deviceReadDenied = false;
            try { device = await _db.GetAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "devices", deviceId), token).ConfigureAwait(false) as JObject; }
            catch (Exception ex)
            {
                // Match SessionService: a denied shared-device read is indeterminate for a sub-user;
                // a successful read returning no device is a missing registration and fails closed.
                if (session.IsSubUser && IsPermissionDenied(ex)) deviceReadDenied = true;
                else throw;
            }
            if (session.IsSubUser && device == null && !deviceReadDenied)
                throw new UnauthorizedAccessException("الجهاز غير مسجل أو تم إلغاء تفويضه من الغرفة.");
            var deviceUid = device?["firebaseUid"]?.ToString();
            var deviceBelongsToSession = String.IsNullOrWhiteSpace(deviceUid) || String.Equals(deviceUid, session.Uid, StringComparison.Ordinal);
            if (deviceBelongsToSession && device != null && IsTrueToken(device["forceLogout"]))
                throw new UnauthorizedAccessException("تم تسجيل خروج جهاز الكمبيوتر عن بُعد من قبل المالك.");
            JToken kicked = null;
            try { kicked = await _db.GetAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "kicked_devices", deviceId), token).ConfigureAwait(false); }
            catch (Exception ex)
            {
                // A denied kick-node read is indeterminate, not proof of a kick. The individual
                // sub-user authorization record is still checked immediately below.
                if (!(session.IsSubUser && IsPermissionDenied(ex))) throw;
            }
            if (IsKickSnapshotTargetingSession(kicked, session))
                throw new UnauthorizedAccessException("تم إلغاء تفويض جهاز الكمبيوتر من قبل المالك.");
            if (session.IsSubUser)
            {
                JObject user = null;
                try
                {
                    user = await _db.GetAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "users", session.Uid), token).ConfigureAwait(false) as JObject;
                }
                catch (Exception ex)
                {
                    // The user's own authorization node is mandatory. A Firebase access denial
                    // is an explicit inability to authorize this sub-user; network failures are
                    // transient and must not be misreported as account revocation.
                    if (IsPermissionDenied(ex))
                        throw new UnauthorizedAccessException("تعذر التحقق من صلاحية الحساب الفرعي بسبب رفض Firebase الوصول؛ أعد تسجيل الدخول أو راجع صلاحيات الحساب.", ex);
                    throw;
                }
                if (user == null || IsTrueToken(user["isDeleted"]) || IsTrueToken(user["isSuspended"]) || IsFalseToken(user["active"]) || IsTrueToken(user["forceLogout"]) || (user["canAccess"] != null && user["canAccess"].Type != JTokenType.Null && !IsTrueToken(user["canAccess"])))
                    throw new UnauthorizedAccessException("تم إيقاف المستخدم الفرعي أو إلغاء صلاحياته.");
                _sessions.ApplyLiveSubUserState(session, user);
            }
            // تحديث heartbeat مع الاحتفاظ بحقول جهاز الكمبيوتر القائمة.
            if (device != null && deviceBelongsToSession)
            {
                var heartbeat = new JObject { ["online"] = true, ["lastSeen"] = FirebaseRestClient.TrustedServerNowMs() };
                await _db.PatchAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "devices", deviceId), token, heartbeat).ConfigureAwait(false);
            }
        }

        private static bool IsPermissionDenied(Exception error)
        {
            var message = error == null || error.GetBaseException() == null ? String.Empty : error.GetBaseException().Message;
            return message.IndexOf("PERMISSION_DENIED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                message.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsKickSnapshotTargetingSession(JToken kick, FirebaseSession session)
        {
            if (kick == null || kick.Type == JTokenType.Null ||
                (kick.Type == JTokenType.Boolean && !kick.Value<bool>()) || kick.ToString() == "false") return false;
            var item = kick as JObject;
            var targetUid = (string)item?["firebaseUid"];
            if (String.IsNullOrWhiteSpace(targetUid)) targetUid = (string)item?["targetUid"];
            if (!String.IsNullOrWhiteSpace(targetUid))
                return !String.IsNullOrWhiteSpace(session.Uid) && String.Equals(targetUid.Trim(), session.Uid, StringComparison.Ordinal);
            var kickedByUid = (string)item?["kickedByUid"];
            if (session.IsOwner && !session.IsSubUser && !String.IsNullOrWhiteSpace(kickedByUid) &&
                String.Equals(kickedByUid.Trim(), session.Uid, StringComparison.Ordinal)) return false;
            return true;
        }

        public async Task ExportBackupAsync(FirebaseSession session, string path)
        {
            if (session == null) throw new UnauthorizedAccessException("لا توجد جلسة صالحة لتصدير النسخة الاحتياطية.");
            if (String.IsNullOrWhiteSpace(path)) throw new ArgumentException("مسار ملف النسخة الاحتياطية مطلوب.", "path");
            await _syncLock.WaitAsync().ConfigureAwait(false);
            string tempPath = path + ".tmp";
            try
            {
                var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
                if (!String.IsNullOrWhiteSpace(directory)) System.IO.Directory.CreateDirectory(directory);
                var collections = FirebasePaths.ReadableCollections(session.IsOwner, session.IsSubUser, session.Permissions);
                using (var stream = new System.IO.FileStream(tempPath, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None, 65536, System.IO.FileOptions.SequentialScan))
                using (var textWriter = new System.IO.StreamWriter(stream, new System.Text.UTF8Encoding(false), 65536))
                using (var json = new Newtonsoft.Json.JsonTextWriter(textWriter))
                {
                    json.Formatting = Newtonsoft.Json.Formatting.Indented;
                    var extras = ReadBackupExtras();
                    // الوضع المحلي: احتفظ بمعرّف غرفة المحل الأصلية حتى تُقبل النسخة عند ربط الحساب.
                    var sourceRoomKey = (string)extras["__roomKey"];
                    var roomKey = session.IsLocal && !String.IsNullOrWhiteSpace(sourceRoomKey) ? sourceRoomKey : session.OwnerRoomKey;
                    BackupFormat.Write(json, collections, _local.GetCollection, extras,
                        FirebasePaths.ProjectId, roomKey, FirebaseRestClient.TrustedServerNowMs());
                    json.Flush();
                    textWriter.Flush();
                    stream.Flush(true);
                }
                if (System.IO.File.Exists(path)) System.IO.File.Replace(tempPath, path, null);
                else System.IO.File.Move(tempPath, path);
            }
            catch
            {
                try { if (System.IO.File.Exists(tempPath)) System.IO.File.Delete(tempPath); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                throw;
            }
            finally
            {
                _syncLock.Release();
            }
        }

        private JObject ReadBackupExtras()
        {
            var raw = _local.GetMeta(BackupFormat.ExtrasMetaKey);
            if (String.IsNullOrWhiteSpace(raw)) return new JObject();
            using (var json = new Newtonsoft.Json.JsonTextReader(new System.IO.StringReader(raw)) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None })
                return JObject.Load(json);
        }

        /// <summary>
        /// Owner-only, same-project/same-room JSON restore. This is a merge: absent IDs are not deleted.
        /// Existing deleted_items tombstones win so an old backup cannot resurrect deleted records.
        /// Device state and wipe metadata are deliberately not restored.
        /// </summary>
        public int ImportBackup(FirebaseSession session, string path)
        {
            if (session == null) throw new UnauthorizedAccessException("لا توجد جلسة صالحة لاستعادة النسخة الاحتياطية.");
            if (String.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) throw new InvalidOperationException("ملف النسخة الاحتياطية غير موجود.");
            var backupLength = new System.IO.FileInfo(path).Length;
            const long maxBackupBytesForX86 = 60L * 1024L * 1024L;
            if (backupLength <= 0L || backupLength > maxBackupBytesForX86)
                throw new InvalidOperationException("حجم النسخة الاحتياطية يتجاوز الحد الآمن للاستيراد (60MB). قسّم النسخة أو راجع حجم الملف.");
            const int maxBackupRecordsForX86 = 150000;
            var skippedSystem = new HashSet<string>(new[] { "meta", "roomWipeMeta", "deleted_items", "devices", "users", "auditLogs" }, StringComparer.OrdinalIgnoreCase);
            var canonicalMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in FirebasePaths.OwnerCollections)
                if (!skippedSystem.Contains(c)) canonicalMap[c] = c;
            canonicalMap["store"] = "store";
            // المستخدم الفرعي يستعيد الأقسام المسموح له برؤيتها فقط، ولا يغيّر إعدادات المحل بدون صلاحيتها.
            if (session.IsSubUser)
            {
                var allowed = new HashSet<string>(FirebasePaths.ReadableCollections(session.IsOwner, session.IsSubUser, session.Permissions), StringComparer.OrdinalIgnoreCase);
                bool canSettings;
                if (session.Permissions == null || !session.Permissions.TryGetValue("access_settings", out canSettings) || !canSettings) allowed.Remove("store");
                foreach (var key in canonicalMap.Keys.ToList()) if (!allowed.Contains(key)) canonicalMap.Remove(key);
            }

            var tombstoneRaw = _local.GetNode("deleted_items", "__root__");
            JObject tombstones;
            if (String.IsNullOrWhiteSpace(tombstoneRaw)) tombstones = new JObject();
            else
            {
                try
                {
                    tombstones = JToken.Parse(tombstoneRaw) as JObject;
                    if (tombstones == null) throw new InvalidOperationException("بيانات سجل الحذف ليست كائن JSON.");
                }
                catch (Newtonsoft.Json.JsonException ex)
                {
                    throw new InvalidOperationException("تعذر قراءة سجل الحذف المحلي؛ أُوقف استيراد النسخة الاحتياطية لمنع استعادة سجلات محذوفة سابقاً.", ex);
                }
            }

            var changes = new List<LocalMutation>();
            var recordCount = new int[1];
            var projectId = String.Empty;
            var sourceRoom = String.Empty;
            var sawData = false;
            var extras = new JObject();
            var rootSections = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                // Stream one collection and one record at a time. Only the compact RawJson for
                // accepted mutations is retained; a full backup JObject plus a second mutation
                // graph could exceed the 32-bit address space even for modest files.
                using (var file = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read, 65536, System.IO.FileOptions.SequentialScan))
                using (var text = new System.IO.StreamReader(file, System.Text.Encoding.UTF8, true, 65536))
                using (var json = new Newtonsoft.Json.JsonTextReader(text))
                {
                    json.DateParseHandling = Newtonsoft.Json.DateParseHandling.None;
                    json.CloseInput = false;
                    if (!json.Read() || json.TokenType != Newtonsoft.Json.JsonToken.StartObject)
                        throw new InvalidOperationException("ملف النسخة الاحتياطية يجب أن يبدأ بكائن JSON.");
                    while (json.Read())
                    {
                        if (json.TokenType == Newtonsoft.Json.JsonToken.EndObject) break;
                        if (json.TokenType != Newtonsoft.Json.JsonToken.PropertyName)
                            throw new InvalidOperationException("بنية الجذر في النسخة الاحتياطية غير صالحة.");
                        var propertyName = Convert.ToString(json.Value, CultureInfo.InvariantCulture);
                        if (!json.Read()) throw new InvalidOperationException("انتهى ملف النسخة قبل اكتمال الخاصية " + propertyName + ".");
                        if (String.Equals(propertyName, "projectId", StringComparison.Ordinal))
                        {
                            projectId = json.TokenType == Newtonsoft.Json.JsonToken.String ? Convert.ToString(json.Value, CultureInfo.InvariantCulture) : String.Empty;
                            continue;
                        }
                        if (String.Equals(propertyName, "ownerRoomKey", StringComparison.Ordinal))
                        {
                            sourceRoom = json.TokenType == Newtonsoft.Json.JsonToken.String ? Convert.ToString(json.Value, CultureInfo.InvariantCulture) : String.Empty;
                            continue;
                        }
                        rootSections.Add(propertyName);
                        if (BackupFormat.PreservedSections.Contains(propertyName))
                        {
                            extras[propertyName] = JToken.ReadFrom(json);
                            continue;
                        }
                        if (String.Equals(propertyName, "annualClosings", StringComparison.Ordinal))
                        {
                            var annual = JToken.ReadFrom(json) as JArray;
                            if (annual != null && annual.Count > 0 && canonicalMap.ContainsKey("store"))
                                changes.Add(LocalMutation.Patch("store", "__root__", new JObject { ["annualClosings"] = annual }));
                            continue;
                        }
                        if (String.Equals(propertyName, "db", StringComparison.Ordinal) || String.Equals(propertyName, "data", StringComparison.Ordinal))
                        {
                            if (sawData) throw new InvalidOperationException("تحتوي النسخة على أكثر من جذر بيانات؛ أُوقف الاستيراد منعاً لدمج نسخ غير واضحة.");
                            ReadBackupCollections(json, canonicalMap, skippedSystem, tombstones, changes, recordCount, maxBackupRecordsForX86);
                            sawData = true;
                            continue;
                        }
                        string collection;
                        if (canonicalMap.TryGetValue(propertyName, out collection))
                        {
                            ReadBackupCollectionValue(json, collection, tombstones, changes, recordCount, maxBackupRecordsForX86);
                            sawData = true;
                        }
                        else
                        {
                            // Ignore only unsupported/system metadata. The reader skips the
                            // complete subtree without constructing a token graph for it.
                            json.Skip();
                        }
                    }
                    if (json.TokenType != Newtonsoft.Json.JsonToken.EndObject)
                        throw new InvalidOperationException("لم يكتمل كائن JSON الرئيسي في النسخة الاحتياطية.");
                    if (json.Read()) throw new InvalidOperationException("يحتوي ملف النسخة على محتوى زائد بعد كائن JSON الرئيسي.");
                }
            }
            catch (Newtonsoft.Json.JsonReaderException ex) { throw new InvalidOperationException("ملف JSON غير صالح: " + ex.Message, ex); }
            catch (System.IO.IOException ex) { throw new InvalidOperationException("تعذرت قراءة ملف النسخة الاحتياطية: " + ex.Message, ex); }
            catch (UnauthorizedAccessException ex) { throw new InvalidOperationException("لا توجد صلاحية لقراءة ملف النسخة الاحتياطية: " + ex.Message, ex); }

            // نسخة الأندرويد لا تكتب projectId/ownerRoomKey في الجذر؛ تُعرف ببنيتها ويُقرأ معرف الغرفة من داخلها.
            var fromAndroid = String.IsNullOrWhiteSpace(projectId) && extras["meta"] is JObject &&
                rootSections.Contains("store") && rootSections.Contains("accounts");
            if (fromAndroid)
            {
                var storePatch = changes.FirstOrDefault(x => x.Collection == "store" && x.RawJson.IndexOf("cloudRoomId", StringComparison.Ordinal) >= 0);
                var storeRoom = storePatch == null ? null : (string)JObject.Parse(storePatch.RawJson)["cloudRoomId"];
                sourceRoom = BackupFormat.AndroidRoomKey((JObject)extras["meta"], storeRoom);
            }
            else if (!String.Equals((projectId ?? String.Empty).Trim(), FirebasePaths.ProjectId, StringComparison.Ordinal))
                throw new InvalidOperationException("هذه النسخة لا تنتمي إلى مشروع Firebase نفسه أو تفتقد معرف المشروع.");
            // الوضع المحلي قاعدة منفصلة لا تُزامن، فلا خلط فيها بين غرف المحلات.
            if (!session.IsLocal)
            {
                if (String.IsNullOrWhiteSpace(sourceRoom))
                    throw new InvalidOperationException("هذه النسخة تفتقد معرف الغرفة السحابية (ownerRoomKey)؛ تم رفض الاستيراد منعاً لخلط بيانات المحلات.");
                if (!String.Equals(FirebasePaths.NormalizeRoomKey(sourceRoom), FirebasePaths.NormalizeRoomKey(session.OwnerRoomKey), StringComparison.Ordinal))
                    throw new InvalidOperationException("هذه النسخة تخص غرفة سحابية مختلفة؛ تم رفض الاستيراد منعاً لخلط بيانات المحلات.");
            }
            if (!String.IsNullOrWhiteSpace(sourceRoom)) extras["__roomKey"] = sourceRoom;
            if (!sawData) throw new InvalidOperationException("لا توجد مجموعات بيانات صالحة للاستعادة في هذه النسخة.");
            if (changes.Count == 0) throw new InvalidOperationException("لا توجد سجلات صالحة للاستعادة في هذه النسخة.");
            // Parsing and validation happen without holding the global sync semaphore.
            // Serialize only the final SQLite transaction so the UI's Task.Run caller and
            // the network sync loop are not blocked for the entire JSON read/validation pass.
            _syncLock.Wait();
            try
            {
                if (!Object.ReferenceEquals(_activeSession, session))
                    throw new UnauthorizedAccessException("تغيّرت الجلسة أثناء تجهيز النسخة؛ أُوقف الاستيراد قبل كتابة أي بيانات.");
                CommitBatch(changes);
                var kept = ReadBackupExtras();
                foreach (var property in extras.Properties()) kept[property.Name] = property.Value;
                _local.SetMeta(BackupFormat.ExtrasMetaKey, kept.ToString(Newtonsoft.Json.Formatting.None));
                return changes.Count;
            }
            finally { _syncLock.Release(); }
        }
        private static void ReadBackupCollections(Newtonsoft.Json.JsonTextReader json,
            IDictionary<string, string> canonicalMap, ISet<string> skippedSystem, JObject tombstones,
            IList<LocalMutation> changes, int[] recordCount, int maxRecords)
        {
            if (json.TokenType != Newtonsoft.Json.JsonToken.StartObject)
                throw new InvalidOperationException("جذر البيانات في النسخة الاحتياطية ليس كائناً.");
            while (json.Read())
            {
                if (json.TokenType == Newtonsoft.Json.JsonToken.EndObject) return;
                if (json.TokenType != Newtonsoft.Json.JsonToken.PropertyName)
                    throw new InvalidOperationException("اسم مجموعة غير صالح في النسخة الاحتياطية.");
                var name = Convert.ToString(json.Value, CultureInfo.InvariantCulture);
                if (!json.Read()) throw new InvalidOperationException("انتهى ملف النسخة قبل اكتمال المجموعة " + name + ".");
                if (skippedSystem.Contains(name)) { json.Skip(); continue; }
                string collection;
                if (!canonicalMap.TryGetValue(name, out collection)) { json.Skip(); continue; }
                ReadBackupCollectionValue(json, collection, tombstones, changes, recordCount, maxRecords);
            }
            throw new InvalidOperationException("لم يكتمل كائن مجموعات البيانات في النسخة الاحتياطية.");
        }

        private static void ReadBackupCollectionValue(Newtonsoft.Json.JsonTextReader json, string collection,
            JObject tombstones, IList<LocalMutation> changes, int[] recordCount, int maxRecords)
        {
            if (json.TokenType == Newtonsoft.Json.JsonToken.Null) return;
            if (String.Equals(collection, "store", StringComparison.Ordinal))
            {
                var storeNode = JToken.ReadFrom(json) as JObject;
                if (storeNode == null) throw new InvalidOperationException("بنية إعدادات المتجر في النسخة الاحتياطية غير صالحة.");
                var wrappedStore = storeNode["__root__"];
                JObject store = wrappedStore == null || wrappedStore.Type == JTokenType.Null ? storeNode : wrappedStore as JObject;
                if (store == null) throw new InvalidOperationException("جذر إعدادات المتجر في النسخة الاحتياطية ليس كائن JSON.");
                if (store.HasValues) changes.Add(LocalMutation.Patch("store", "__root__", store));
                return;
            }

            var deletedToken = tombstones[collection];
            var deletedIds = deletedToken as JObject;
            if (deletedToken != null && deletedToken.Type != JTokenType.Null && deletedIds == null)
                throw new InvalidOperationException("بنية سجل الحذف للمجموعة " + collection + " غير صالحة؛ أُوقف الاستيراد لمنع استعادة معرف محذوف.");
            var invalidKeyChars = new[] { '.', '#', '$', '[', ']', '/' };
            if (json.TokenType == Newtonsoft.Json.JsonToken.StartArray)
            {
                while (json.Read())
                {
                    if (json.TokenType == Newtonsoft.Json.JsonToken.EndArray) return;
                    var item = JToken.ReadFrom(json) as JObject;
                    AppendBackupRecord(collection, null, item, true, deletedIds, invalidKeyChars, changes, recordCount, maxRecords);
                }
                throw new InvalidOperationException("لم يكتمل مصفوفة المجموعة " + collection + ".");
            }
            if (json.TokenType == Newtonsoft.Json.JsonToken.StartObject)
            {
                while (json.Read())
                {
                    if (json.TokenType == Newtonsoft.Json.JsonToken.EndObject) return;
                    if (json.TokenType != Newtonsoft.Json.JsonToken.PropertyName)
                        throw new InvalidOperationException("مفتاح سجل غير صالح في المجموعة " + collection + ".");
                    var id = Convert.ToString(json.Value, CultureInfo.InvariantCulture);
                    if (!json.Read()) throw new InvalidOperationException("انتهى ملف النسخة قبل اكتمال سجل " + id + ".");
                    var item = JToken.ReadFrom(json) as JObject;
                    AppendBackupRecord(collection, id, item, false, deletedIds, invalidKeyChars, changes, recordCount, maxRecords);
                }
                throw new InvalidOperationException("لم يكتمل كائن المجموعة " + collection + ".");
            }
            throw new InvalidOperationException("بنية المجموعة " + collection + " في النسخة الاحتياطية ليست كائناً أو مصفوفة JSON.");
        }

        private static void AppendBackupRecord(string collection, string key, JObject item, bool fromArray,
            JObject deletedIds, char[] invalidKeyChars, IList<LocalMutation> changes, int[] recordCount, int maxRecords)
        {
            recordCount[0]++;
            if (recordCount[0] > maxRecords)
                throw new InvalidOperationException("تجاوزت النسخة الحد الآمن لعدد السجلات (" + maxRecords.ToString(CultureInfo.InvariantCulture) + ") على بيئة x86؛ قسّم النسخة لتجنب استنزاف الذاكرة.");
            if (item == null)
                throw new InvalidOperationException("تحتوي النسخة الاحتياطية على سجل غير كائني في المجموعة " + collection + ".");
            var id = fromArray ? (item["id"] == null ? String.Empty : item["id"].ToString().Trim()) : (key ?? String.Empty);
            if (String.IsNullOrWhiteSpace(id))
                throw new InvalidOperationException("يوجد سجل بلا معرف في المجموعة " + collection + "؛ أُوقف الاستيراد بدلاً من إسقاطه.");
            if (id.IndexOfAny(invalidKeyChars) >= 0)
                throw new InvalidOperationException("معرف عنصر يحتوي على رموز غير صالحة في Firebase في المجموعة " + collection + ": " + id);
            if (deletedIds != null && deletedIds[id] != null && deletedIds[id].Type != JTokenType.Null && !String.Equals(deletedIds[id].ToString(), "false", StringComparison.OrdinalIgnoreCase)) return;
            if (fromArray)
            {
                item["id"] = id;
            }
            else
            {
                if (item["id"] == null || item["id"].Type == JTokenType.Null || String.IsNullOrWhiteSpace(item["id"].ToString())) item["id"] = id;
                if (!String.Equals(item["id"].ToString(), id, StringComparison.Ordinal))
                    throw new InvalidOperationException("معرف عنصر لا يطابق مفتاحه في المجموعة " + collection + ": " + id);
            }
            if (MoneyMath.B(item, "isDeleted")) return;
            changes.Add(LocalMutation.Upsert(collection, id, item));
        }

        private static long ReadUpdatedAt(JObject o)
        {
            if (o == null) return 0; long v; return Int64.TryParse(o["updatedAt"]?.ToString(), out v) ? v : 0;
        }
    }
}
