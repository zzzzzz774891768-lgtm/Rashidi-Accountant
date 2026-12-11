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

        private void EnsureMutationDateAllowed(string date, string operation)
        {
            var store = ReadStore();
            var boundary = (string)store["closedUpToDate"] ?? String.Empty;
            if (AnnualClosingEngine.IsMutationDateLocked(date, boundary))
                throw new InvalidOperationException("الفترة حتى " + boundary + " مغلقة سنوياً؛ لا يمكن " + (operation ?? "تعديل البيانات") + " بتاريخ " + date + ". راجع الأرشيف السنوي.");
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

        public void SaveCustomAccountCategory(JObject category)
        {
            if (category == null) throw new ArgumentNullException("category");
            var id = (string)category["id"] ?? String.Empty;
            var name = ((string)category["name"] ?? String.Empty).Trim();
            var nature = (string)category["nature"] ?? "debit";
            if (String.IsNullOrWhiteSpace(id) || String.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("معرف التصنيف واسمه مطلوبان.");
            if (nature != "debit" && nature != "credit") throw new InvalidOperationException("طبيعة الرصيد يجب أن تكون مديناً أو دائناً.");
            var store = ReadStore();
            var categories = store["customAccountCategories"] as JArray ?? new JArray();
            if (categories.OfType<JObject>().Any(x => (string)x["id"] != id && String.Equals((string)x["name"], name, StringComparison.OrdinalIgnoreCase) && !MoneyMath.B(x, "isArchived")))
                throw new InvalidOperationException("يوجد تصنيف مخصص بالاسم نفسه.");
            var updated = new JArray(); bool replaced = false;
            foreach (var item in categories)
            {
                var obj = item as JObject;
                if (obj != null && String.Equals((string)obj["id"], id, StringComparison.Ordinal)) { updated.Add(category); replaced = true; }
                else updated.Add(item.DeepClone());
            }
            if (!replaced) updated.Add(category);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            category["name"] = name; category["updatedAt"] = now; category["isArchived"] = false;
            _sync.QueueStorePatch(new JObject { ["customAccountCategories"] = updated, ["storeUpdatedAt"] = now });
        }

        public void SetCustomAccountCategoryArchived(string categoryId, bool archived)
        {
            if (String.IsNullOrWhiteSpace(categoryId)) throw new ArgumentException("معرف التصنيف مطلوب.", "categoryId");
            var store = ReadStore(); var categories = store["customAccountCategories"] as JArray ?? new JArray();
            var target = categories.OfType<JObject>().FirstOrDefault(x => (string)x["id"] == categoryId);
            if (target == null) throw new InvalidOperationException("التصنيف المخصص غير موجود.");
            target["isArchived"] = archived; target["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sync.QueueStorePatch(new JObject { ["customAccountCategories"] = categories, ["storeUpdatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        }

        public void DeleteCustomAccountCategory(string categoryId)
        {
            if (String.IsNullOrWhiteSpace(categoryId)) throw new ArgumentException("معرف التصنيف مطلوب.", "categoryId");
            var store = ReadStore(); var categories = store["customAccountCategories"] as JArray ?? new JArray();
            var target = categories.OfType<JObject>().FirstOrDefault(x => (string)x["id"] == categoryId);
            if (target == null) throw new InvalidOperationException("التصنيف المخصص غير موجود.");
            var fallback = String.Equals((string)target["nature"], "credit", StringComparison.OrdinalIgnoreCase) ? "supplier" : "customer";
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var mutations = new List<LocalMutation>();
            foreach (var account in ReadCollection("accounts").Where(x => (string)x["category"] == categoryId && !MoneyMath.B(x, "isDeleted")))
            {
                account["category"] = fallback; account["nature"] = fallback == "supplier" ? "credit" : "debit"; account["updatedAt"] = now;
                mutations.Add(LocalMutation.Upsert("accounts", (string)account["id"], account));
            }
            var deletedIds = categories.Where(x => (string)x["id"] != categoryId).Select(x => x.DeepClone()).ToList();
            var deletedList = new JArray(deletedIds);
            var tombstones = store["deletedCustomAccountCategoryIdsV58"] as JArray ?? new JArray();
            if (!tombstones.Any(x => String.Equals(x.ToString(), categoryId, StringComparison.Ordinal))) tombstones.Add(categoryId);
            mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["customAccountCategories"] = deletedList, ["deletedCustomAccountCategoryIdsV58"] = tombstones, ["storeUpdatedAt"] = now }));
            _sync.CommitBatch(mutations);
        }

        public InvoicePostingResult SaveInvoice(JObject draft, string editInvoiceId, IEnumerable<JObject> supplementalProducts, string newCategory, string userName)
        {
            if (draft == null) throw new ArgumentNullException("draft");
            EnsureMutationDateAllowed((string)draft["date"] ?? String.Empty, "حفظ الفاتورة");
            if (!String.IsNullOrWhiteSpace(editInvoiceId))
            {
                var original = ReadCollection("invoices").FirstOrDefault(x => (string)x["id"] == editInvoiceId);
                if (original != null) EnsureMutationDateAllowed((string)original["date"] ?? String.Empty, "تعديل الفاتورة");
            }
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
            EnsureMutationDateAllowed((string)invoice["date"] ?? String.Empty, "حذف الفاتورة");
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
            var existingAccount = ReadCollection("accounts").FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (existingAccount != null) throw new InvalidOperationException("الحساب موجود مسبقاً؛ استخدم حفظ التعديلات بدلاً من إنشاء حساب جديد.");
            if (Math.Abs(MoneyMath.D(account, "openingBalance")) > 0.000001d)
                throw new InvalidOperationException("لا تحفظ الرصيد الافتتاحي في حقل الحساب مباشرة؛ يجب ترحيله بقيد مزدوج متوازن.");
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("accounts", id, account) };
            if (openingTransaction != null)
            {
                var txId = openingTransaction["id"] == null ? "" : openingTransaction["id"].ToString();
                var lines = openingTransaction["lines"] as JArray;
                var openingType = (string)openingTransaction["type"] ?? String.Empty;
                var partyId = (string)openingTransaction["partyId"] ?? String.Empty;
                var accountLine = lines == null ? null : lines.OfType<JObject>().FirstOrDefault(x => String.Equals((string)x["accountId"], id, StringComparison.Ordinal));
                var counterpartLines = lines == null ? new List<JObject>() : lines.OfType<JObject>().Where(x => !String.Equals((string)x["accountId"], id, StringComparison.Ordinal)).ToList();
                if (String.IsNullOrWhiteSpace(txId) || (openingType != "opening" && openingType != "opening_balance") ||
                    !String.Equals(partyId, id, StringComparison.Ordinal) || accountLine == null || counterpartLines.Count == 0 ||
                    !DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines))
                    throw new InvalidOperationException("قيد الرصيد الافتتاحي يجب أن يكون من نوع opening، مرتبطاً بالحساب الجديد، وله طرف مقابل مختلف ومتوازن.");
                var allAccounts = ReadCollection("accounts");
                foreach (var counterpart in counterpartLines)
                {
                    var counterpartId = (string)counterpart["accountId"] ?? String.Empty;
                    if (String.IsNullOrWhiteSpace(counterpartId) || String.Equals(counterpartId, id, StringComparison.Ordinal) ||
                        !allAccounts.Any(x => String.Equals((string)x["id"], counterpartId, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && (x["active"] == null || MoneyMath.B(x, "active"))))
                        throw new InvalidOperationException("الحساب المقابل للرصيد الافتتاحي غير موجود أو غير نشط.");
                }
                openingTransaction["isOpeningBalanceEntry"] = true;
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
            EnsureMutationDateAllowed((string)transaction["date"] ?? String.Empty, "حفظ القيد");
            var existing = ReadCollection("transactions").FirstOrDefault(t => String.Equals((string)t["id"], id, StringComparison.Ordinal) && !MoneyMath.B(t, "isDeleted"));
            if (existing != null) EnsureMutationDateAllowed((string)existing["date"] ?? String.Empty, "تعديل القيد");
            if (existing != null && !String.IsNullOrWhiteSpace((string)existing["invoiceId"]))
                throw new InvalidOperationException("لا يمكن تحرير قيد فاتورة مباشرة؛ افتح الفاتورة لتعديلها مع المخزون والأرصدة.");
            if (existing != null && !String.IsNullOrWhiteSpace((string)existing["dailyClosingId"]))
                throw new InvalidOperationException("قيد إغلاق اليومية محمي؛ افتح محضر الإغلاق لمراجعته.");
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("transactions", id, transaction) });
        }


        public void AdjustStock(string productId, string warehouseId, double newQty, string reason, bool canManageAccounts, string userName)
        {
            EnsureMutationDateAllowed(DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "تسوية المخزون");
            var mutations = StockAdjustmentEngine.Build(productId, warehouseId, newQty, reason,
                ReadCollection("products"), ReadCollection("warehouses"), ReadCollection("accounts"), ReadStore(), canManageAccounts, userName);
            _sync.CommitBatch(mutations);
        }

        public JObject SaveDailyJournalEntry(string id, string name, double amount, string date, string time, string details)
        {
            EnsureMutationDateAllowed(date, "حفظ قيد اليومية");
            var existing = String.IsNullOrWhiteSpace(id) ? null : ReadCollection("dailyJournalEntries").FirstOrDefault(x => (string)x["id"] == id);
            if (existing != null) EnsureMutationDateAllowed((string)existing["date"] ?? String.Empty, "تعديل قيد اليومية");
            var entry = DailyJournalEntryEngine.Build(id, name, amount, date, time, details, existing);
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("dailyJournalEntries", (string)entry["id"], entry) });
            return entry;
        }

        public void SettleDailyJournalEntry(string id)
        {
            var entry = ReadCollection("dailyJournalEntries").FirstOrDefault(x => (string)x["id"] == id);
            if (entry == null) throw new InvalidOperationException("قيد اليومية غير موجود.");
            EnsureMutationDateAllowed((string)entry["date"] ?? String.Empty, "تسديد قيد اليومية");
            var updated = DailyJournalEntryEngine.Settle(entry);
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("dailyJournalEntries", id, updated) });
        }

        public void ArchiveDailyJournalEntry(string id)
        {
            var entry = ReadCollection("dailyJournalEntries").FirstOrDefault(x => (string)x["id"] == id);
            if (entry == null) throw new InvalidOperationException("قيد اليومية غير موجود.");
            EnsureMutationDateAllowed((string)entry["date"] ?? String.Empty, "أرشفة قيد اليومية");
            var updated = DailyJournalEntryEngine.Archive(entry);
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("dailyJournalEntries", id, updated) });
        }

        public void DeleteDailyJournalEntry(string id)
        {
            var entry = ReadCollection("dailyJournalEntries").FirstOrDefault(x => (string)x["id"] == id);
            if (entry == null) throw new InvalidOperationException("قيد اليومية غير موجود.");
            EnsureMutationDateAllowed((string)entry["date"] ?? String.Empty, "حذف قيد اليومية");
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Delete("dailyJournalEntries", id) });
        }


        public JObject PreviewDailyCashClosing(string date)
        {
            var normalizedDate = ServiceDailyInvoiceEngine.NormalizeDate(date);
            DateTime parsed;
            if (!DateTime.TryParseExact(normalizedDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed) || parsed.Date > DateTime.Today)
                throw new InvalidOperationException("تاريخ الإغلاق غير صحيح أو يقع في المستقبل.");
            var accounts = ReadCollection("accounts").Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active"))).ToList();
            var store = ReadStore();
            var preferredCashId = (string)store["defaultCashboxId"] ?? String.Empty;
            var cash = accounts.FirstOrDefault(a => String.Equals((string)a["id"], preferredCashId, StringComparison.Ordinal) && (string)a["category"] == "cashbox")
                ?? accounts.FirstOrDefault(a => (string)a["category"] == "cashbox");
            if (cash == null) throw new InvalidOperationException("لا يوجد صندوق نقدي نشط لإجراء الإغلاق اليومي.");
            var transactions = ReadCollection("transactions").Where(t => !MoneyMath.B(t, "isDeleted") && !MoneyMath.B(t, "isArchived") && String.IsNullOrWhiteSpace((string)t["annualClosingId"]) && String.CompareOrdinal(ServiceDailyInvoiceEngine.NormalizeDate((string)t["date"]), normalizedDate) <= 0).ToList();
            var balances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, transactions);
            var cashId = (string)cash["id"] ?? String.Empty;
            double book;
            if (!balances.TryGetValue(cashId, out book)) book = MoneyMath.D(cash, "openingBalance");
            var accountMap = accounts.ToDictionary(a => (string)a["id"] ?? String.Empty, a => a, StringComparer.Ordinal);
            var dayTransactions = transactions.Where(t => ServiceDailyInvoiceEngine.NormalizeDate((string)t["date"]) == normalizedDate).ToList();
            var receipts = 0d; var payments = 0d;
            foreach (var tx in dayTransactions)
            {
                var lines = tx["lines"] as JArray ?? new JArray();
                var invertedParty = DoubleEntryAndBalanceEngine.IsInvertedDebitPartyTransaction(tx, accountMap);
                foreach (var line in lines.OfType<JObject>().Where(line => String.Equals((string)line["accountId"], cashId, StringComparison.Ordinal)))
                {
                    var delta = DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(cash, tx, MoneyMath.D(line, "debit"), MoneyMath.D(line, "credit"), invertedParty);
                    if (delta >= 0) receipts += delta; else payments += Math.Abs(delta);
                }
            }
            var alreadyClosed = ReadCollection("dailyClosings").Any(x => !MoneyMath.B(x, "isDeleted") && ServiceDailyInvoiceEngine.NormalizeDate((string)x["date"]) == normalizedDate);
            return new JObject { ["date"] = normalizedDate, ["cashboxId"] = cashId, ["cashboxName"] = (string)cash["name"] ?? "الصندوق النقدي", ["bookBalance"] = MoneyMath.Round((decimal)book), ["actualBalance"] = MoneyMath.Round((decimal)book), ["difference"] = 0d, ["totalReceipts"] = MoneyMath.Round((decimal)receipts), ["totalPayments"] = MoneyMath.Round((decimal)payments), ["alreadyClosed"] = alreadyClosed };
        }

        public JObject CloseDailyCashbox(string date, double actualBalance, string notes, string userName)
        {
            var preview = PreviewDailyCashClosing(date);
            if (MoneyMath.B(preview, "alreadyClosed")) throw new InvalidOperationException("تم إغلاق هذا اليوم مسبقاً.");
            EnsureMutationDateAllowed((string)preview["date"], "إغلاق اليومية");
            if (Double.IsNaN(actualBalance) || Double.IsInfinity(actualBalance) || actualBalance < 0d) throw new InvalidOperationException("الجرد الفعلي للصندوق يجب أن يكون صفراً أو مبلغاً موجباً.");
            var expected = MoneyMath.D(preview, "bookBalance");
            var difference = (double)MoneyMath.Round((decimal)(actualBalance - expected));
            var store = ReadStore();
            var allowDifference = store["allowDailyClosingDifference"] == null || MoneyMath.B(store, "allowDailyClosingDifference");
            if (Math.Abs(difference) > 0.005d && !allowDifference) throw new InvalidOperationException("يوجد فرق بين الرصيد الدفتري والجرد الفعلي. فعّل السماح بالإغلاق مع وجود فرق بعد المراجعة.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var closeId = "DCL-" + (string)preview["date"];
            var cashId = (string)preview["cashboxId"];
            var closingAccount = ReadCollection("accounts").FirstOrDefault(a => (string)a["id"] == "ACC-CAP-DAILY-CLOSING" && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"));
            var mutations = new List<LocalMutation>();
            string transactionId = null;
            if (Math.Abs(difference) > 0.005d && (store["autoPostDailyClosingDifference"] == null || MoneyMath.B(store, "autoPostDailyClosingDifference")))
            {
                if (closingAccount == null) throw new InvalidOperationException("حساب تسوية الإغلاق اليومي 3105 غير موجود أو غير نشط؛ لم يتم حفظ الإغلاق.");
                transactionId = "TX-" + closeId;
                var amount = Math.Abs(difference);
                var lines = difference > 0d
                    ? new JArray(new JObject { ["accountId"] = cashId, ["debit"] = amount, ["credit"] = 0d, ["memo"] = "زيادة فعلية في الصندوق" }, new JObject { ["accountId"] = "ACC-CAP-DAILY-CLOSING", ["debit"] = 0d, ["credit"] = amount, ["memo"] = "مقابل زيادة الصندوق" })
                    : new JArray(new JObject { ["accountId"] = "ACC-CAP-DAILY-CLOSING", ["debit"] = amount, ["credit"] = 0d, ["memo"] = "عجز الصندوق" }, new JObject { ["accountId"] = cashId, ["debit"] = 0d, ["credit"] = amount, ["memo"] = "مقابل عجز الصندوق" });
                if (!DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines)) throw new InvalidOperationException("تعذر إنشاء قيد تسوية يومي متوازن.");
                var tx = new JObject { ["id"] = transactionId, ["date"] = preview["date"], ["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), ["timestamp"] = now, ["type"] = "daily_closing", ["typeLabel"] = "تسوية إغلاق اليومية", ["amount"] = amount, ["description"] = "تسوية إغلاق اليومية " + preview["date"] + " • " + (notes ?? String.Empty), ["user"] = userName ?? String.Empty, ["createdBy"] = userName ?? String.Empty, ["docRef"] = closeId, ["dailyClosingId"] = closeId, ["lines"] = lines, ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now };
                mutations.Add(LocalMutation.Upsert("transactions", transactionId, tx));
            }
            var close = new JObject { ["id"] = closeId, ["date"] = preview["date"], ["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), ["cashboxId"] = cashId, ["cashboxName"] = preview["cashboxName"], ["systemCashBalance"] = expected, ["bookBalance"] = expected, ["actualCashBalance"] = MoneyMath.Round((decimal)actualBalance), ["actualCashCounted"] = MoneyMath.Round((decimal)actualBalance), ["expectedCashInDrawer"] = expected, ["difference"] = difference, ["differenceAmount"] = Math.Max(0d, difference), ["extraBalance"] = 0d, ["totalReceipts"] = preview["totalReceipts"], ["totalPayments"] = preview["totalPayments"], ["notes"] = (notes ?? String.Empty).Trim(), ["settlementTxId"] = transactionId, ["createdBy"] = userName ?? String.Empty, ["closedAt"] = now, ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now };
            mutations.Add(LocalMutation.Upsert("dailyClosings", closeId, close));
            _sync.CommitBatch(mutations);
            return close;
        }

        public void ArchiveDailyClosing(string id)
        {
            var closing = ReadCollection("dailyClosings").FirstOrDefault(x => (string)x["id"] == id && !MoneyMath.B(x, "isDeleted"));
            if (closing == null) throw new InvalidOperationException("الإقفال اليومي غير موجود.");
            EnsureMutationDateAllowed((string)closing["date"] ?? String.Empty, "أرشفة الإقفال اليومي");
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
            EnsureMutationDateAllowed((string)closing["date"] ?? String.Empty, "حذف الإقفال اليومي");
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

        public AnnualClosingEstimate PreviewAnnualClosing(int year, DateTime today)
        {
            var store = ReadStore();
            var annual = store["annualClosings"] as JArray;
            if (annual == null && store["annualClosings"] != null && store["annualClosings"].Type == JTokenType.String)
            {
                try { annual = JArray.Parse(store["annualClosings"].ToString()); } catch { annual = new JArray(); }
            }
            return AnnualClosingEngine.Estimate(year, store, annual ?? new JArray(),
                new JArray(ReadCollection("invoices")), new JArray(ReadCollection("transactions")),
                new JArray(ReadCollection("dailyClosings")), new JArray(ReadCollection("accounts")),
                new JArray(ReadCollection("products")), new JArray(ReadCollection("stockMovements")), today);
        }

        public JObject PerformAnnualClosing(int year, string typedYear, string closedBy, bool isOwner)
        {
            if (!isOwner) throw new UnauthorizedAccessException("تنفيذ الإغلاق السنوي متاح لمالك المتجر فقط.");
            if (!String.Equals((typedYear ?? String.Empty).Trim(), year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
                throw new InvalidOperationException("لم يتطابق رقم السنة المدخل؛ لم يتم تنفيذ الإغلاق.");
            var store = ReadStore();
            var annual = store["annualClosings"] as JArray;
            if (annual == null && store["annualClosings"] != null && store["annualClosings"].Type == JTokenType.String)
            {
                try { annual = JArray.Parse(store["annualClosings"].ToString()); } catch { annual = new JArray(); }
            }
            annual = annual ?? new JArray();
            var estimate = PreviewAnnualClosing(year, DateTime.Today);
            if (estimate == null || !estimate.CanClose)
                throw new InvalidOperationException(estimate == null ? "تعذر حساب معاينة الإغلاق السنوي." : estimate.BlockReason);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var closeId = "ANNUAL-" + year.ToString(CultureInfo.InvariantCulture) + "-" + now.ToString(CultureInfo.InvariantCulture);
            var record = AnnualClosingEngine.BuildRecord(estimate, closeId, closedBy, now);
            var dateFrom = year.ToString("0000", CultureInfo.InvariantCulture) + "-01-01";
            var dateTo = year.ToString("0000", CultureInfo.InvariantCulture) + "-12-31";
            var balanceSheetCategories = new HashSet<string>(new[] { "customer", "supplier", "cashbox", "bank", "wallet", "inventory", "asset", "liability", "capital", "drawings" }, StringComparer.Ordinal);
            var mutations = new List<LocalMutation>();

            foreach (var account in ReadCollection("accounts"))
            {
                if (MoneyMath.B(account, "isDeleted") || MoneyMath.B(account, "isArchived") || !balanceSheetCategories.Contains((string)account["category"] ?? String.Empty)) continue;
                var id = (string)account["id"] ?? String.Empty;
                double closingBalance;
                if (estimate.ClosingBalances.TryGetValue(id, out closingBalance))
                {
                    account["openingBalance"] = closingBalance;
                    account["updatedAt"] = now;
                    mutations.Add(LocalMutation.Upsert("accounts", id, account));
                }
            }
            foreach (var invoice in ReadCollection("invoices"))
            {
                if (MoneyMath.B(invoice, "isDeleted") || MoneyMath.B(invoice, "isArchived") || !String.IsNullOrWhiteSpace((string)invoice["annualClosingId"])) continue;
                var date = ServiceDailyInvoiceEngine.NormalizeDate((string)invoice["date"] ?? String.Empty);
                if (String.CompareOrdinal(date, dateFrom) < 0 || String.CompareOrdinal(date, dateTo) > 0) continue;
                invoice["annualClosingId"] = closeId; invoice["closedFiscalYear"] = year; invoice["updatedAt"] = now;
                mutations.Add(LocalMutation.Upsert("invoices", (string)invoice["id"], invoice));
            }
            foreach (var transaction in ReadCollection("transactions"))
            {
                if (MoneyMath.B(transaction, "isDeleted") || MoneyMath.B(transaction, "isArchived") || !String.IsNullOrWhiteSpace((string)transaction["annualClosingId"])) continue;
                var date = ServiceDailyInvoiceEngine.NormalizeDate((string)transaction["date"] ?? String.Empty);
                if (String.CompareOrdinal(date, dateFrom) < 0 || String.CompareOrdinal(date, dateTo) > 0) continue;
                transaction["annualClosingId"] = closeId; transaction["closedFiscalYear"] = year; transaction["updatedAt"] = now;
                mutations.Add(LocalMutation.Upsert("transactions", (string)transaction["id"], transaction));
            }
            foreach (var daily in ReadCollection("dailyClosings"))
            {
                if (MoneyMath.B(daily, "isDeleted") || MoneyMath.B(daily, "isArchived") || !String.IsNullOrWhiteSpace((string)daily["annualClosingId"])) continue;
                var date = ServiceDailyInvoiceEngine.NormalizeDate((string)daily["date"] ?? String.Empty);
                if (String.CompareOrdinal(date, dateFrom) < 0 || String.CompareOrdinal(date, dateTo) > 0) continue;
                daily["annualClosingId"] = closeId; daily["closedFiscalYear"] = year; daily["updatedAt"] = now;
                mutations.Add(LocalMutation.Upsert("dailyClosings", (string)daily["id"], daily));
            }
            var nextAnnual = new JArray(annual.Where(x => (int?)x["year"] != year).Select(x => x.DeepClone()));
            nextAnnual.Add(record);
            mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["annualClosings"] = nextAnnual, ["closedUpToDate"] = dateTo, ["storeUpdatedAt"] = now }));
            _sync.CommitBatch(mutations);
            return record;
        }

        public void CommitInvoiceReturn(JObject invoice, IDictionary<string, double> requestedQuantities, string userName)
        {
            if (invoice == null) throw new ArgumentNullException("invoice");
            EnsureMutationDateAllowed((string)invoice["date"] ?? String.Empty, "إرجاع فاتورة من فترة مغلقة");
            EnsureMutationDateAllowed(DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "ترحيل مرتجع جديد");
            var mutations = InvoiceReturnEngine.Build(invoice, requestedQuantities,
                ReadCollection("accounts"), ReadCollection("products"), ReadCollection("stockMovements"), ReadStore(), userName);
            if (mutations == null || mutations.Count == 0) throw new InvalidOperationException("لم ينتج عن المرتجع أي تغييرات قابلة للحفظ.");
            _sync.CommitBatch(mutations);
        }

        public void SaveServiceOrder(JObject order, string userName)
        {
            if (order == null) throw new ArgumentNullException("order");
            var id = (string)order["id"];
            if (String.IsNullOrWhiteSpace(id)) id = "SRV-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var existing = ReadCollection("serviceOrders").FirstOrDefault(x => (string)x["id"] == id);
            var updated = (JObject)order.DeepClone();
            var name = (string)updated["custName"] ?? String.Empty;
            var title = (string)updated["title"] ?? String.Empty;
            var status = (string)updated["status"] ?? "pending";
            var lockType = (string)updated["lockType"] ?? "none";
            var qty = Math.Max(1, (int)Math.Round(MoneyMath.D(updated, "qty")));
            var price = MoneyMath.D(updated, "price");
            if (String.IsNullOrWhiteSpace(name) || String.IsNullOrWhiteSpace(title)) throw new InvalidOperationException("اسم العميل ووصف الخدمة مطلوبان.");
            if (price < 0 || Double.IsNaN(price) || Double.IsInfinity(price)) throw new InvalidOperationException("السعر غير صالح.");
            if (status != "pending" && status != "ready" && status != "delivered" && status != "cancelled") throw new InvalidOperationException("حالة الطلب غير معروفة.");
            if (lockType != "none" && lockType != "pin" && lockType != "pattern") throw new InvalidOperationException("نوع قفل الجهاز غير صحيح.");
            if (lockType == "pin" && String.IsNullOrWhiteSpace((string)updated["lockPin"])) throw new InvalidOperationException("أدخل رمز PIN للجهاز أو اختر بدون قفل.");
            var pattern = updated["lockPattern"] as JArray ?? new JArray();
            if (lockType == "pattern")
            {
                var points = pattern.Select(x => (int?)x ?? 0).ToList();
                if (points.Count < 3 || points.Any(x => x < 1 || x > 9) || points.Distinct().Count() != points.Count)
                    throw new InvalidOperationException("ارسم نمطاً من 3 نقاط مختلفة على الأقل ضمن الشبكة 3×3.");
            }
            var date = ServiceDailyInvoiceEngine.NormalizeDate((string)updated["date"]);
            var oldDate = existing != null && String.Equals((string)existing["status"], "delivered", StringComparison.OrdinalIgnoreCase)
                ? ServiceDailyInvoiceEngine.NormalizeDate(String.IsNullOrWhiteSpace((string)existing["deliveredDate"]) ? (string)existing["date"] : (string)existing["deliveredDate"]) : null;
            var deliveredDate = (string)updated["deliveredDate"] ?? String.Empty;
            if (status == "delivered" && String.IsNullOrWhiteSpace(deliveredDate)) deliveredDate = date;
            var invoiceDate = status == "delivered" ? ServiceDailyInvoiceEngine.NormalizeDate(deliveredDate) : date;
            EnsureMutationDateAllowed(date, "حفظ طلب البرمجة والصيانة");
            if (status == "delivered") EnsureMutationDateAllowed(invoiceDate, "ترحيل خدمة إلى فاتورة اليوم");
            if (existing != null)
            {
                var existingDate = (string)existing["deliveredDate"];
                if (String.IsNullOrWhiteSpace(existingDate)) existingDate = (string)existing["date"];
                EnsureMutationDateAllowed(existingDate ?? String.Empty, "تعديل طلب الخدمة");
            }
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            updated["id"] = id; updated["number"] = String.IsNullOrWhiteSpace((string)updated["number"]) ? "SRV-" + now.ToString(CultureInfo.InvariantCulture) : (string)updated["number"];
            updated["date"] = date; updated["time"] = String.IsNullOrWhiteSpace((string)updated["time"]) ? DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : (string)updated["time"];
            updated["qty"] = qty; updated["total"] = Math.Round(price * qty, 2, MidpointRounding.AwayFromZero);
            updated["deliveredDate"] = status == "delivered" ? invoiceDate : deliveredDate;
            if (status == "delivered") updated["dailyInvoiceId"] = "INV-PRG-DAILY-" + invoiceDate;
            else
            {
                updated["dailyInvoiceId"] = JValue.CreateNull();
                updated["deliveredDate"] = JValue.CreateNull();
            }
            updated["isDeleted"] = false; updated["updatedAt"] = now;
            if (updated["createdBy"] == null) updated["createdBy"] = userName ?? String.Empty;

            var orders = ReadCollection("serviceOrders").Where(x => (string)x["id"] != id).ToList();
            orders.Add(updated);
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("serviceOrders", id, updated) };
            var dates = new HashSet<string>(StringComparer.Ordinal);
            if (!String.IsNullOrWhiteSpace(oldDate)) dates.Add(oldDate);
            if (status == "delivered") dates.Add(invoiceDate);
            foreach (var day in dates)
                mutations.AddRange(BuildDailyServiceInvoiceChanges(day, orders, null, userName));
            _sync.CommitBatch(mutations);
        }

        public void DeleteServiceOrder(string id, string userName)
        {
            var existing = ReadCollection("serviceOrders").FirstOrDefault(x => (string)x["id"] == id);
            if (existing == null) throw new InvalidOperationException("طلب الخدمة غير موجود.");
            var existingDate = (string)existing["deliveredDate"];
            if (String.IsNullOrWhiteSpace(existingDate)) existingDate = (string)existing["date"];
            EnsureMutationDateAllowed(existingDate ?? String.Empty, "حذف طلب الخدمة");
            var updated = (JObject)existing.DeepClone(); updated["isDeleted"] = true; updated["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var orders = ReadCollection("serviceOrders").Where(x => (string)x["id"] != id).ToList(); orders.Add(updated);
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("serviceOrders", id, updated) };
            if (String.Equals((string)existing["status"], "delivered", StringComparison.OrdinalIgnoreCase))
            {
                var day = ServiceDailyInvoiceEngine.NormalizeDate(String.IsNullOrWhiteSpace((string)existing["deliveredDate"]) ? (string)existing["date"] : (string)existing["deliveredDate"]);
                mutations.AddRange(BuildDailyServiceInvoiceChanges(day, orders, null, userName));
            }
            _sync.CommitBatch(mutations);
        }

        public void SavePrintingCopyRecord(JObject record, string userName)
        {
            if (record == null) throw new ArgumentNullException("record");
            var id = (string)record["id"];
            if (String.IsNullOrWhiteSpace(id)) id = "PRN-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var existing = ReadCollection("printingCopyRecordsV31").FirstOrDefault(x => (string)x["id"] == id);
            var price = MoneyMath.D(record, "price");
            var paperCount = (int)Math.Round(MoneyMath.D(record, "paperCount"));
            if (price <= 0 || Double.IsNaN(price) || Double.IsInfinity(price)) throw new InvalidOperationException("مبلغ عملية الطباعة يجب أن يكون أكبر من صفر.");
            if (paperCount < 1) throw new InvalidOperationException("عدد الأوراق يجب أن يكون واحداً على الأقل.");
            var date = ServiceDailyInvoiceEngine.NormalizeDate((string)record["date"]);
            EnsureMutationDateAllowed(date, "حفظ عملية الطباعة والتصوير");
            if (existing != null) EnsureMutationDateAllowed((string)existing["date"] ?? String.Empty, "تعديل عملية طباعة سابقة");
            var updated = (JObject)record.DeepClone(); var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            updated["id"] = id; updated["date"] = date;
            updated["time"] = String.IsNullOrWhiteSpace((string)updated["time"]) ? DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : (string)updated["time"];
            updated["price"] = Math.Round(price, 2, MidpointRounding.AwayFromZero); updated["paperCount"] = paperCount;
            updated["notes"] = ((string)updated["notes"] ?? String.Empty).Trim();
            updated["dailyInvoiceId"] = "INV-PRG-DAILY-" + date; updated["isDeleted"] = false; updated["updatedAt"] = now;
            var records = ReadCollection("printingCopyRecordsV31").Where(x => (string)x["id"] != id).ToList(); records.Add(updated);
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("printingCopyRecordsV31", id, updated) };
            if (existing != null)
            {
                var oldDate = ServiceDailyInvoiceEngine.NormalizeDate((string)existing["date"]);
                if (oldDate != date) mutations.AddRange(BuildDailyServiceInvoiceChanges(oldDate, null, records, userName));
            }
            mutations.AddRange(BuildDailyServiceInvoiceChanges(date, null, records, userName));
            _sync.CommitBatch(mutations);
        }

        public void DeletePrintingCopyRecord(string id, string userName)
        {
            var existing = ReadCollection("printingCopyRecordsV31").FirstOrDefault(x => (string)x["id"] == id);
            if (existing == null) throw new InvalidOperationException("سجل الطباعة غير موجود.");
            EnsureMutationDateAllowed((string)existing["date"] ?? String.Empty, "حذف عملية الطباعة");
            var updated = (JObject)existing.DeepClone(); updated["isDeleted"] = true; updated["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var records = ReadCollection("printingCopyRecordsV31").Where(x => (string)x["id"] != id).ToList(); records.Add(updated);
            var day = ServiceDailyInvoiceEngine.NormalizeDate((string)existing["date"]);
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("printingCopyRecordsV31", id, updated) };
            mutations.AddRange(BuildDailyServiceInvoiceChanges(day, null, records, userName));
            _sync.CommitBatch(mutations);
        }

        private IList<LocalMutation> BuildDailyServiceInvoiceChanges(string date, IList<JObject> ordersOverride, IList<JObject> printingOverride, string userName)
        {
            return ServiceDailyInvoiceEngine.BuildMutations(date,
                ordersOverride ?? ReadCollection("serviceOrders").ToList(),
                printingOverride ?? ReadCollection("printingCopyRecordsV31").ToList(),
                ReadCollection("accounts"), ReadCollection("invoices"), ReadCollection("transactions"), ReadStore(), userName);
        }

        private static readonly HashSet<string> CoreProtectedAccountIds = new HashSet<string>(new[]
        {
            "ACC-CUST-CASH", "ACC-ASSET-INV", "ACC-LIAB-TAX", "ACC-CAP-MAIN", "ACC-CAP-ADD",
            "ACC-CAP-DRAW", "ACC-CAP-RETAINED", "ACC-CAP-DAILY-CLOSING", "ACC-REV-SALES",
            "ACC-REV-RET", "ACC-REV-DISC", "ACC-REV-OTHER", "ACC-COST-COGS", "ACC-EXP-INVADJ", "ACC-CASH-MAIN"
        }, StringComparer.Ordinal);

        public void ArchiveAccount(string id)
        {
            var account = ReadCollection("accounts").FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted"));
            if (account == null) throw new InvalidOperationException("الحساب غير موجود أو محذوف.");
            if (CoreProtectedAccountIds.Contains(id)) throw new InvalidOperationException("هذا حساب نظامي أساسي ولا يمكن أرشفته.");
            if (MoneyMath.B(account, "isArchived")) return;
            var updated = (JObject)account.DeepClone();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            updated["archivedPreviousActive"] = account["active"] == null || MoneyMath.B(account, "active");
            updated["isArchived"] = true;
            updated["active"] = false;
            updated["archivedAt"] = now;
            updated["updatedAt"] = now;
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("accounts", id, updated) });
        }

        public void RestoreAccount(string id)
        {
            var account = ReadCollection("accounts").FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted"));
            if (account == null) throw new InvalidOperationException("لا يمكن استعادة حساب محذوف منطقياً من الأرشيف. استخدم سلة المحذوفات إن كانت متاحة.");
            if (!MoneyMath.B(account, "isArchived")) throw new InvalidOperationException("الحساب غير مؤرشف.");
            var updated = (JObject)account.DeepClone();
            var previousActive = updated["archivedPreviousActive"] == null || MoneyMath.B(updated, "archivedPreviousActive");
            updated["isArchived"] = false;
            updated["active"] = previousActive;
            updated.Remove("archivedPreviousActive");
            updated["archivedAt"] = JValue.CreateNull();
            updated["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("accounts", id, updated) });
        }

        public void DeleteUnusedAccount(string id)
        {
            var account = ReadCollection("accounts").FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted"));
            if (account == null) throw new InvalidOperationException("الحساب غير موجود أو محذوف مسبقاً.");
            if (CoreProtectedAccountIds.Contains(id)) throw new InvalidOperationException("هذا حساب نظامي أساسي ولا يسمح بحذفه.");
            if (MoneyMath.B(account, "isArchived")) throw new InvalidOperationException("استعد الحساب من الأرشيف أولاً قبل الحذف المنطقي.");
            var transactions = ReadCollection("transactions").Where(t => !MoneyMath.B(t, "isDeleted") && !MoneyMath.B(t, "isArchived")).ToList();
            var usedInTransactions = transactions.Any(t => (t["lines"] as JArray ?? new JArray()).OfType<JObject>().Any(l => String.Equals((string)l["accountId"], id, StringComparison.Ordinal)));
            var usedInInvoices = ReadCollection("invoices").Any(i => !MoneyMath.B(i, "isDeleted") && !MoneyMath.B(i, "isArchived") &&
                (String.Equals((string)i["accountId"], id, StringComparison.Ordinal) || String.Equals((string)i["partyId"], id, StringComparison.Ordinal)));
            var balances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(ReadCollection("accounts"), transactions);
            double currentBalance;
            if (!balances.TryGetValue(id, out currentBalance)) currentBalance = MoneyMath.D(account, "openingBalance");
            if (usedInTransactions || usedInInvoices || Math.Abs(currentBalance) > 0.005d || Math.Abs(MoneyMath.D(account, "openingBalance")) > 0.005d)
                throw new InvalidOperationException("الحساب مرتبط بحركات أو فواتير أو يحمل رصيداً. استخدم الأرشفة بدلاً من الحذف، ولا تحذف تاريخ الحركات المالية.");
            var updated = (JObject)account.DeepClone();
            updated["isDeleted"] = true;
            updated["active"] = false;
            updated["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("accounts", id, updated) });
        }

        public void DeleteManualTransaction(string id)
        {
            var transaction = ReadCollection("transactions").FirstOrDefault(t => String.Equals((string)t["id"], id, StringComparison.Ordinal) && !MoneyMath.B(t, "isDeleted"));
            if (transaction == null) throw new InvalidOperationException("القيد غير موجود أو محذوف.");
            if (!String.IsNullOrWhiteSpace((string)transaction["invoiceId"])) throw new InvalidOperationException("هذه الحركة مرتبطة بفاتورة؛ افتح الفاتورة لتعديلها أو حذفها حتى لا يختل المخزون.");
            var type = (string)transaction["type"] ?? "";
            if (type == "opening" || type == "opening_balance") throw new InvalidOperationException("قيد الرصيد الافتتاحي محمي. استخدم قيد تسوية متوازناً بدلاً من حذفه.");
            EnsureMutationDateAllowed((string)transaction["date"] ?? String.Empty, "حذف القيد");
            var updated = (JObject)transaction.DeepClone();
            updated["isDeleted"] = true;
            updated["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("transactions", id, updated) });
        }

        public void DeleteQuotation(string id)
        {
            var quotation = ReadCollection("quotations").FirstOrDefault(x => (string)x["id"] == id && !MoneyMath.B(x, "isDeleted"));
            if (quotation == null) throw new InvalidOperationException("عرض السعر غير موجود أو محذوف مسبقاً.");
            EnsureMutationDateAllowed((string)quotation["date"] ?? String.Empty, "حذف عرض السعر");
            var updated = (JObject)quotation.DeepClone();
            updated["isDeleted"] = true; updated["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("quotations", id, updated) });
        }

        public void SaveQuotation(JObject quotation)
        {
            if (quotation == null) throw new ArgumentNullException("quotation");
            var items = quotation["items"] as JArray;
            if (items == null || items.Count == 0) throw new InvalidOperationException("أضف بنداً واحداً على الأقل لعرض السعر.");
            EnsureMutationDateAllowed((string)quotation["date"] ?? DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "حفظ عرض السعر");
            var id = quotation["id"] == null ? "QUO-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) : quotation["id"].ToString();
            quotation["id"] = id; quotation["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("quotations", id, quotation) });
        }
    }
}
