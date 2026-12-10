using System;
using System.Collections.Generic;
using System.Globalization;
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

        /// <summary>Seeds a new room and repairs missing invoice-critical defaults in partially initialized rooms.</summary>
        public bool EnsureDefaultStructures()
        {
            var accounts = ReadCollection("accounts");
            var warehouses = ReadCollection("warehouses");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var mutations = new List<LocalMutation>();

            // A genuinely new room gets the complete Android-compatible chart of accounts.
            if (accounts.Count != 0 || warehouses.Count != 0)
            {
                // In a partially initialized/older room, repair only the three structural pickers
                // needed to create an invoice. Never overwrite or resurrect an existing deleted ID.
                var activeCash = accounts.FirstOrDefault(a => (string)a["category"] == "cashbox" && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"));
                if (activeCash == null)
                {
                    var id = accounts.Any(a => (string)a["id"] == "ACC-CASH-MAIN") ? "ACC-CASH-WIN-" + now.ToString(CultureInfo.InvariantCulture) : "ACC-CASH-MAIN";
                    var cash = CreateDefaultAccount(id, "1101", "الصندوق الرئيسي", "cashbox", "debit", "صندوق الكاشير الرئيسي للمحل", "", now);
                    mutations.Add(LocalMutation.Upsert("accounts", id, cash)); activeCash = cash;
                }
                var activeCustomer = accounts.FirstOrDefault(a => (string)a["category"] == "customer" && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"));
                if (activeCustomer == null)
                {
                    var id = accounts.Any(a => (string)a["id"] == "ACC-CUST-CASH") ? "ACC-CUST-CASH-WIN-" + now.ToString(CultureInfo.InvariantCulture) : "ACC-CUST-CASH";
                    var customer = CreateDefaultAccount(id, "1200", "عميل نقدي عام", "customer", "debit", "للبيع النقدي السريع", "", now);
                    customer["phone"] = "-";
                    mutations.Add(LocalMutation.Upsert("accounts", id, customer)); activeCustomer = customer;
                }
                var activeWarehouse = warehouses.FirstOrDefault(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived"));
                if (activeWarehouse == null)
                {
                    var id = warehouses.Any(w => (string)w["id"] == "WH-MAIN") ? "WH-MAIN-WIN-" + now.ToString(CultureInfo.InvariantCulture) : "WH-MAIN";
                    var defaultWarehouse = new JObject { ["id"] = id, ["name"] = "المخزن الرئيسي (المعرض)", ["location"] = "الفرع الرئيسي - الشارع العام", ["isDefault"] = true, ["isDeleted"] = false, ["updatedAt"] = now };
                    mutations.Add(LocalMutation.Upsert("warehouses", id, defaultWarehouse)); activeWarehouse = defaultWarehouse;
                }
                var store = ReadStore();
                var cashId = (string)activeCash["id"] ?? "ACC-CASH-MAIN";
                var warehouseId = (string)activeWarehouse["id"] ?? "WH-MAIN";
                if ((string)store["defaultCashboxId"] != cashId || (string)store["defaultWarehouseId"] != warehouseId)
                    mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["defaultCashboxId"] = cashId, ["defaultWarehouseId"] = warehouseId, ["storeUpdatedAt"] = now }));
                if (mutations.Count == 0) return false;
                _sync.CommitBatch(mutations);
                return true;
            }
            var defaults = new[]
            {
                new[] { "ACC-CASH-MAIN", "1101", "الصندوق الرئيسي", "cashbox", "debit", "صندوق الكاشير الرئيسي للمحل", "" },
                new[] { "ACC-CUST-CASH", "1200", "عميل نقدي عام", "customer", "debit", "للبيع النقدي السريع", "" },
                new[] { "ACC-ASSET-INV", "1301", "مخزون البضاعة المتاحة للبيع", "inventory", "debit", "يتحدث تلقائياً مع حركة المخزون", "" },
                new[] { "ACC-LIAB-TAX", "2201", "حساب الضرائب المستحقة", "liability", "credit", "ضريبة المبيعات والمشتريات", "" },
                new[] { "ACC-CAP-MAIN", "3101", "رأس المال الأساسي", "capital", "credit", "رأس المال الافتتاحي والإضافات", "" },
                new[] { "ACC-CAP-ADD", "3102", "إضافات واستثمارات رأس المال", "capital", "credit", "تمويلات إضافية للمشروع", "" },
                new[] { "ACC-CAP-DRAW", "3103", "سحوبات المالك الشخصية", "drawings", "debit", "سحوبات شخصية لا تحتسب كمصروف تشغيلي", "" },
                new[] { "ACC-CAP-RETAINED", "3104", "الأرباح المحتجزة والأرصدة الافتتاحية", "capital", "credit", "الحساب المقابل للأرصدة الافتتاحية", "" },
                new[] { "ACC-CAP-DAILY-CLOSING", "3105", "حساب تسوية الإغلاق اليومي", "capital", "credit", "الحساب المقابل لقيود تسوية الإغلاق اليومي", "" },
                new[] { "ACC-REV-SALES", "4101", "إيرادات المبيعات", "revenue", "credit", "إجمالي مبيعات البضائع", "" },
                new[] { "ACC-REV-RET", "4102", "مرتجعات ومسموحات المبيعات", "revenue_contra", "debit", "مردودات المبيعات", "" },
                new[] { "ACC-REV-DISC", "4103", "خصم مسموح به للمبيعات", "revenue_contra", "debit", "الخصومات الممنوحة للعملاء", "" },
                new[] { "ACC-REV-OTHER", "4104", "إيرادات أخرى ومكاسب", "revenue", "credit", "إيرادات خدمات وبرمجة وطباعة وشحن", "" },
                new[] { "ACC-COST-COGS", "5101", "تكلفة البضاعة المباعة (COGS)", "cogs", "debit", "تكلفة الشراء للمنتجات المباعة", "" },
                new[] { "ACC-EXP-DAILY", "5200", "مصروفات يومية", "daily_expense", "debit", "مصروفات المحل اليومية المباشرة", "يومية" },
                new[] { "ACC-EXP-RENT", "5201", "مصروف الإيجار", "expense", "debit", "إيجار المعرض والمخزن", "إيجار" },
                new[] { "ACC-EXP-ELEC", "5202", "مصروف الكهرباء والطاقة", "expense", "debit", "فواتير الكهرباء", "كهرباء" },
                new[] { "ACC-EXP-NET", "5204", "مصروف الإنترنت والاتصالات", "expense", "debit", "اشتراكات الإنترنت", "إنترنت" },
                new[] { "ACC-EXP-SAL", "5205", "مصروف الرواتب والأجور", "expense", "debit", "رواتب العاملين", "رواتب" },
                new[] { "ACC-EXP-TRANS", "5206", "مصروف النقل والشحن", "expense", "debit", "نقل البضائع", "نقل" },
                new[] { "ACC-EXP-INVADJ", "5210", "فروق وتسويات الجرد والتلف", "expense", "debit", "عجز أو تلف المخزون", "مصاريف أخرى" },
                new[] { "ACC-EXP-GEN", "5211", "مصاريف أخرى متنوعة", "expense", "debit", "ضيافة ونثريات", "مصاريف أخرى" }
            };
            foreach (var item in defaults)
            {
                var account = CreateDefaultAccount(item[0], item[1], item[2], item[3], item[4], item[5], item[6], now);
                if (item[0] == "ACC-CUST-CASH") account["phone"] = "-";
                mutations.Add(LocalMutation.Upsert("accounts", item[0], account));
            }
            var warehouse = new JObject { ["id"] = "WH-MAIN", ["name"] = "المخزن الرئيسي (المعرض)", ["location"] = "الفرع الرئيسي - الشارع العام", ["isDefault"] = true, ["isDeleted"] = false, ["updatedAt"] = 0L };
            mutations.Add(LocalMutation.Upsert("warehouses", "WH-MAIN", warehouse));
            mutations.Add(LocalMutation.Patch("store", "__root__", new JObject
            {
                ["defaultCashboxId"] = "ACC-CASH-MAIN", ["defaultWarehouseId"] = "WH-MAIN",
                ["storeUpdatedAt"] = now
            }));
            _sync.CommitBatch(mutations);
            return true;
        }

        private static JObject CreateDefaultAccount(string id, string code, string name, string category, string nature, string notes, string expType, long now)
        {
            return new JObject
            {
                ["id"] = id, ["code"] = code, ["name"] = name, ["category"] = category,
                ["nature"] = nature, ["notes"] = notes, ["phone"] = "", ["expType"] = expType,
                ["openingBalance"] = 0d, ["creditLimit"] = 0d, ["dueDays"] = 30,
                ["active"] = true, ["isArchived"] = false, ["isDeleted"] = false,
                ["createdAt"] = now, ["updatedAt"] = 0L
            };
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
            var existing = ReadCollection("accounts").FirstOrDefault(x => (string)x["id"] == id);
            if (existing == null && MoneyMath.D(account, "openingBalance") != 0)
                throw new InvalidOperationException("يجب ترحيل الرصيد الافتتاحي للحساب الجديد عبر قيد مزدوج منفصل.");
            if (existing != null && Math.Abs(MoneyMath.D(account, "openingBalance") - MoneyMath.D(existing, "openingBalance")) > 0.000001d)
                throw new InvalidOperationException("لا تعدّل الرصيد الافتتاحي التاريخي يدوياً؛ استخدم قيداً مزدوجاً متوازناً.");
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("accounts", id, account) });
        }

        /// <summary>Saves an account and its balanced opening transaction atomically.</summary>
        public void SaveAccountWithOpeningTransaction(JObject account, JObject openingTransaction)
        {
            if (account == null) throw new ArgumentNullException("account");
            var id = account["id"] == null ? "" : account["id"].ToString();
            if (String.IsNullOrWhiteSpace(id) || String.IsNullOrWhiteSpace((string)account["name"])) throw new InvalidOperationException("معرف الحساب واسمه مطلوبان.");
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("accounts", id, account) };
            if (openingTransaction != null)
            {
                var txId = openingTransaction["id"] == null ? "" : openingTransaction["id"].ToString();
                var lines = openingTransaction["lines"] as JArray;
                if (String.IsNullOrWhiteSpace(txId) || !DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines))
                    throw new InvalidOperationException("قيد الرصيد الافتتاحي غير مكتمل أو غير متوازن.");
                mutations.Add(LocalMutation.Upsert("transactions", txId, openingTransaction));
            }
            _sync.CommitBatch(mutations);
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
