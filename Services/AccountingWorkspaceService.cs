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
            var defaults = GetDefaultAccountDefinitions();

            // A genuinely new room gets the complete Android-compatible chart of accounts.
            if (accounts.Count != 0 || warehouses.Count != 0)
            {
                // Repair every missing standard account in partially initialized/older rooms.
                // Existing IDs are never overwritten, even when archived or soft-deleted.
                var activeCash = accounts.FirstOrDefault(a => (string)a["category"] == "cashbox" && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"));
                if (activeCash == null)
                {
                    var id = accounts.Any(a => (string)a["id"] == "ACC-CASH-MAIN") ? "ACC-CASH-WIN-" + now.ToString(CultureInfo.InvariantCulture) : "ACC-CASH-MAIN";
                    var cashCode = accounts.Any(a => String.Equals((string)a["code"], "1101", StringComparison.OrdinalIgnoreCase))
                        ? "1101-WIN-" + now.ToString(CultureInfo.InvariantCulture) : "1101";
                    var cash = CreateDefaultAccount(id, cashCode, "الصندوق الرئيسي", "cashbox", "debit", "صندوق الكاشير الرئيسي للمحل", "", now);
                    mutations.Add(LocalMutation.Upsert("accounts", id, cash)); activeCash = cash;
                }
                var activeCustomer = accounts.FirstOrDefault(a => (string)a["category"] == "customer" && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"));
                if (activeCustomer == null)
                {
                    var id = accounts.Any(a => (string)a["id"] == "ACC-CUST-CASH") ? "ACC-CUST-CASH-WIN-" + now.ToString(CultureInfo.InvariantCulture) : "ACC-CUST-CASH";
                    var customerCode = accounts.Any(a => String.Equals((string)a["code"], "1200", StringComparison.OrdinalIgnoreCase))
                        ? "1200-WIN-" + now.ToString(CultureInfo.InvariantCulture) : "1200";
                    var customer = CreateDefaultAccount(id, customerCode, "عميل نقدي عام", "customer", "debit", "للبيع النقدي السريع", "", now);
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
                else if (!warehouses.Any(w => String.Equals((string)w["id"], "WH-MAIN", StringComparison.Ordinal)))
                {
                    // Keep the canonical warehouse available without changing the user's active default.
                    var mainWarehouse = new JObject { ["id"] = "WH-MAIN", ["name"] = "المخزن الرئيسي (المعرض)", ["location"] = "الفرع الرئيسي - الشارع العام", ["isDefault"] = true, ["isDeleted"] = false, ["updatedAt"] = now };
                    mutations.Add(LocalMutation.Upsert("warehouses", "WH-MAIN", mainWarehouse));
                }
                foreach (var item in defaults)
                {
                    // A tombstoned ID is intentional. Do not recreate it or erase its deletion marker.
                    if (accounts.Any(a => String.Equals((string)a["id"], item[0], StringComparison.Ordinal)) ||
                        accounts.Any(a => String.Equals((string)a["code"], item[1], StringComparison.OrdinalIgnoreCase)) ||
                        mutations.Any(m => String.Equals(m.Collection, "accounts", StringComparison.Ordinal) && String.Equals(m.Id, item[0], StringComparison.Ordinal))) continue;
                    var defaultAccount = CreateDefaultAccount(item[0], item[1], item[2], item[3], item[4], item[5], item[6], now);
                    if (item[0] == "ACC-CUST-CASH") defaultAccount["phone"] = "-";
                    mutations.Add(LocalMutation.Upsert("accounts", item[0], defaultAccount));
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

        private static string[][] GetDefaultAccountDefinitions()
        {
            return new[]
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
        }

        private static JObject CreateDefaultAccount(string id, string code, string name, string category, string nature, string notes, string expType, long now)
        {
            return new JObject
            {
                ["id"] = id, ["code"] = code, ["name"] = name, ["category"] = category,
                ["nature"] = nature, ["notes"] = notes, ["phone"] = "", ["expType"] = expType,
                ["openingBalance"] = 0d, ["creditLimit"] = 0d, ["dueDays"] = 30,
                ["active"] = true, ["isArchived"] = false, ["isDeleted"] = false,
                ["createdAt"] = DateTimeOffset.FromUnixTimeMilliseconds(now).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["updatedAt"] = 0L
            };
        }

        public void SaveCustomAccountCategory(JObject category)
        {
            if (category == null) throw new ArgumentNullException("category");
            var id = (string)category["id"] ?? String.Empty;
            var name = ((string)category["name"] ?? String.Empty).Trim();
            var nature = (string)category["nature"] ?? "debit";
            if (String.IsNullOrWhiteSpace(id) || String.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("معرف التصنيف واسمه مطلوبان.");
            if (nature != "debit" && nature != "credit") throw new InvalidOperationException("حدد طبيعة الرصيد باستخدام (له) أو (عليه).");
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
            var invoice = ReadCollection("invoices").FirstOrDefault(x => (string)x["id"] == invoiceId && !MoneyMath.B(x, "isDeleted"));
            if (invoice == null) throw new InvalidOperationException("الفاتورة غير موجودة أو محذوفة مسبقاً.");
            if (MoneyMath.B(invoice, "isProgrammingAndPrintingDailyInvoiceV31")) throw new InvalidOperationException("فاتورة البرمجة والطباعة اليومية محمية؛ عدّل سجلات الخدمة والطباعة المصدرية.");
            EnsureMutationDateAllowed((string)invoice["date"] ?? String.Empty, "حذف الفاتورة");
            var mutations = InvoicePostingEngine.BuildDelete(invoice, ReadCollection("products"), ReadCollection("stockMovements"), ReadCollection("invoices"), ReadCollection("transactions"), ReadStore());
            _sync.CommitBatch(mutations);
        }

        public void SaveAccount(JObject account)
        {
            if (account == null) throw new ArgumentNullException("account");
            var id = account["id"] == null ? "" : account["id"].ToString();
            var name = ((string)account["name"] ?? String.Empty).Trim();
            var code = ((string)account["code"] ?? String.Empty).Trim();
            if (String.IsNullOrWhiteSpace(id) || String.IsNullOrWhiteSpace(name) || String.IsNullOrWhiteSpace(code))
                throw new InvalidOperationException("معرف الحساب واسمه وكوده المحاسبي مطلوبة.");
            if (MoneyMath.B(account, "isDeleted") || MoneyMath.B(account, "isArchived"))
                throw new InvalidOperationException("لا يمكن حفظ حساب مؤرشف أو محذوف من محرر الحساب النشط.");
            var allAccounts = ReadCollection("accounts");
            var existing = allAccounts.FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (existing != null && (MoneyMath.B(existing, "isDeleted") || MoneyMath.B(existing, "isArchived")))
                throw new InvalidOperationException("تم حذف الحساب أو أرشفته منذ فتح المحرر؛ أعد تحميل القائمة ولا يمكن إحياؤه من هنا.");
            if (allAccounts.Any(x => !String.Equals((string)x["id"], id, StringComparison.Ordinal) && String.Equals((string)x["code"], code, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("الكود المحاسبي مستخدم بالفعل، حتى لو كان الحساب المقابل محذوفاً منطقياً.");
            if (allAccounts.Any(x => !String.Equals((string)x["id"], id, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted") && String.Equals(((string)x["name"] ?? String.Empty).Trim(), name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("يوجد حساب نشط بالاسم نفسه.");
            if (existing == null && Math.Abs(MoneyMath.D(account, "openingBalance")) > 0.000001d)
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
            if (MoneyMath.B(account, "isDeleted") || MoneyMath.B(account, "isArchived")) throw new InvalidOperationException("لا يمكن إنشاء حساب جديد بعلامة حذف أو أرشفة.");
            var allExistingAccounts = ReadCollection("accounts");
            var existingAccount = allExistingAccounts.FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (existingAccount != null) throw new InvalidOperationException("الحساب موجود مسبقاً أو محذوف منطقياً؛ لا يمكن إعادة استخدام المعرّف.");
            var accountCode = ((string)account["code"] ?? String.Empty).Trim();
            var accountName = ((string)account["name"] ?? String.Empty).Trim();
            if (String.IsNullOrWhiteSpace(accountCode)) throw new InvalidOperationException("الكود المحاسبي مطلوب.");
            if (allExistingAccounts.Any(x => String.Equals((string)x["code"], accountCode, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("الكود المحاسبي مستخدم بالفعل.");
            if (allExistingAccounts.Any(x => !MoneyMath.B(x, "isDeleted") && String.Equals(((string)x["name"] ?? String.Empty).Trim(), accountName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("يوجد حساب نشط بالاسم نفسه.");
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
                if (String.IsNullOrWhiteSpace(txId) || ReadCollection("transactions").Any(t => String.Equals((string)t["id"], txId, StringComparison.Ordinal)) || (openingType != "opening" && openingType != "opening_balance") ||
                    !String.Equals(partyId, id, StringComparison.Ordinal) || accountLine == null || counterpartLines.Count != 1 ||
                    !String.Equals((string)counterpartLines[0]["accountId"], "ACC-CAP-RETAINED", StringComparison.Ordinal) ||
                    !DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines))
                    throw new InvalidOperationException("قيد الرصيد الافتتاحي يجب أن يكون من نوع opening، مرتبطاً بالحساب الجديد، ومقابلاً لحساب الأرباح المحتجزة (3104) ومتوازناً.");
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

        private static bool IsEditablePartyVoucherType(string type)
        {
            return new[] { "voucher_receipt", "voucher_payment", "customer_payout", "customer_payment", "supplier_credit_lahu", "supplier_payment", "capital_add", "capital_withdraw", "expense", "daily_expense", "expense_refund" }
                .Contains(type ?? String.Empty, StringComparer.OrdinalIgnoreCase);
        }

        public void SaveTransaction(JObject transaction)
        {
            if (transaction == null) throw new ArgumentNullException("transaction");
            var lines = transaction["lines"] as JArray;
            if (lines == null || !DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines)) throw new InvalidOperationException("القيد غير متوازن؛ لم يتم حفظه.");
            var id = transaction["id"] == null ? "" : transaction["id"].ToString();
            if (String.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("معرف القيد مطلوب.");
            EnsureMutationDateAllowed((string)transaction["date"] ?? String.Empty, "حفظ القيد");
            var existingRecord = ReadCollection("transactions").FirstOrDefault(t => String.Equals((string)t["id"], id, StringComparison.Ordinal));
            if (existingRecord != null && (MoneyMath.B(existingRecord, "isDeleted") || MoneyMath.B(existingRecord, "isArchived")))
                throw new InvalidOperationException("هذه الحركة محذوفة أو مؤرشفة؛ لا يمكن إعادة إحيائها من محرر المعاملات.");
            var existing = existingRecord;
            if (existing != null) EnsureMutationDateAllowed((string)existing["date"] ?? String.Empty, "تعديل القيد");
            if (existing != null && !String.IsNullOrWhiteSpace((string)existing["invoiceId"]))
                throw new InvalidOperationException("لا يمكن تحرير قيد فاتورة مباشرة؛ افتح الفاتورة لتعديلها مع المخزون والأرصدة.");
            if (existing != null && !String.IsNullOrWhiteSpace((string)existing["dailyClosingId"]))
                throw new InvalidOperationException("قيد إغلاق اليومية محمي؛ افتح محضر الإغلاق لمراجعته.");
            if (existing != null)
            {
                var existingType = (string)existing["type"] ?? String.Empty;
                if (existingType == "opening" || existingType == "opening_balance")
                    throw new InvalidOperationException("قيد الرصيد الافتتاحي محمي؛ استخدم قيد تسوية جديداً بدلاً من استبداله.");
                if (!String.Equals(existingType, "manual_journal", StringComparison.OrdinalIgnoreCase) && !IsEditablePartyVoucherType(existingType))
                    throw new InvalidOperationException("هذا القيد صادر عن مصدر آخر ولا يمكن تعديله من محرر السندات.");
            }
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("transactions", id, transaction) });
        }


        public void SaveProduct(JObject requestedProduct, string warehouseId, double requestedQuantity, bool canManageAccounts,
            bool canRevalueStockCost, bool postOpeningStockJournal, string userName)
        {
            if (requestedProduct == null) throw new InvalidOperationException("بيانات الصنف غير متاحة.");
            var products = ReadCollection("products").ToList();
            var warehouses = ReadCollection("warehouses").Where(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived")).ToList();
            var store = ReadStore();
            var id = (string)requestedProduct["id"] ?? String.Empty;
            var anyExistingId = products.FirstOrDefault(p => String.Equals((string)p["id"], id, StringComparison.Ordinal));
            if (anyExistingId != null && (MoneyMath.B(anyExistingId, "isDeleted") || MoneyMath.B(anyExistingId, "isArchived")))
                throw new InvalidOperationException("هذا الصنف محذوف أو مؤرشف بالفعل؛ لا يمكن إحياؤه من محرر الصنف. استخدم الاستعادة من الأرشيف عند الحاجة.");
            var isEdit = anyExistingId != null;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (MoneyMath.B(requestedProduct, "isDeleted") || MoneyMath.B(requestedProduct, "isArchived"))
                throw new InvalidOperationException("لا يمكن حفظ صنف يحمل علامة حذف أو أرشفة.");
            var product = (JObject)requestedProduct.DeepClone();
            foreach (var key in new[] { "purchasePrice", "salePrice", "wholesalePrice", "minStock" })
            {
                var numeric = MoneyMath.D(product, key);
                if (Double.IsNaN(numeric) || Double.IsInfinity(numeric) || numeric < 0d)
                    throw new InvalidOperationException("قيمة غير صالحة في الحقل " + key + ".");
            }
            if (String.IsNullOrWhiteSpace((string)product["code"])) product["code"] = ProductCatalogEngine.GenerateNextCode(products);
            if (String.IsNullOrWhiteSpace(warehouseId)) warehouseId = (string)store["defaultWarehouseId"] ?? "WH-MAIN";
            if (warehouses.Count > 0 && !warehouses.Any(w => String.Equals((string)w["id"], warehouseId, StringComparison.Ordinal)))
                throw new InvalidOperationException("المخزن المحدد غير موجود أو غير نشط.");
            var isComposite = MoneyMath.B(product, "isComposite");
            if (isComposite) throw new InvalidOperationException("الصنف المركب يجب حفظه من محرر الأصناف المركبة المخصص.");
            var mutations = new List<LocalMutation>();
            var activeAccounts = ReadCollection("accounts").Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")).ToList();
            var accountsForAdjustments = activeAccounts.ToList();
            var existing = products.FirstOrDefault(p => String.Equals((string)p["id"], id, StringComparison.Ordinal) && !MoneyMath.B(p, "isDeleted"));
            if (isEdit)
            {
                if (existing == null) throw new InvalidOperationException("الصنف المراد تعديله لم يعد نشطاً.");
                if (MoneyMath.B(existing, "isComposite")) throw new InvalidOperationException("لا يمكن تحويل صنف مركّب إلى صنف أساسي من نافذة التعديل العادية.");
                if (Double.IsNaN(requestedQuantity) || Double.IsInfinity(requestedQuantity))
                    throw new InvalidOperationException("الكمية المطلوبة غير صالحة.");

                var oldMap = existing["warehouseQty"] as JObject ?? new JObject();
                if (oldMap.Properties().Count() == 0 && MoneyMath.D(existing, "currentQty") > 0.000001d)
                    oldMap["WH-MAIN"] = MoneyMath.D(existing, "currentQty");
                var oldQty = oldMap[warehouseId] == null ? (warehouseId == "WH-MAIN" ? MoneyMath.D(existing, "currentQty") : 0d) : MoneyMath.Safe(oldMap[warehouseId]);
                var oldTotalQty = oldMap.Properties().Sum(x => MoneyMath.Safe(x.Value));
                if (requestedQuantity < 0d && Math.Abs(oldQty - requestedQuantity) > 0.000001d)
                    throw new InvalidOperationException("لا يمكن تغيير المخزون إلى كمية سالبة من محرر الصنف؛ عالج الرصيد الحالي بتسوية مخزنية.");

                var purchasePriceChanged = Math.Abs(MoneyMath.D(product, "purchasePrice") - MoneyMath.D(existing, "purchasePrice")) > 0.000001d;
                var quantityChanged = Math.Abs(requestedQuantity - oldQty) > 0.000001d;
                if (quantityChanged && !canRevalueStockCost)
                    throw new UnauthorizedAccessException("تعديل كمية المخزون يتطلب صلاحية الجرد والتسوية المخزنية.");
                if (purchasePriceChanged && oldTotalQty > 0.000001d && !canRevalueStockCost)
                    throw new UnauthorizedAccessException("تغيير تكلفة المخزون الحالي يتطلب صلاحية الجرد والتسوية المخزنية.");

                var requestedAvgCost = purchasePriceChanged ? MoneyMath.D(product, "purchasePrice") :
                    (MoneyMath.D(existing, "avgCost") > 0d ? MoneyMath.D(existing, "avgCost") : MoneyMath.D(product, "purchasePrice"));
                var requestedLastPurchasePrice = purchasePriceChanged ? MoneyMath.D(product, "purchasePrice") :
                    (MoneyMath.D(existing, "lastPurchasePrice") > 0d ? MoneyMath.D(existing, "lastPurchasePrice") : MoneyMath.D(product, "purchasePrice"));

                // Resolve the new cost using the same store valuation policy as Android: weighted average or last purchase.
                var costAdjustedBase = (JObject)product.DeepClone();
                costAdjustedBase["purchasePrice"] = MoneyMath.D(product, "purchasePrice");
                costAdjustedBase["lastPurchasePrice"] = requestedLastPurchasePrice;
                costAdjustedBase["avgCost"] = requestedAvgCost;
                var oldResolvedUnitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(existing, store, 0d);
                var newResolvedUnitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(costAdjustedBase, store, 0d);
                var costValueDelta = purchasePriceChanged ? Math.Max(0d, oldTotalQty) * (newResolvedUnitCost - oldResolvedUnitCost) : 0d;
                var quantityDiff = requestedQuantity - oldQty;

                costAdjustedBase["warehouseQty"] = oldMap.DeepClone();
                costAdjustedBase["currentQty"] = MoneyMath.D(existing, "currentQty");
                costAdjustedBase["openingQty"] = MoneyMath.D(existing, "openingQty");
                costAdjustedBase["updatedAt"] = now;

                // Post a separate, balanced inventory revaluation entry. Historical invoice-line costs are untouched.
                if (Math.Abs(costValueDelta) > 0.005d)
                {
                    EnsureInventoryAdjustmentAccounts(accountsForAdjustments, mutations, canManageAccounts,
                        costValueDelta > 0d, costValueDelta < 0d);
                    var impact = Math.Abs(costValueDelta);
                    var memo = "إعادة تقييم تكلفة مخزون الصنف " + ((string)existing["name"] ?? String.Empty) + ": " +
                        oldResolvedUnitCost.ToString("N4", CultureInfo.InvariantCulture) + " ← " + newResolvedUnitCost.ToString("N4", CultureInfo.InvariantCulture);
                    var lines = costValueDelta > 0d
                        ? new JArray(
                            new JObject { ["accountId"] = "ACC-ASSET-INV", ["debit"] = impact, ["credit"] = 0d, ["memo"] = memo },
                            new JObject { ["accountId"] = "ACC-REV-OTHER", ["debit"] = 0d, ["credit"] = impact, ["memo"] = memo })
                        : new JArray(
                            new JObject { ["accountId"] = "ACC-EXP-INVADJ", ["debit"] = impact, ["credit"] = 0d, ["memo"] = memo },
                            new JObject { ["accountId"] = "ACC-ASSET-INV", ["debit"] = 0d, ["credit"] = impact, ["memo"] = memo });
                    if (!DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines))
                        throw new InvalidOperationException("قيد إعادة تقييم تكلفة المخزون غير متوازن؛ لم يتم حفظ أي تغيير.");
                    var suffix = Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
                    var costTxId = "TX-ADJ-COST-" + now.ToString(CultureInfo.InvariantCulture) + "-" + suffix;
                    var costTx = new JObject
                    {
                        ["id"] = costTxId, ["date"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), ["timestamp"] = now,
                        ["type"] = "stock_adjustment", ["typeLabel"] = "تعديل تكلفة مخزون", ["description"] = memo,
                        ["amount"] = impact, ["fromAccountId"] = costValueDelta > 0d ? "ACC-REV-OTHER" : "ACC-ASSET-INV",
                        ["toAccountId"] = costValueDelta > 0d ? "ACC-ASSET-INV" : "ACC-EXP-INVADJ",
                        ["docRef"] = "COST-ADJ-" + id + "-" + now.ToString(CultureInfo.InvariantCulture),
                        ["lines"] = lines, ["user"] = userName ?? String.Empty,
                        ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now
                    };
                    mutations.Add(LocalMutation.Upsert("transactions", costTxId, costTx));
                }

                if (Math.Abs(quantityDiff) > 0.000001d)
                {
                    var replacementProducts = products.Select(p => String.Equals((string)p["id"], id, StringComparison.Ordinal)
                        ? costAdjustedBase : p).ToList();
                    var stockMutations = StockAdjustmentEngine.Build(id, warehouseId, requestedQuantity,
                        "تعديل كمية الصنف من محرر المنتج", replacementProducts, warehouses, accountsForAdjustments, store,
                        canManageAccounts, userName);
                    var stockMutation = stockMutations.FirstOrDefault(m => m.Collection == "products" && m.Id == id && m.Operation == "UPSERT");
                    if (stockMutation == null) throw new InvalidOperationException("لم ينتج محرك التسوية تحديث الصنف.");
                    var updated = JObject.Parse(stockMutation.RawJson);
                    CopyProductMetadata(costAdjustedBase, updated);
                    updated["updatedAt"] = now;
                    stockMutation.RawJson = updated.ToString(Newtonsoft.Json.Formatting.None);
                    mutations.AddRange(stockMutations);
                }
                else
                {
                    product["purchasePrice"] = costAdjustedBase["purchasePrice"];
                    product["lastPurchasePrice"] = requestedLastPurchasePrice;
                    product["avgCost"] = requestedAvgCost;
                    product["warehouseQty"] = oldMap.DeepClone();
                    product["currentQty"] = MoneyMath.D(existing, "currentQty");
                    product["openingQty"] = MoneyMath.D(existing, "openingQty");
                    product["updatedAt"] = now;
                    mutations.Add(LocalMutation.Upsert("products", id, product));
                }
            }
            else
            {
                if (String.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("معرف الصنف مطلوب.");
                if (String.IsNullOrWhiteSpace((string)product["code"])) product["code"] = ProductCatalogEngine.GenerateNextCode(products);
                if (!isComposite)
                {
                    if (Double.IsNaN(requestedQuantity) || Double.IsInfinity(requestedQuantity) || requestedQuantity < 0d)
                        throw new InvalidOperationException("الكمية الافتتاحية يجب أن تكون غير سالبة.");
                    product["warehouseQty"] = new JObject { [warehouseId] = requestedQuantity };
                    product["currentQty"] = requestedQuantity;
                    product["openingQty"] = requestedQuantity;
                    product["avgCost"] = MoneyMath.D(product, "purchasePrice");
                }
                product["isDeleted"] = false;
                product["isArchived"] = false;
                product["addedDate"] = String.IsNullOrWhiteSpace((string)product["addedDate"]) ? DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : (string)product["addedDate"];
                product["updatedAt"] = now;
                var openingQty = isComposite ? 0d : requestedQuantity;
                var openingValue = (double)MoneyMath.Round((decimal)(openingQty * MoneyMath.D(product, "avgCost")), 6);
                if (openingQty > 0.000001d)
                {
                    var openingId = "TX-OPENING-STOCK-" + id;
                    var memo = "رصيد مخزون افتتاحي للصنف " + (string)product["name"];
                    var journalPosted = openingValue > 0.005d && postOpeningStockJournal;
                    if (journalPosted)
                    {
                        if (!canManageAccounts) throw new UnauthorizedAccessException("ترحيل قيمة الرصيد المخزني الافتتاحي يتطلب صلاحية إدارة الحسابات.");
                        EnsureInventoryOpeningAccounts(activeAccounts);
                        var tx = new JObject
                        {
                            ["id"] = openingId, ["date"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            ["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), ["timestamp"] = now,
                            ["type"] = "opening", ["typeLabel"] = "رصيد مخزون افتتاحي", ["description"] = memo,
                            ["amount"] = openingValue, ["docRef"] = id, ["user"] = userName ?? String.Empty,
                            ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now,
                            ["lines"] = new JArray(
                                new JObject { ["accountId"] = "ACC-ASSET-INV", ["debit"] = openingValue, ["credit"] = 0d, ["memo"] = memo },
                                new JObject { ["accountId"] = "ACC-CAP-RETAINED", ["debit"] = 0d, ["credit"] = openingValue, ["memo"] = memo })
                        };
                        if (!DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(tx["lines"] as JArray)) throw new InvalidOperationException("قيد المخزون الافتتاحي غير متوازن.");
                        mutations.Add(LocalMutation.Upsert("transactions", openingId, tx));
                    }
                    var movementId = "MOV-OPENING-" + id;
                    var movement = new JObject
                    {
                        ["id"] = movementId, ["date"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), ["productId"] = id,
                        ["type"] = "opening", ["qtyChange"] = openingQty, ["balanceAfter"] = openingQty,
                        ["warehouseId"] = warehouseId, ["docRef"] = journalPosted ? openingId : "OPENING-STOCK-" + id, ["notes"] = memo,
                        ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now
                    };
                    mutations.Add(LocalMutation.Upsert("stockMovements", movementId, movement));
                }
                product["openingJournalPosted"] = !isComposite && openingQty > 0.000001d && postOpeningStockJournal && openingValue > 0.005d;
                mutations.Add(LocalMutation.Upsert("products", id, product));
            }

            var savedProductMutation = mutations.LastOrDefault(m => m.Collection == "products" && m.Id == id && m.Operation == "UPSERT");
            if (savedProductMutation != null)
            {
                var savedProduct = JObject.Parse(savedProductMutation.RawJson);
                try { ProductCatalogEngine.ValidateProduct(savedProduct, products); }
                catch { throw; }
                AddProductCategoryIfMissing(savedProduct, mutations, now);
            }
            _sync.CommitBatch(mutations);
        }

        private static void EnsureInventoryOpeningAccounts(IList<JObject> accounts)
        {
            if ((accounts ?? new List<JObject>()).All(a => !String.Equals((string)a["id"], "ACC-ASSET-INV", StringComparison.Ordinal)))
                throw new InvalidOperationException("حساب المخزون 1301 غير موجود أو غير نشط.");
            if ((accounts ?? new List<JObject>()).All(a => !String.Equals((string)a["id"], "ACC-CAP-RETAINED", StringComparison.Ordinal)))
                throw new InvalidOperationException("حساب الأرباح المحتجزة 3104 غير موجود أو غير نشط.");
        }

        private static void EnsureInventoryAdjustmentAccounts(IList<JObject> accounts, IList<LocalMutation> mutations,
            bool canManageAccounts, bool requireRevenue, bool requireExpense)
        {
            var active = accounts ?? new List<JObject>();
            if (active.All(a => String.Equals((string)a["id"], "ACC-ASSET-INV", StringComparison.Ordinal) == false))
                throw new InvalidOperationException("حساب المخزون ACC-ASSET-INV غير موجود أو غير نشط؛ لم يتم تعديل التكلفة.");
            if (requireRevenue && active.All(a => !String.Equals((string)a["id"], "ACC-REV-OTHER", StringComparison.Ordinal)))
            {
                if (!canManageAccounts) throw new UnauthorizedAccessException("إنشاء حساب فائض الجرد يتطلب صلاحية إدارة الحسابات.");
                var account = new JObject { ["id"] = "ACC-REV-OTHER", ["code"] = "4104", ["name"] = "إيرادات أخرى وفائض جرد", ["category"] = "revenue", ["nature"] = "credit", ["active"] = true, ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                mutations.Add(LocalMutation.Upsert("accounts", "ACC-REV-OTHER", account)); active.Add(account);
            }
            if (requireExpense && active.All(a => !String.Equals((string)a["id"], "ACC-EXP-INVADJ", StringComparison.Ordinal)))
            {
                if (!canManageAccounts) throw new UnauthorizedAccessException("إنشاء حساب عجز المخزون يتطلب صلاحية إدارة الحسابات.");
                var account = new JObject { ["id"] = "ACC-EXP-INVADJ", ["code"] = "5210", ["name"] = "خسائر تالف وعجز المخزون", ["category"] = "expense", ["nature"] = "debit", ["active"] = true, ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                mutations.Add(LocalMutation.Upsert("accounts", "ACC-EXP-INVADJ", account)); active.Add(account);
            }
        }

        private static void CopyProductMetadata(JObject source, JObject target)
        {
            foreach (var key in new[] { "id", "code", "barcode", "name", "category", "unit", "purchasePrice", "lastPurchasePrice", "salePrice", "wholesalePrice", "minStock", "description", "updatedAt" })
                target[key] = source[key] == null ? JValue.CreateNull() : source[key].DeepClone();
        }

        private void AddProductCategoryIfMissing(JObject product, IList<LocalMutation> mutations, long now)
        {
            var category = (string)product["category"] ?? "عام";
            if (String.IsNullOrWhiteSpace(category)) category = "عام";
            if (category == "عام") return;
            var store = ReadStore();
            var categories = store["productCategories"] as JArray ?? new JArray("عام");
            if (categories.Any(x => String.Equals(x.ToString(), category, StringComparison.OrdinalIgnoreCase))) return;
            categories.Add(category);
            var deleted = store["deletedProductCategoriesV37"] as JArray ?? new JArray();
            var cleanedDeleted = new JArray(deleted.Where(x => !String.Equals(x.ToString(), category, StringComparison.OrdinalIgnoreCase)));
            mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["productCategories"] = categories, ["deletedProductCategoriesV37"] = cleanedDeleted, ["storeUpdatedAt"] = now }));
        }

        public void SaveProductCategory(string oldName, string newName)
        {
            var clean = (newName ?? String.Empty).Trim();
            if (clean.Length == 0) throw new InvalidOperationException("اسم الفئة مطلوب.");
            var store = ReadStore();
            var categories = store["productCategories"] as JArray ?? new JArray("عام");
            var old = (oldName ?? String.Empty).Trim();
            if (old.Length > 0 && (String.Equals(old, "عام", StringComparison.OrdinalIgnoreCase) || String.Equals(old, "أخرى", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("لا يمكن تغيير الفئتين الأساسيتين عام وأخرى.");
            var duplicate = categories.Any(x => String.Equals(x.ToString().Trim(), clean, StringComparison.OrdinalIgnoreCase) && !String.Equals(x.ToString().Trim(), old, StringComparison.OrdinalIgnoreCase));
            if (duplicate) throw new InvalidOperationException("توجد فئة بالاسم نفسه بالفعل.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (old.Length > 0)
            {
                var found = categories.Any(x => String.Equals(x.ToString().Trim(), old, StringComparison.OrdinalIgnoreCase));
                if (!found) throw new InvalidOperationException("الفئة المراد تعديلها غير موجودة.");
                for (var i = 0; i < categories.Count; i++) if (String.Equals(categories[i].ToString().Trim(), old, StringComparison.OrdinalIgnoreCase)) { categories[i] = clean; break; }
            }
            else if (!categories.Any(x => String.Equals(x.ToString().Trim(), clean, StringComparison.OrdinalIgnoreCase))) categories.Add(clean);
            var deleted = store["deletedProductCategoriesV37"] as JArray ?? new JArray();
            var nextDeleted = new JArray(deleted.Where(x => !String.Equals(x.ToString(), clean, StringComparison.OrdinalIgnoreCase)));
            if (old.Length > 0 && !String.Equals(old, clean, StringComparison.OrdinalIgnoreCase) && !nextDeleted.Any(x => String.Equals(x.ToString(), old, StringComparison.OrdinalIgnoreCase))) nextDeleted.Add(old);
            var mutations = new List<LocalMutation>();
            if (old.Length > 0 && !String.Equals(old, clean, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var product in ReadCollection("products").Where(p => String.Equals((string)p["category"], old, StringComparison.OrdinalIgnoreCase)))
                {
                    product["category"] = clean; product["updatedAt"] = now;
                    mutations.Add(LocalMutation.Upsert("products", (string)product["id"], product));
                }
            }
            mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["productCategories"] = categories, ["deletedProductCategoriesV37"] = nextDeleted, ["storeUpdatedAt"] = now }));
            _sync.CommitBatch(mutations);
        }

        public void DeleteProductCategory(string categoryName)
        {
            var clean = (categoryName ?? String.Empty).Trim();
            if (clean.Length == 0) throw new InvalidOperationException("حدد فئة لحذفها.");
            if (String.Equals(clean, "عام", StringComparison.OrdinalIgnoreCase) || String.Equals(clean, "أخرى", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("لا يمكن حذف الفئتين الأساسيتين عام وأخرى.");
            var store = ReadStore();
            var categories = store["productCategories"] as JArray ?? new JArray("عام");
            if (!categories.Any(x => String.Equals(x.ToString().Trim(), clean, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("الفئة غير موجودة.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var nextCategories = new JArray(categories.Where(x => !String.Equals(x.ToString().Trim(), clean, StringComparison.OrdinalIgnoreCase)));
            if (!nextCategories.Any(x => String.Equals(x.ToString(), "أخرى", StringComparison.OrdinalIgnoreCase))) nextCategories.Add("أخرى");
            var deleted = store["deletedProductCategoriesV37"] as JArray ?? new JArray();
            var nextDeleted = new JArray(deleted.Where(x => !String.Equals(x.ToString(), clean, StringComparison.OrdinalIgnoreCase)));
            nextDeleted.Add(clean);
            var mutations = new List<LocalMutation>();
            foreach (var product in ReadCollection("products").Where(p => String.Equals(((string)p["category"] ?? String.Empty).Trim(), clean, StringComparison.OrdinalIgnoreCase)))
            {
                product["category"] = "أخرى"; product["updatedAt"] = now;
                mutations.Add(LocalMutation.Upsert("products", (string)product["id"], product));
            }
            mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["productCategories"] = nextCategories, ["deletedProductCategoriesV37"] = nextDeleted, ["storeUpdatedAt"] = now }));
            _sync.CommitBatch(mutations);
        }

        public void SaveWarehouse(JObject warehouse)
        {
            if (warehouse == null) throw new InvalidOperationException("بيانات المخزن غير متاحة.");
            var id = (string)warehouse["id"] ?? String.Empty;
            var name = ((string)warehouse["name"] ?? String.Empty).Trim();
            if (id.Length == 0 || name.Length == 0) throw new InvalidOperationException("معرف المخزن واسمه مطلوبان.");
            var warehouses = ReadCollection("warehouses");
            var sameId = warehouses.FirstOrDefault(w => String.Equals((string)w["id"], id, StringComparison.Ordinal));
            if (sameId != null && (MoneyMath.B(sameId, "isDeleted") || MoneyMath.B(sameId, "isArchived")))
                throw new InvalidOperationException("هذا المخزن محذوف أو مؤرشف؛ لا يمكن إحياؤه بمعرف قديم.");
            if (warehouses.Any(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived") && (string)w["id"] != id && String.Equals(((string)w["name"] ?? String.Empty).Trim(), name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("يوجد مخزن آخر بالاسم نفسه.");
            warehouse["name"] = name; warehouse["location"] = ((string)warehouse["location"] ?? String.Empty).Trim();
            warehouse["isDeleted"] = false; warehouse["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("warehouses", id, warehouse) });
        }

        public void SetDefaultWarehouse(string warehouseId)
        {
            var warehouse = ReadCollection("warehouses").FirstOrDefault(w => (string)w["id"] == warehouseId && !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived"));
            if (warehouse == null) throw new InvalidOperationException("المخزن الافتراضي غير موجود أو غير نشط.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var mutations = new List<LocalMutation>
            {
                LocalMutation.Patch("store", "__root__", new JObject { ["defaultWarehouseId"] = warehouseId, ["storeUpdatedAt"] = now })
            };
            foreach (var item in ReadCollection("warehouses"))
            {
                var clone = (JObject)item.DeepClone();
                clone["isDefault"] = String.Equals((string)clone["id"], warehouseId, StringComparison.Ordinal);
                clone["updatedAt"] = now;
                mutations.Add(LocalMutation.Upsert("warehouses", (string)clone["id"], clone));
            }
            _sync.CommitBatch(mutations);
        }

        public void DeleteWarehouse(string warehouseId)
        {
            if (String.IsNullOrWhiteSpace(warehouseId) || warehouseId == "WH-MAIN") throw new InvalidOperationException("لا يمكن حذف المخزن الرئيسي WH-MAIN.");
            var warehouse = ReadCollection("warehouses").FirstOrDefault(w => (string)w["id"] == warehouseId && !MoneyMath.B(w, "isDeleted"));
            if (warehouse == null || MoneyMath.B(warehouse, "isArchived")) throw new InvalidOperationException("المخزن غير موجود أو مؤرشف.");
            if (String.Equals((string)ReadStore()["defaultWarehouseId"], warehouseId, StringComparison.Ordinal))
                throw new InvalidOperationException("لا يمكن حذف المخزن الافتراضي. عيّن مخزناً افتراضياً آخر أولاً.");
            var products = ReadCollection("products");
            if (products.Any(p => Math.Abs(MoneyMath.D(p["warehouseQty"] as JObject ?? new JObject(), warehouseId)) > 0.000001d))
                throw new InvalidOperationException("لا يمكن حذف مخزن يحتوي على أرصدة أصناف؛ انقل الكميات أولاً.");
            if (ReadCollection("invoices").Any(i => !MoneyMath.B(i, "isDeleted") && (string)i["warehouseId"] == warehouseId) ||
                ReadCollection("stockMovements").Any(m => !MoneyMath.B(m, "isDeleted") && (string)m["warehouseId"] == warehouseId) ||
                ReadCollection("stockAdjustments").Any(a => !MoneyMath.B(a, "isDeleted") && (string)a["warehouseId"] == warehouseId))
                throw new InvalidOperationException("لا يمكن حذف مخزن مرتبط بفواتير أو حركات أو تسويات تاريخية؛ اتركه في السجل أو أرشفه.");
            var mutations = new List<LocalMutation>();
            foreach (var product in products)
            {
                var map = product["warehouseQty"] as JObject;
                if (map != null && map.Property(warehouseId) != null)
                {
                    var clone = (JObject)product.DeepClone();
                    ((JObject)clone["warehouseQty"]).Remove(warehouseId); clone["currentQty"] = ((JObject)clone["warehouseQty"]).Properties().Sum(x => MoneyMath.Safe(x.Value));
                    clone["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    mutations.Add(LocalMutation.Upsert("products", (string)clone["id"], clone));
                }
            }
            mutations.Add(LocalMutation.Delete("warehouses", warehouseId));
            _sync.CommitBatch(mutations);
        }

        public void TransferProductStock(string productId, string fromWarehouseId, string toWarehouseId, double quantity, string userName)
        {
            var mutations = ProductCatalogEngine.BuildWarehouseTransfer(productId, fromWarehouseId, toWarehouseId, quantity,
                ReadCollection("products").ToList(), ReadCollection("warehouses").ToList(), ReadStore(), userName);
            _sync.CommitBatch(mutations);
        }

        public void ArchiveProduct(string productId)
        {
            var product = ReadCollection("products").FirstOrDefault(p => String.Equals((string)p["id"], productId, StringComparison.Ordinal) && !MoneyMath.B(p, "isDeleted"));
            if (product == null) throw new InvalidOperationException("الصنف غير موجود أو محذوف.");
            if (MoneyMath.B(product, "isArchived")) throw new InvalidOperationException("الصنف مؤرشف بالفعل.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            product["isArchived"] = true;
            product["isDeleted"] = false;
            product["archivedAt"] = now;
            product["updatedAt"] = now;
            product.Remove("deletedAt");
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("products", productId, product) });
        }

        public void DeleteUnusedProduct(string productId)
        {
            var product = ReadCollection("products").FirstOrDefault(p => String.Equals((string)p["id"], productId, StringComparison.Ordinal));
            if (product == null || MoneyMath.B(product, "isDeleted")) throw new InvalidOperationException("الصنف غير موجود أو محذوف مسبقاً.");
            if (MoneyMath.B(product, "isArchived")) throw new InvalidOperationException("الصنف مؤرشف؛ استعده قبل الحذف أو اتركه في الأرشيف.");
            var warehouseQty = product["warehouseQty"] as JObject;
            var hasStock = Math.Abs(MoneyMath.D(product, "currentQty")) > 0.000001d ||
                (warehouseQty != null && warehouseQty.Properties().Any(x => Math.Abs(MoneyMath.Safe(x.Value)) > 0.000001d));
            var referencedByInvoice = ReadCollection("invoices").Where(i => !MoneyMath.B(i, "isDeleted"))
                .Any(i => (i["items"] as JArray ?? new JArray()).OfType<JObject>().Any(line => String.Equals((string)line["productId"], productId, StringComparison.Ordinal)));
            var usedByComposite = ReadCollection("products").Where(p => !String.Equals((string)p["id"], productId, StringComparison.Ordinal) && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") && MoneyMath.B(p, "isComposite"))
                .Any(p => (p["compositeComponents"] as JArray ?? new JArray()).OfType<JObject>().Any(line => String.Equals((string)line["productId"], productId, StringComparison.Ordinal)));
            var hasMovements = ReadCollection("stockMovements").Any(m => !MoneyMath.B(m, "isDeleted") && String.Equals((string)m["productId"], productId, StringComparison.Ordinal));
            if (hasStock || referencedByInvoice || usedByComposite || hasMovements)
                throw new InvalidOperationException("لا يمكن حذف الصنف لأنه يملك كمية مخزنية أو فواتير أو حركات أو يُستخدم في صنف مركب. استخدم زر أرشفة الصنف للحفاظ على السجل التاريخي.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            product["isDeleted"] = true;
            product["isArchived"] = false;
            product["deletedAt"] = now;
            product["updatedAt"] = now;
            product.Remove("archivedAt");
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("products", productId, product) });
        }

        public void RestoreProduct(string productId)
        {
            var product = ReadCollection("products").FirstOrDefault(p => (string)p["id"] == productId && (MoneyMath.B(p, "isDeleted") || MoneyMath.B(p, "isArchived")));
            if (product == null) throw new InvalidOperationException("الصنف غير موجود في الأرشيف أو سلة المحذوفات.");
            ProductCatalogEngine.ValidateProduct(product, ReadCollection("products"));
            product["isDeleted"] = false;
            product["isArchived"] = false;
            product.Remove("deletedAt");
            product.Remove("archivedAt");
            product["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("products", productId, product) });
        }

        public void SaveCompositeProduct(JObject product)
        {
            if (product == null) throw new InvalidOperationException("بيانات الصنف المركب غير متاحة.");
            var products = ReadCollection("products").ToList();
            var id = (string)product["id"] ?? String.Empty;
            if (String.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("معرف الصنف المركب مطلوب.");
            var anyExisting = products.FirstOrDefault(p => String.Equals((string)p["id"], id, StringComparison.Ordinal));
            if (anyExisting != null && (MoneyMath.B(anyExisting, "isDeleted") || MoneyMath.B(anyExisting, "isArchived")))
                throw new InvalidOperationException("الصنف المحذوف أو المؤرشف لا يمكن إحياؤه من محرر الأصناف المركبة.");
            var existing = anyExisting;
            if (existing != null && !MoneyMath.B(existing, "isComposite"))
            {
                var usedByComposite = products.Where(p => (string)p["id"] != id && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") && MoneyMath.B(p, "isComposite"))
                    .Any(p => (p["compositeComponents"] as JArray ?? new JArray()).OfType<JObject>().Any(c => String.Equals((string)c["productId"], id, StringComparison.Ordinal)));
                if (usedByComposite) throw new InvalidOperationException("لا يمكن تحويل صنف أساسي مستخدم كمكون في صنف مركّب إلى صنف مركّب آخر.");
                var hasStock = Math.Abs(MoneyMath.D(existing, "currentQty")) > 0.000001d;
                var hasInvoiceHistory = ReadCollection("invoices").Where(i => !MoneyMath.B(i, "isDeleted")).Any(i => (i["items"] as JArray ?? new JArray()).OfType<JObject>().Any(line => String.Equals((string)line["productId"], id, StringComparison.Ordinal)));
                var hasMovements = ReadCollection("stockMovements").Any(m => !MoneyMath.B(m, "isDeleted") && String.Equals((string)m["productId"], id, StringComparison.Ordinal));
                if (hasStock || hasInvoiceHistory || hasMovements)
                    throw new InvalidOperationException("لا يمكن تحويل صنف أساسي إلى مركب بعد وجود مخزون أو فواتير أو حركات تاريخية؛ أنشئ صنفاً مركباً جديداً للحفاظ على السجلات.");
            }
            var error = CompositeProductEngine.ValidateComponents(product["compositeComponents"] as JArray, products, id);
            if (!String.IsNullOrWhiteSpace(error)) throw new InvalidOperationException(error);
            product["isComposite"] = true; product["currentQty"] = 0d; product["warehouseQty"] = new JObject();
            product["avgCost"] = CompositeProductEngine.ResolveCost(product, products, ReadStore());
            product["purchasePrice"] = MoneyMath.D(product, "avgCost");
            product["isDeleted"] = false; product["isArchived"] = false; product["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (String.IsNullOrWhiteSpace((string)product["code"])) product["code"] = ProductCatalogEngine.GenerateNextCode(products);
            ProductCatalogEngine.ValidateProduct(product, products);
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("products", id, product) };
            AddProductCategoryIfMissing(product, mutations, Convert.ToInt64(MoneyMath.D(product, "updatedAt")));
            _sync.CommitBatch(mutations);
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
            if (!String.IsNullOrWhiteSpace(id) && existing == null) throw new InvalidOperationException("قيد اليومية المطلوب تعديله غير موجود؛ لم يتم إنشاء سجل بديل بالمعرف نفسه.");
            if (existing != null && (MoneyMath.B(existing, "isDeleted") || MoneyMath.B(existing, "isArchived"))) throw new InvalidOperationException("قيد اليومية محذوف أو مؤرشف؛ لا يمكن إحياؤه من محرر اليومية.");
            if (existing != null) EnsureMutationDateAllowed((string)existing["date"] ?? String.Empty, "تعديل قيد اليومية");
            var entry = DailyJournalEntryEngine.Build(id, name, amount, date, time, details, existing);
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("dailyJournalEntries", (string)entry["id"], entry) });
            return entry;
        }

        public void SettleDailyJournalEntry(string id)
        {
            var entry = ReadCollection("dailyJournalEntries").FirstOrDefault(x => (string)x["id"] == id);
            if (entry == null || MoneyMath.B(entry, "isDeleted") || MoneyMath.B(entry, "isArchived")) throw new InvalidOperationException("قيد اليومية غير موجود أو محذوف أو مؤرشف.");
            EnsureMutationDateAllowed((string)entry["date"] ?? String.Empty, "تسديد قيد اليومية");
            var updated = DailyJournalEntryEngine.Settle(entry);
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("dailyJournalEntries", id, updated) });
        }

        public void ArchiveDailyJournalEntry(string id)
        {
            var entry = ReadCollection("dailyJournalEntries").FirstOrDefault(x => (string)x["id"] == id);
            if (entry == null || MoneyMath.B(entry, "isDeleted") || MoneyMath.B(entry, "isArchived")) throw new InvalidOperationException("قيد اليومية غير موجود أو محذوف أو مؤرشف.");
            EnsureMutationDateAllowed((string)entry["date"] ?? String.Empty, "أرشفة قيد اليومية");
            var updated = DailyJournalEntryEngine.Archive(entry);
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("dailyJournalEntries", id, updated) });
        }

        public void DeleteDailyJournalEntry(string id)
        {
            var entry = ReadCollection("dailyJournalEntries").FirstOrDefault(x => (string)x["id"] == id);
            if (entry == null || MoneyMath.B(entry, "isDeleted") || MoneyMath.B(entry, "isArchived")) throw new InvalidOperationException("قيد اليومية غير موجود أو محذوف أو مؤرشف.");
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
            var openingTransactions = transactions.Where(t => String.CompareOrdinal(ServiceDailyInvoiceEngine.NormalizeDate((string)t["date"]), normalizedDate) < 0).ToList();
            var openingBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, openingTransactions);
            double openingBalance;
            if (!openingBalances.TryGetValue(cashId, out openingBalance)) openingBalance = MoneyMath.D(cash, "openingBalance");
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
            var alreadyClosed = ReadCollection("dailyClosings").Any(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && String.Equals((string)x["cashboxId"] ?? String.Empty, cashId, StringComparison.Ordinal) && ServiceDailyInvoiceEngine.NormalizeDate((string)x["date"]) == normalizedDate);
            return new JObject {
                ["date"] = normalizedDate, ["cashboxId"] = cashId, ["cashboxName"] = (string)cash["name"] ?? "الصندوق النقدي",
                ["openingCashBalance"] = MoneyMath.Round((decimal)openingBalance),
                ["bookBalance"] = MoneyMath.Round((decimal)book),
                ["actualBalance"] = MoneyMath.Round((decimal)book), ["difference"] = 0d,
                ["totalReceipts"] = MoneyMath.Round((decimal)receipts), ["totalPayments"] = MoneyMath.Round((decimal)payments),
                ["dayTransactionCount"] = dayTransactions.Count, ["alreadyClosed"] = alreadyClosed
            };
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
            var baseCloseId = "DCL-" + (string)preview["date"];
            // Never reuse an archived/deleted closing ID: an UPSERT with that ID would
            // accidentally resurrect its old record and linked settlement transaction.
            var closeId = baseCloseId;
            var existingBase = ReadCollection("dailyClosings").FirstOrDefault(x => String.Equals((string)x["id"], baseCloseId, StringComparison.Ordinal));
            var deletedClosingIds = store["deletedClosingIdsV37"] as JArray ?? new JArray();
            var wasDeleted = deletedClosingIds.Any(x => String.Equals(x.ToString(), baseCloseId, StringComparison.Ordinal));
            if (existingBase != null || wasDeleted)
                closeId = baseCloseId + "-" + now.ToString(CultureInfo.InvariantCulture);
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
            var close = new JObject {
                ["id"] = closeId, ["number"] = closeId, ["date"] = preview["date"], ["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                ["cashboxId"] = cashId, ["cashboxName"] = preview["cashboxName"],
                ["openingCashBalance"] = preview["openingCashBalance"], ["systemCashBalance"] = expected, ["bookBalance"] = expected,
                ["actualCashBalance"] = MoneyMath.Round((decimal)actualBalance), ["actualCashCounted"] = MoneyMath.Round((decimal)actualBalance),
                ["difference"] = difference, ["differenceAmount"] = Math.Abs(difference),
                ["surplusAmount"] = Math.Max(0d, difference), ["deficitAmount"] = Math.Max(0d, -difference),
                ["totalReceipts"] = preview["totalReceipts"], ["totalPayments"] = preview["totalPayments"],
                ["dayTransactionCount"] = preview["dayTransactionCount"],
                ["notes"] = (notes ?? String.Empty).Trim(), ["settlementTxId"] = transactionId, ["transferTxId"] = JValue.CreateNull(),
                ["createdBy"] = userName ?? String.Empty, ["closedAt"] = now, ["createdAtTimestamp"] = now,
                ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now
            };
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
            var invoiceId = (string)invoice["id"] ?? String.Empty;
            var currentInvoice = ReadCollection("invoices").FirstOrDefault(x => String.Equals((string)x["id"], invoiceId, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted"));
            if (currentInvoice == null) throw new InvalidOperationException("الفاتورة الأصلية محذوفة أو غير موجودة؛ أعد تحميل السجل قبل المرتجع.");
            EnsureMutationDateAllowed((string)currentInvoice["date"] ?? String.Empty, "إرجاع فاتورة من فترة مغلقة");
            EnsureMutationDateAllowed(DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "ترحيل مرتجع جديد");
            var mutations = InvoiceReturnEngine.Build(currentInvoice, requestedQuantities,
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
            updated["archivedAt"] = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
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
            if (MoneyMath.B(transaction, "isArchived")) throw new InvalidOperationException("الحركة مؤرشفة ولا يمكن حذفها من هنا.");
            if (!String.IsNullOrWhiteSpace((string)transaction["invoiceId"])) throw new InvalidOperationException("هذه الحركة مرتبطة بفاتورة؛ افتح الفاتورة لتعديلها أو حذفها حتى لا يختل المخزون.");
            if (!String.IsNullOrWhiteSpace((string)transaction["dailyClosingId"])) throw new InvalidOperationException("قيد إغلاق اليومية محمي؛ افتح محضر الإغلاق لمراجعته.");
            var type = (string)transaction["type"] ?? "";
            if (type == "opening" || type == "opening_balance") throw new InvalidOperationException("قيد الرصيد الافتتاحي محمي. استخدم قيد تسوية متوازناً بدلاً من حذفه.");
            if (!String.Equals(type, "manual_journal", StringComparison.OrdinalIgnoreCase) && !IsEditablePartyVoucherType(type))
                throw new InvalidOperationException("هذا القيد صادر عن مصدر آخر ولا يمكن حذفه من كشف الحساب.");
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
            if (String.Equals((string)quotation["status"], "converted", StringComparison.OrdinalIgnoreCase) || !String.IsNullOrWhiteSpace((string)quotation["convertedInvoiceId"]))
                throw new InvalidOperationException("عرض السعر تم تحويله إلى فاتورة؛ لا يمكن حذف سجل التحويل المرتبط به.");
            var updated = (JObject)quotation.DeepClone();
            updated["isDeleted"] = true; updated["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("quotations", id, updated) });
        }


        public JObject ConvertQuotationToInvoice(string quotationId, string userName)
        {
            if (String.IsNullOrWhiteSpace(quotationId)) throw new ArgumentException("معرف عرض السعر مطلوب.", "quotationId");
            var quotation = ReadCollection("quotations").FirstOrDefault(x => String.Equals((string)x["id"], quotationId, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted"));
            if (quotation == null) throw new InvalidOperationException("عرض السعر غير موجود أو محذوف.");
            if (String.Equals((string)quotation["status"], "converted", StringComparison.OrdinalIgnoreCase) || !String.IsNullOrWhiteSpace((string)quotation["convertedInvoiceId"]))
                throw new InvalidOperationException("تم تحويل عرض السعر مسبقاً إلى فاتورة.");
            EnsureDefaultStructures();
            var store = ReadStore() ?? new JObject();
            var partyId = (string)quotation["partyId"] ?? "ACC-CUST-CASH";
            if (String.IsNullOrWhiteSpace(partyId)) partyId = "ACC-CUST-CASH";
            var cashId = (string)store["defaultCashboxId"] ?? "ACC-CASH-MAIN";
            var warehouseId = (string)store["defaultWarehouseId"] ?? "WH-MAIN";
            EnsureMutationDateAllowed(DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "تحويل عرض السعر إلى فاتورة");
            var draft = new JObject
            {
                ["kind"] = "sale", ["paymentMethod"] = "cash", ["partyId"] = partyId,
                ["receiveAccountId"] = cashId, ["warehouseId"] = warehouseId,
                ["date"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["discount"] = 0d, ["tax"] = 0d, ["paidAmount"] = 0d,
                ["isWholesaleSaleV31"] = MoneyMath.B(quotation, "isWholesaleSaleV31"),
                ["notes"] = "تحويل من عرض السعر " + ((string)quotation["number"] ?? quotationId) + (String.IsNullOrWhiteSpace((string)quotation["notes"]) ? "" : " • " + (string)quotation["notes"]),
                ["items"] = quotation["items"] == null ? new JArray() : quotation["items"].DeepClone()
            };
            var result = InvoicePostingEngine.Build(draft, null, ReadCollection("accounts"), ReadCollection("products"),
                ReadCollection("warehouses"), ReadCollection("invoices"), ReadCollection("stockMovements"), store, userName, null);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var converted = (JObject)quotation.DeepClone();
            converted["status"] = "converted";
            converted["convertedInvoiceId"] = (string)result.Invoice["id"];
            converted["convertedInvoiceNumber"] = (string)result.Invoice["number"];
            converted["convertedAt"] = now;
            converted["updatedAt"] = now;
            var mutations = new List<LocalMutation>(result.Mutations);
            mutations.Add(LocalMutation.Upsert("quotations", quotationId, converted));
            _sync.CommitBatch(mutations);
            return result.Invoice;
        }

        public void SaveQuotation(JObject quotation)
        {
            if (quotation == null) throw new ArgumentNullException("quotation");
            var items = quotation["items"] as JArray;
            if (items == null || items.Count == 0) throw new InvalidOperationException("أضف بنداً واحداً على الأقل لعرض السعر.");
            var dateText = (string)quotation["date"] ?? DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            DateTime parsedDate;
            if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedDate)) throw new InvalidOperationException("تاريخ عرض السعر غير صالح.");
            var validUntilText = (string)quotation["validUntil"] ?? dateText;
            DateTime validUntil;
            if (!DateTime.TryParseExact(validUntilText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out validUntil) || validUntil.Date < parsedDate.Date)
                throw new InvalidOperationException("تاريخ انتهاء عرض السعر غير صالح أو يسبق تاريخ الإصدار.");
            EnsureMutationDateAllowed(dateText, "حفظ عرض السعر");
            var id = quotation["id"] == null ? "QUO-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) : quotation["id"].ToString();
            var store = ReadStore() ?? new JObject();
            var isNewQuotation = quotation["id"] == null || !ReadCollection("quotations").Any(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            var current = ReadCollection("quotations").FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (current != null && MoneyMath.B(current, "isDeleted")) throw new InvalidOperationException("عرض السعر محذوف منطقياً؛ لا يمكن إحياؤه من محرر مفتوح.");
            if (current != null && String.Equals((string)current["status"], "converted", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("تم تحويل عرض السعر إلى فاتورة؛ لا يمكن تعديله بعد التحويل.");
            var productIds = new HashSet<string>(ReadCollection("products").Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived")).Select(p => (string)p["id"] ?? String.Empty), StringComparer.Ordinal);
            var number = ((string)quotation["number"] ?? String.Empty).Trim();
            var nextQuotationNum = (int)MoneyMath.D(store, "nextQuotationNum");
            if (number.Length == 0) number = "QUO-" + Math.Max(1, nextQuotationNum).ToString("0000", CultureInfo.InvariantCulture);
            if (ReadCollection("quotations").Any(x => !String.Equals((string)x["id"], id, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted") && String.Equals((string)x["number"], number, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("رقم عرض السعر مستخدم بالفعل: " + number);
            var partyId = (string)quotation["partyId"] ?? String.Empty;
            if (!String.IsNullOrWhiteSpace(partyId) && !ReadCollection("accounts").Any(a => String.Equals((string)a["id"], partyId, StringComparison.Ordinal) && String.Equals((string)a["category"], "customer", StringComparison.Ordinal) && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")))
                throw new InvalidOperationException("العميل المحدد في عرض السعر غير موجود أو غير نشط.");
            var normalizedItems = new JArray();
            decimal quotationSubtotal = 0m;
            foreach (var token in items)
            {
                var item = token as JObject;
                if (item == null) throw new InvalidOperationException("يوجد بند غير صالح في عرض السعر؛ راجع الاسم والكمية والسعر والخصم.");
                var itemName = ((string)item["name"] ?? String.Empty).Trim();
                var qty = MoneyMath.D(item, "qty");
                var price = MoneyMath.D(item, "price");
                var lineDiscount = MoneyMath.D(item, "discount");
                if (itemName.Length == 0 || qty <= 0d || price < 0d || lineDiscount < 0d ||
                    Double.IsNaN(qty) || Double.IsInfinity(qty) || Double.IsNaN(price) || Double.IsInfinity(price) ||
                    Double.IsNaN(lineDiscount) || Double.IsInfinity(lineDiscount) ||
                    lineDiscount > qty * price + 0.000001d || Double.IsInfinity(qty * price))
                    throw new InvalidOperationException("يوجد بند غير صالح في عرض السعر؛ راجع الاسم والكمية والسعر والخصم.");
                var productId = (string)item["productId"] ?? String.Empty;
                if (productId.Length == 0 || !productIds.Contains(productId)) throw new InvalidOperationException("أحد أصناف عرض السعر غير مرتبط بصنف نشط أو أن الصنف محذوف: " + itemName);
                var normalizedItem = (JObject)item.DeepClone();
                var lineTotal = MoneyMath.Round((decimal)(qty * price - lineDiscount));
                normalizedItem["name"] = itemName;
                normalizedItem["qty"] = qty;
                normalizedItem["price"] = price;
                normalizedItem["discount"] = lineDiscount;
                normalizedItem["total"] = lineTotal;
                normalizedItems.Add(normalizedItem);
                quotationSubtotal += lineTotal;
            }
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            quotation["date"] = dateText; quotation["validUntil"] = validUntilText;
            quotation["items"] = normalizedItems;
            quotation["subtotal"] = MoneyMath.Round(quotationSubtotal);
            quotation["total"] = MoneyMath.Round(quotationSubtotal);
            var originalCreatedAt = current == null ? 0d : MoneyMath.D(current, "createdAt");
            if (originalCreatedAt <= 0d && current != null) originalCreatedAt = MoneyMath.D(current, "updatedAt");
            quotation["createdAt"] = current == null ? now : (originalCreatedAt > 0d ? originalCreatedAt : now);
            quotation["createdBy"] = current == null ? ((string)quotation["createdBy"] ?? String.Empty) : ((string)current["createdBy"] ?? (string)quotation["createdBy"] ?? String.Empty);
            quotation["id"] = id; quotation["number"] = number; quotation["isDeleted"] = false; quotation["updatedAt"] = now;
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("quotations", id, quotation) };
            if (isNewQuotation) mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["nextQuotationNum"] = Math.Max(1, nextQuotationNum) + 1, ["storeUpdatedAt"] = now }));
            _sync.CommitBatch(mutations);
        }
    }
}
