using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Infrastructure;

namespace Rashidi.Accountant.Windows.Services
{
    /// <summary>Coordinates local accounting mutations and their Firebase outbox entries.</summary>
    public sealed class AccountingWorkspaceService
    {
        private readonly CloudSyncService _sync;
        public AccountingWorkspaceService(CloudSyncService sync) { _sync = sync ?? throw new ArgumentNullException("sync"); }

        public JObject ReadStore()
        {
            var raw = _sync.GetNode("store", "__root__");
            if (String.IsNullOrWhiteSpace(raw)) return new JObject();
            try { return JObject.Parse(raw); } catch { return new JObject(); }
        }
        public IList<JObject> ReadCollection(string name)
        {
            return _sync.GetCollection(name).Values.Select(x => { try { return JObject.Parse(x); } catch { return null; } }).Where(x => x != null).ToList();
        }
        public InvoicePostingResult SaveInvoice(JObject draft, string editInvoiceId, IEnumerable<JObject> supplementalProducts, string newCategory, string userName)
        {
            var result = InvoicePostingEngine.Build(draft, editInvoiceId,
                ReadCollection("accounts"), ReadCollection("products"), ReadCollection("warehouses"),
                ReadCollection("invoices"), ReadCollection("stockMovements"), ReadStore(), userName, supplementalProducts);
            if (!String.IsNullOrWhiteSpace(newCategory))
            {
                var store = ReadStore(); var cats = store["productCategories"] as JArray ?? new JArray();
                if (!cats.Any(x => String.Equals(x.ToString(), newCategory.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    cats.Add(newCategory.Trim());
                    result.Mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["productCategories"] = cats, ["storeUpdatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }));
                }
            }
            _sync.CommitBatch(result.Mutations);
            return result;
        }
        public void DeleteInvoice(string invoiceId)
        {
            var invoice = ReadCollection("invoices").FirstOrDefault(x => (string)x["id"] == invoiceId);
            if (invoice == null) throw new InvalidOperationException("الفاتورة غير موجودة.");
            var mutations = InvoicePostingEngine.BuildDelete(invoice, ReadCollection("products"), ReadCollection("stockMovements"), ReadCollection("invoices"), ReadStore());
            _sync.CommitBatch(mutations);
        }

        public void SaveAccount(JObject account)
        {
            if (account == null) throw new ArgumentNullException("account");
            var id = account["id"] == null ? "" : account["id"].ToString();
            if (String.IsNullOrWhiteSpace(id) || String.IsNullOrWhiteSpace((string)account["name"])) throw new InvalidOperationException("معرف الحساب واسمه مطلوبان.");
            if (MoneyMath.D(account, "openingBalance") != 0) throw new InvalidOperationException("يجب ترحيل الرصيد الافتتاحي عبر قيد مزدوج منفصل.");
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("accounts", id, account) });
        }

        public void SaveTransaction(JObject transaction)
        {
            if (transaction == null) throw new ArgumentNullException("transaction");
            var lines = transaction["lines"] as JArray;
            if (lines == null || !DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines)) throw new InvalidOperationException("القيد غير متوازن؛ لم يتم حفظه.");
            var id = transaction["id"] == null ? "" : transaction["id"].ToString();
            if (String.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("معرف القيد مطلوب.");
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("transactions", id, transaction) });
        }


        public void AdjustStock(string productId, string warehouseId, double newQty, string reason, bool canManageAccounts, string userName)
        {
            var mutations = StockAdjustmentEngine.Build(productId, warehouseId, newQty, reason,
                ReadCollection("products"), ReadCollection("warehouses"), ReadCollection("accounts"), ReadStore(), canManageAccounts, userName);
            _sync.CommitBatch(mutations);
        }

        public JObject SaveDailyJournalEntry(string id, string name, double amount, string date, string time, string details)
        {
            var existing = String.IsNullOrWhiteSpace(id) ? null : ReadCollection("dailyJournalEntries").FirstOrDefault(x => (string)x["id"] == id);
            var entry = DailyJournalEntryEngine.Build(id, name, amount, date, time, details, existing);
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("dailyJournalEntries", (string)entry["id"], entry) });
            return entry;
        }

        public void SettleDailyJournalEntry(string id)
        {
            var entry = ReadCollection("dailyJournalEntries").FirstOrDefault(x => (string)x["id"] == id);
            if (entry == null) throw new InvalidOperationException("قيد اليومية غير موجود.");
            var updated = DailyJournalEntryEngine.Settle(entry);
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("dailyJournalEntries", id, updated) });
        }

        public void ArchiveDailyJournalEntry(string id)
        {
            var entry = ReadCollection("dailyJournalEntries").FirstOrDefault(x => (string)x["id"] == id);
            if (entry == null) throw new InvalidOperationException("قيد اليومية غير موجود.");
            var updated = DailyJournalEntryEngine.Archive(entry);
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("dailyJournalEntries", id, updated) });
        }

        public void DeleteDailyJournalEntry(string id)
        {
            var entry = ReadCollection("dailyJournalEntries").FirstOrDefault(x => (string)x["id"] == id);
            if (entry == null) throw new InvalidOperationException("قيد اليومية غير موجود.");
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Delete("dailyJournalEntries", id) });
        }


        public void ArchiveDailyClosing(string id)
        {
            var closing = ReadCollection("dailyClosings").FirstOrDefault(x => (string)x["id"] == id && !MoneyMath.B(x, "isDeleted"));
            if (closing == null) throw new InvalidOperationException("الإقفال اليومي غير موجود.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var updated = (JObject)closing.DeepClone(); updated["isArchived"] = true; updated["updatedAt"] = now;
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("dailyClosings", id, updated) };
            var txIds = new HashSet<string>(new[] { (string)closing["settlementTxId"], (string)closing["transferTxId"] }.Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            foreach (var tx in ReadCollection("transactions").Where(x => txIds.Contains((string)x["id"]) || (string)x["dailyClosingId"] == id))
            { var copy = (JObject)tx.DeepClone(); copy["isArchived"] = true; copy["updatedAt"] = now; mutations.Add(LocalMutation.Upsert("transactions", (string)copy["id"], copy)); }
            _sync.CommitBatch(mutations);
        }

        public void DeleteDailyClosing(string id, long nowEpochMillis)
        {
            var closing = ReadCollection("dailyClosings").FirstOrDefault(x => (string)x["id"] == id && !MoneyMath.B(x, "isDeleted"));
            if (closing == null) throw new InvalidOperationException("الإقفال اليومي غير موجود.");
            var store = ReadStore();
            if (!DailyClosingDeletionPolicy.CanHardDelete((string)closing["date"], (string)closing["time"], MoneyMath.B(store, "allowDeleteDailyClosingAfter24Hours"), nowEpochMillis))
                throw new InvalidOperationException("لا يمكن حذف هذا الإقفال نهائياً بعد مرور أكثر من 24 ساعة. فعّل السماح بحذف الإغلاقات القديمة من إعدادات الإقفال اليومي.");
            var txIds = new HashSet<string>(new[] { (string)closing["settlementTxId"], (string)closing["transferTxId"] }.Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var mutations = new List<LocalMutation> { LocalMutation.Delete("dailyClosings", id) };
            foreach (var tx in ReadCollection("transactions").Where(x => txIds.Contains((string)x["id"]) || (string)x["dailyClosingId"] == id)) mutations.Add(LocalMutation.Delete("transactions", (string)tx["id"]));
            var deletedIds = store["deletedClosingIdsV37"] as JArray ?? new JArray();
            if (!deletedIds.Any(x => x.ToString() == id)) deletedIds.Add(id);
            mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["deletedClosingIdsV37"] = deletedIds, ["storeUpdatedAt"] = nowEpochMillis }));
            _sync.CommitBatch(mutations);
        }

        public void SaveQuotation(JObject quotation)
        {
            if (quotation == null) throw new ArgumentNullException("quotation");
            var items = quotation["items"] as JArray;
            if (items == null || items.Count == 0) throw new InvalidOperationException("أضف بنداً واحداً على الأقل لعرض السعر.");
            var id = quotation["id"] == null ? "QUO-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) : quotation["id"].ToString();
            quotation["id"] = id; quotation["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("quotations", id, quotation) });
        }
    }
}
