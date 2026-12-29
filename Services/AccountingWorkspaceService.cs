using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Infrastructure;

namespace Rashidi.Accountant.Windows.Services
{
    /// <summary>Coordinates local accounting mutations and their Firebase outbox entries.</summary>
    public sealed class AccountingWorkspaceService
    {
        private readonly CloudSyncService _sync;
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        public AccountingWorkspaceService(CloudSyncService sync) { _sync = sync ?? throw new ArgumentNullException("sync"); }

        private T WithWriteLock<T>(Func<T> action)
        {
            _writeLock.Wait();
            try { return action(); }
            finally { _writeLock.Release(); }
        }

        private void WithWriteLock(Action action)
        {
            _writeLock.Wait();
            try { action(); }
            finally { _writeLock.Release(); }
        }

        private async Task RunLockedAsync(Action action)
        {
            await _writeLock.WaitAsync().ConfigureAwait(false);
            try { await Task.Run(action).ConfigureAwait(false); }
            finally { _writeLock.Release(); }
        }

        private async Task<T> RunLockedAsync<T>(Func<T> action)
        {
            await _writeLock.WaitAsync().ConfigureAwait(false);
            try { return await Task.Run(action).ConfigureAwait(false); }
            finally { _writeLock.Release(); }
        }

        public JObject ReadStore()
        {
            var raw = _sync.GetNode("store", "__root__");
            if (String.IsNullOrWhiteSpace(raw)) return new JObject();
            try { return JObject.Parse(raw); }
            catch (Exception ex) { throw new InvalidOperationException("تعذرت قراءة بيانات المتجر المحلية (store/__root__) بسبب JSON تالف؛ أوقفنا العملية لحماية الأرصدة والإقفال.", ex); }
        }
        public IList<JObject> ReadCollection(string name)
        {
            var rows = _sync.GetCollection(name);
            var parsed = new List<JObject>(rows.Count);
            foreach (var pair in rows)
            {
                if (String.IsNullOrWhiteSpace(pair.Value)) continue;
                try { parsed.Add(JObject.Parse(pair.Value)); }
                catch (Exception ex) { throw new InvalidOperationException("بيانات JSON محلية تالفة في المجموعة " + name + " والمعرف " + pair.Key + "؛ أوقفنا العملية لحماية البيانات.", ex); }
            }
            return parsed;
        }
        /// <summary>
        /// Reads the store root and all requested collections in one SQLite SELECT. This prevents
        /// accounting decisions from mixing a store configuration read taken before a concurrent
        /// local mutation with collection rows read after that mutation.
        /// </summary>
        public AccountingWorkspaceReadSnapshot ReadWorkspaceSnapshot(params string[] names)
        {
            var requested = (names ?? new string[0]).Where(x => !String.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal).ToList();
            var allNames = requested.Concat(new[] { "store" }).Distinct(StringComparer.Ordinal).ToArray();
            var raw = _sync.GetCollections(allNames);
            var collections = new Dictionary<string, IList<JObject>>(StringComparer.Ordinal);
            foreach (var name in requested)
            {
                Dictionary<string, string> rows;
                if (!raw.TryGetValue(name, out rows)) rows = new Dictionary<string, string>(StringComparer.Ordinal);
                var parsed = new List<JObject>(rows.Count);
                foreach (var value in rows.Values)
                {
                    if (String.IsNullOrWhiteSpace(value)) continue;
                    try { parsed.Add(JObject.Parse(value)); }
                    catch (Exception ex) { throw new InvalidOperationException("بيانات JSON محلية تالفة في المجموعة " + name + "؛ أوقفنا العملية لمنع احتساب أرصدة ناقصة.", ex); }
                }
                collections[name] = parsed;
            }
            JObject store = new JObject();
            Dictionary<string, string> storeRows;
            if (raw.TryGetValue("store", out storeRows))
            {
                string storeJson;
                if (storeRows.TryGetValue("__root__", out storeJson))
                {
                    if (!String.IsNullOrWhiteSpace(storeJson))
                    {
                        try { store = JObject.Parse(storeJson); }
                        catch (Exception ex) { throw new InvalidOperationException("بيانات JSON محلية تالفة في store/__root__؛ أوقفنا العملية.", ex); }
                    }
                }
            }
            return new AccountingWorkspaceReadSnapshot(store, collections);
        }

        /// <summary>Parses multiple SQLite collections from one read snapshot; intended for posting engines.</summary>
        public IDictionary<string, IList<JObject>> ReadCollections(params string[] names)
        {
            var requested = (names ?? new string[0])
                .Where(x => !String.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var raw = _sync.GetCollections(requested);
            var result = new Dictionary<string, IList<JObject>>(StringComparer.Ordinal);
            foreach (var name in requested)
            {
                Dictionary<string, string> rows;
                if (!raw.TryGetValue(name, out rows)) rows = new Dictionary<string, string>(StringComparer.Ordinal);
                var parsed = new List<JObject>(rows.Count);
                foreach (var value in rows.Values)
                {
                    if (String.IsNullOrWhiteSpace(value)) continue;
                    try { var node = JObject.Parse(value); parsed.Add(node); }
                    catch (Exception ex) { throw new InvalidOperationException("بيانات JSON محلية تالفة في المجموعة " + name + "؛ أوقفنا العملية.", ex); }
                }
                result[name] = parsed;
            }
            return result;
        }

        private static string NormalizeRequiredMutationDate(string value, string operation)
        {
            var raw = (value ?? String.Empty).Trim();
            if (raw.Length == 0) throw new InvalidOperationException("تعذر " + operation + " لأن التاريخ فارغ أو غير محدد.");
            var chars = raw.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (chars[i] >= '\u0660' && chars[i] <= '\u0669') chars[i] = (char)('0' + chars[i] - '\u0660');
                else if (chars[i] >= '\u06F0' && chars[i] <= '\u06F9') chars[i] = (char)('0' + chars[i] - '\u06F0');
            }
            var normalized = new string(chars);
            var timeSeparator = normalized.IndexOf(' ');
            if (timeSeparator >= 0) normalized = normalized.Substring(0, timeSeparator);
            normalized = normalized.Replace('/', '-').Trim();
            DateTime parsed;
            var formats = new[] { "yyyy-MM-dd", "yyyy-M-d", "dd-MM-yyyy", "d-M-yyyy" };
            if (!DateTime.TryParseExact(normalized, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                throw new InvalidOperationException("تعذر " + operation + " لأن التاريخ غير صالح: " + raw + ".");
            return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        private void EnsureMutationDateAllowed(string date, string operation)
        {
            EnsureMutationDateAllowed(date, operation, ReadStore());
        }

        private static void EnsureMutationDateAllowed(string date, string operation, JObject store)
        {
            // A corrupt/empty date must never normalize to Today and bypass an annual lock.
            var normalizedDate = NormalizeRequiredMutationDate(date, operation ?? "تعديل البيانات");
            var boundary = (string)(store == null ? null : store["closedUpToDate"]) ?? String.Empty;
            if (AnnualClosingEngine.IsMutationDateLocked(normalizedDate, boundary))
                throw new InvalidOperationException("الفترة حتى " + boundary + " مغلقة سنوياً؛ لا يمكن " + (operation ?? "تعديل البيانات") + " بتاريخ " + normalizedDate + ". راجع الأرشيف السنوي.");
        }

        /// <summary>Seeds a new room and repairs missing invoice-critical defaults in partially initialized rooms.</summary>
        public bool EnsureDefaultStructures()
        {
            return WithWriteLock(() => EnsureDefaultStructuresCore());
        }

        private bool EnsureDefaultStructuresCore()
        {
            var defaultsSnapshot = ReadWorkspaceSnapshot("accounts", "warehouses");
            var accounts = defaultsSnapshot.Collections["accounts"];
            var warehouses = defaultsSnapshot.Collections["warehouses"];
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
                var activeCustomer = accounts.FirstOrDefault(a => ((string)a["category"] == "customer" || (string)a["category"] == "customers") && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"));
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
                var store = defaultsSnapshot.Store;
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
            WithWriteLock(() => SaveCustomAccountCategoryCore(category));
        }

        private void SaveCustomAccountCategoryCore(JObject category)
        {
            if (category == null) throw new ArgumentNullException("category");
            category = (JObject)category.DeepClone();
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
            WithWriteLock(() => SetCustomAccountCategoryArchivedCore(categoryId, archived));
        }

        private void SetCustomAccountCategoryArchivedCore(string categoryId, bool archived)
        {
            if (String.IsNullOrWhiteSpace(categoryId)) throw new ArgumentException("معرف التصنيف مطلوب.", "categoryId");
            var store = ReadStore(); var categories = store["customAccountCategories"] as JArray ?? new JArray();
            var target = categories.OfType<JObject>().FirstOrDefault(x => (string)x["id"] == categoryId);
            if (target == null) throw new InvalidOperationException("التصنيف المخصص غير موجود.");
            var nowCategory = FirebaseRestClient.TrustedServerNowMs();
            target["isArchived"] = archived; target["updatedAt"] = nowCategory;
            _sync.QueueStorePatch(new JObject { ["customAccountCategories"] = categories, ["storeUpdatedAt"] = nowCategory });
        }

        public void DeleteCustomAccountCategory(string categoryId)
        {
            WithWriteLock(() => DeleteCustomAccountCategoryCore(categoryId));
        }

        private void DeleteCustomAccountCategoryCore(string categoryId)
        {
            if (String.IsNullOrWhiteSpace(categoryId)) throw new ArgumentException("معرف التصنيف مطلوب.", "categoryId");
            var catSnapshot = ReadWorkspaceSnapshot("accounts");
            var store = catSnapshot.Store; var categories = store["customAccountCategories"] as JArray ?? new JArray();
            var target = categories.OfType<JObject>().FirstOrDefault(x => (string)x["id"] == categoryId);
            if (target == null) throw new InvalidOperationException("التصنيف المخصص غير موجود.");
            var fallback = String.Equals((string)target["nature"], "credit", StringComparison.OrdinalIgnoreCase) ? "supplier" : "customer";
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var mutations = new List<LocalMutation>();
            foreach (var account in catSnapshot.Collections["accounts"].Where(x => (string)x["category"] == categoryId && !MoneyMath.B(x, "isDeleted")))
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

        public InvoicePostingResult SaveInvoice(JObject draft, string editInvoiceId, IEnumerable<JObject> supplementalProducts, string newCategory, string userName, bool allowFloatingQuickSaleAppend = false)
        {
            return WithWriteLock(() => SaveInvoiceCore(draft, editInvoiceId, supplementalProducts, newCategory, userName, allowFloatingQuickSaleAppend));
        }

        private InvoicePostingResult SaveInvoiceCore(JObject draft, string editInvoiceId, IEnumerable<JObject> supplementalProducts, string newCategory, string userName, bool allowFloatingQuickSaleAppend)
        {
            if (draft == null) throw new ArgumentNullException("draft");
            var workspaceSnapshot = ReadWorkspaceSnapshot("accounts", "products", "warehouses", "invoices", "stockMovements", "stockAdjustments", "transactions", "dailyClosings");
            var storeSnapshot = workspaceSnapshot.Store;
            var snapshot = workspaceSnapshot.Collections;
            EnsureMutationDateAllowed((string)draft["date"] ?? String.Empty, "حفظ الفاتورة", storeSnapshot);
            if (!_sync.IsOwnerSession)
            {
                var rawDraftKind = (string)draft["kind"] ?? "sale";
                var draftKind = String.Equals(rawDraftKind, "purchase", StringComparison.OrdinalIgnoreCase) ? "purchase"
                    : String.Equals(rawDraftKind, "sale_return", StringComparison.OrdinalIgnoreCase) ? "sale_return"
                    : String.Equals(rawDraftKind, "purchase_return", StringComparison.OrdinalIgnoreCase) ? "purchase_return" : "sale";
                var isEditingInvoice = !String.IsNullOrWhiteSpace(editInvoiceId);
                var isWholesaleDraft = MoneyMath.B(draft, "isWholesaleSaleV31");
                var originalForAuth = isEditingInvoice ? snapshot["invoices"].FirstOrDefault(x => String.Equals((string)x["id"], editInvoiceId, StringComparison.Ordinal)) : null;
                var isWholesaleExisting = originalForAuth != null && MoneyMath.B(originalForAuth, "isWholesaleSaleV31");
                if (draftKind == "purchase")
                {
                    if (isEditingInvoice ? !_sync.HasPermission("edit_delete_purchases") : !(_sync.HasPermission("create_purchases") || _sync.HasPermission("edit_delete_purchases")))
                        throw new UnauthorizedAccessException("لا تملك صلاحية " + (isEditingInvoice ? "تعديل" : "إنشاء") + " فاتورة مشتريات.");
                }
                else if (draftKind == "sale_return" || draftKind == "purchase_return")
                {
                    if (!_sync.HasPermission("manage_returns"))
                        throw new UnauthorizedAccessException("لا تملك صلاحية إدارة المرتجعات.");
                }
                else
                {
                    bool allowed = isEditingInvoice
                        ? (_sync.HasPermission("edit_delete_sales") ||
                           (allowFloatingQuickSaleAppend && _sync.HasPermission("create_sales")) ||
                           (isWholesaleExisting && isWholesaleDraft && _sync.HasPermission("manage_wholesale_sales")))
                        : (_sync.HasPermission("create_sales") || _sync.HasPermission("edit_delete_sales") || (isWholesaleDraft && _sync.HasPermission("manage_wholesale_sales")));
                    if (!allowed)
                        throw new UnauthorizedAccessException("لا تملك صلاحية " + (isEditingInvoice ? "تعديل" : "إنشاء") + " فاتورة مبيعات.");
                }
            }
            var invoices = snapshot["invoices"];
            string oldInvoiceDate = null;
            if (!String.IsNullOrWhiteSpace(editInvoiceId))
            {
                var original = invoices.FirstOrDefault(x => (string)x["id"] == editInvoiceId);
                if (original != null)
                {
                    oldInvoiceDate = ServiceDailyInvoiceEngine.NormalizeDate((string)original["date"] ?? String.Empty);
                    EnsureMutationDateAllowed((string)original["date"] ?? String.Empty, "تعديل الفاتورة", storeSnapshot);
                }
            }
            var result = InvoicePostingEngine.Build(draft, editInvoiceId,
                snapshot["accounts"], snapshot["products"], snapshot["warehouses"],
                invoices, snapshot["stockMovements"], storeSnapshot, userName, supplementalProducts,
                allowFloatingQuickSaleAppend, _sync.HasPermission("manage_products"), _sync.IsOwnerSession, snapshot["transactions"], snapshot["stockAdjustments"]);
            if (!String.IsNullOrWhiteSpace(newCategory))
            {
                var cats = storeSnapshot["productCategories"] as JArray ?? new JArray();
                if (!cats.Any(x => String.Equals(x.ToString(), newCategory.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    cats.Add(newCategory.Trim());
                    var catPatch = new JObject { ["productCategories"] = cats, ["storeUpdatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                    result.Mutations.Add(_sync.IsOwnerSession
                        ? LocalMutation.Patch("store", "__root__", catPatch)
                        : LocalMutation.PatchLocalOnly("store", "__root__", catPatch));
                }
            }
            var invRefreshNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var newInvoiceDate = ServiceDailyInvoiceEngine.NormalizeDate((string)result.Invoice["date"] ?? String.Empty);
            if (!String.IsNullOrWhiteSpace(oldInvoiceDate) && !String.Equals(oldInvoiceDate, newInvoiceDate, StringComparison.Ordinal))
                result.Mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(oldInvoiceDate, result.Mutations, invRefreshNow, snapshot, storeSnapshot));
            if (!String.IsNullOrWhiteSpace(newInvoiceDate))
                result.Mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(newInvoiceDate, result.Mutations, invRefreshNow, snapshot, storeSnapshot));
            _sync.CommitBatch(result.Mutations);
            return result;
        }

        /// <summary>
        /// Adds the complete basket to the single cash-sale invoice reserved for the floating quick-sale tool.
        /// Existing invoice rows and point-in-time costs remain unchanged; only newly added stock requirements are posted.
        /// The entire invoice, journal and stock mutation is committed as one local/outbox batch.
        /// </summary>
        public InvoicePostingResult AppendFloatingQuickSaleItems(JArray incomingItems, string userName, string preferredCashboxId, string preferredWarehouseId)
        {
            return WithWriteLock(() => AppendFloatingQuickSaleItemsCore(incomingItems, userName, preferredCashboxId, preferredWarehouseId));
        }

        private InvoicePostingResult AppendFloatingQuickSaleItemsCore(JArray incomingItems, string userName, string preferredCashboxId, string preferredWarehouseId)
        {
            var date = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (incomingItems == null || incomingItems.Count == 0)
                throw new InvalidOperationException("أضف صنفاً واحداً على الأقل.");

            var workspaceSnapshot = ReadWorkspaceSnapshot("dailyClosings", "invoices", "products", "accounts", "warehouses");
            var snapshot = workspaceSnapshot.Collections;
            var store = workspaceSnapshot.Store;
            EnsureMutationDateAllowed(date, "تسجيل البيع السريع", store);
            var dailyClosings = snapshot["dailyClosings"];
            if (dailyClosings.Any(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") &&
                NormalizeQuickSaleDate((string)x["date"]) == date))
                throw new InvalidOperationException("تم إغلاق اليومية لهذا التاريخ؛ لا يمكن الإضافة إلى فاتورة البيع السريع الموحدة.");

            const string marker = "بيع سريع موحد عبر الاختصار العائم:";
            var invoices = snapshot["invoices"];
            var markedToday = invoices.Where(x => String.Equals((string)x["kind"], "sale", StringComparison.Ordinal) &&
                NormalizeQuickSaleDate((string)x["date"]) == date &&
                ((string)x["notes"] ?? String.Empty).StartsWith(marker, StringComparison.Ordinal) &&
                !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived")).ToList();

            // مطابقة الأندرويد: إذا كانت فاتورة البيع السريع لليوم مقفلة أو مرتجعة تتوقف الإضافة.
            var completedOrReturned = markedToday.Any(x => !String.Equals((string)x["status"] ?? "active", "active", StringComparison.Ordinal) ||
                HasPositiveValues(x["returnedQuantities"]));
            if (completedOrReturned)
                throw new InvalidOperationException("الفاتورة الموحدة لليوم مُرتجعة أو مقفلة؛ أُوقف الإضافة حفاظاً على سلامة القيود.");

            var existing = markedToday.Where(x => String.Equals((string)x["status"] ?? "active", "active", StringComparison.Ordinal) &&
                !HasPositiveValues(x["returnedQuantities"]) &&
                String.Equals((string)x["paymentMethod"], "cash", StringComparison.Ordinal) &&
                String.Equals((string)x["partyId"], "ACC-CUST-CASH", StringComparison.Ordinal))
                .OrderByDescending(x => MoneyMath.D(x, "updatedAt")).FirstOrDefault();

            var products = snapshot["products"];
            var mergedItems = existing == null ? new JArray() : (JArray)(existing["items"] == null ? new JArray() : existing["items"].DeepClone());
            foreach (var token in incomingItems)
            {
                var line = token as JObject;
                if (line == null) throw new InvalidOperationException("أحد بنود البيع السريع غير صالح.");
                var productId = (string)line["productId"] ?? String.Empty;
                var product = products.FirstOrDefault(x => String.Equals((string)x["id"], productId, StringComparison.Ordinal) &&
                    !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived"));
                if (product == null) throw new InvalidOperationException("الصنف غير موجود أو مؤرشف أو محذوف: " + ((string)line["name"] ?? productId));
                var qty = MoneyMath.D(line, "qty");
                var price = MoneyMath.D(line, "price");
                var itemDiscount = MoneyMath.D(line, "discount");
                if (qty <= 0 || price < 0 || itemDiscount < 0 || itemDiscount > qty * price + 0.000001 ||
                    Double.IsNaN(qty) || Double.IsInfinity(qty) || Double.IsNaN(price) || Double.IsInfinity(price))
                    throw new InvalidOperationException("تحقق من الكمية والسعر وخصم الصنف قبل الحفظ.");

                var mergeIndex = itemDiscount <= 0.005 ? mergedItems.OfType<JObject>().Select((x, index) => new { Row = x, Index = index })
                    .Where(x => String.Equals((string)x.Row["productId"], productId, StringComparison.Ordinal) &&
                        Math.Abs(MoneyMath.D(x.Row, "price") - price) < 0.005 && MoneyMath.D(x.Row, "discount") <= 0.005 &&
                        String.IsNullOrWhiteSpace((string)x.Row["sourceRecordId"]))
                    .Select(x => x.Index).DefaultIfEmpty(-1).First() : -1;
                if (mergeIndex >= 0)
                {
                    var oldLine = (JObject)mergedItems[mergeIndex];
                    var nextQty = MoneyMath.D(oldLine, "qty") + qty;
                    oldLine["qty"] = nextQty;
                    oldLine["total"] = MoneyMath.Round((nextQty * price));
                }
                else
                {
                    var appended = (JObject)line.DeepClone();
                    appended["productId"] = productId;
                    appended["name"] = (string)product["name"] ?? (string)line["name"] ?? String.Empty;
                    appended["unit"] = (string)product["unit"] ?? (string)line["unit"] ?? "حبة";
                    appended["barcode"] = (string)product["barcode"] ?? (string)line["barcode"] ?? String.Empty;
                    appended["cost"] = MoneyMath.D(product, "avgCost");
                    appended["total"] = MoneyMath.Round((qty * price - itemDiscount));
                    mergedItems.Add(appended);
                }
            }

            var cashboxes = snapshot["accounts"].Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") &&
                (x["active"] == null || MoneyMath.B(x, "active")) && new[] { "cashbox", "bank", "wallet" }.Contains((string)x["category"] ?? String.Empty)).ToList();
            var defaultCashId = (string)store["defaultCashboxId"] ?? "ACC-CASH-MAIN";
            var requestedCashId = existing == null ? (preferredCashboxId ?? defaultCashId) : (string)existing["receiveAccountId"];
            var cash = cashboxes.FirstOrDefault(x => String.Equals((string)x["id"], requestedCashId, StringComparison.Ordinal));
            if (cash == null)
            {
                if (existing == null && !String.IsNullOrWhiteSpace(preferredCashboxId))
                    throw new InvalidOperationException("الصندوق أو البنك أو المحفظة المحددة غير متاحة أو غير نشطة.");
                cash = cashboxes.FirstOrDefault();
            }
            if (cash == null) throw new InvalidOperationException("لا يوجد صندوق أو بنك أو محفظة نشطة.");
            var warehouses = snapshot["warehouses"].Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived")).ToList();
            var defaultWarehouseId = (string)store["defaultWarehouseId"] ?? "WH-MAIN";
            var requestedWarehouseId = existing == null ? (preferredWarehouseId ?? defaultWarehouseId) : (string)existing["warehouseId"];
            var warehouse = warehouses.FirstOrDefault(x => String.Equals((string)x["id"], requestedWarehouseId, StringComparison.Ordinal));
            if (warehouse == null)
            {
                if (existing == null && !String.IsNullOrWhiteSpace(preferredWarehouseId))
                    throw new InvalidOperationException("المخزن المحدد غير متاح أو غير نشط.");
                warehouse = warehouses.FirstOrDefault();
            }
            var warehouseId = warehouse == null ? defaultWarehouseId : (string)warehouse["id"];
            if (warehouses.Count > 0 && String.IsNullOrWhiteSpace(warehouseId)) throw new InvalidOperationException("لا يوجد مخزن نشط.");

            var draft = new JObject
            {
                ["kind"] = "sale", ["isWholesaleSaleV31"] = false, ["paymentMethod"] = "cash",
                ["partyId"] = "ACC-CUST-CASH", ["receiveAccountId"] = (string)cash["id"],
                ["warehouseId"] = warehouseId, ["date"] = date, ["number"] = existing == null ? String.Empty : (string)existing["number"] ?? String.Empty,
                ["discount"] = existing == null ? 0d : Math.Min(
                    mergedItems.OfType<JObject>().Sum(x => Math.Max(0d, MoneyMath.D(x, "total"))),
                    Math.Max(0d, MoneyMath.D(existing, "discount"))), ["tax"] = 0d,
                ["paidAmount"] = 0d, ["notes"] = marker + date, ["items"] = mergedItems
            };
            return SaveInvoiceCore(draft, existing == null ? null : (string)existing["id"], null, null, userName, existing != null);
        }

        private static bool HasPositiveValues(JToken token)
        {
            var obj = token as JObject;
            if (obj != null) return obj.Properties().Any(x => MoneyMath.Safe(x.Value) > 0.000001);
            var array = token as JArray;
            return array != null && array.Any(x => MoneyMath.Safe(x) > 0.000001);
        }

        // Matches Android normalizeDateIsoV13 for comparison with today's ISO key. Unlike the
        // daily-invoice fallback normalizer, an invalid/empty legacy value must not become
        // today's date and accidentally block or select an unrelated quick-sale invoice.
        private static string NormalizeQuickSaleDate(string value)
        {
            var text = (value ?? String.Empty).Trim().Replace('/', '-');
            var chars = text.ToCharArray();
            for (var i = 0; i < chars.Length && i < 10; i++)
            {
                if (chars[i] >= '\u0660' && chars[i] <= '\u0669') chars[i] = (char)('0' + (chars[i] - '\u0660'));
                else if (chars[i] >= '\u06F0' && chars[i] <= '\u06F9') chars[i] = (char)('0' + (chars[i] - '\u06F0'));
            }
            text = new string(chars);
            return text.Length > 10 ? text.Substring(0, 10) : text;
        }
        public void DeleteInvoice(string invoiceId)
        {
            WithWriteLock(() => DeleteInvoiceCore(invoiceId));
        }

        private void DeleteInvoiceCore(string invoiceId)
        {
            // One coherent snapshot avoids parsing the same large collections repeatedly.
            var workspaceSnapshot = ReadWorkspaceSnapshot("accounts", "invoices", "products", "stockMovements", "stockAdjustments", "transactions", "dailyClosings");
            var snapshot = workspaceSnapshot.Collections;
            var storeSnapshot = workspaceSnapshot.Store;
            var invoices = snapshot["invoices"];
            var invoice = invoices.FirstOrDefault(x => String.Equals((string)x["id"], invoiceId, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted"));
            if (invoice == null) throw new InvalidOperationException("الفاتورة غير موجودة أو محذوفة مسبقاً.");
            if (MoneyMath.B(invoice, "isProgrammingAndPrintingDailyInvoiceV31") || (invoiceId ?? String.Empty).StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal))
                throw new InvalidOperationException("فاتورة البرمجة والطباعة اليومية محمية؛ عدّل سجلات الخدمة والطباعة المصدرية.");
            if (!_sync.IsOwnerSession)
            {
                var delKind = String.Equals((string)invoice["kind"], "purchase", StringComparison.OrdinalIgnoreCase) ? "purchase"
                    : String.Equals((string)invoice["kind"], "sale_return", StringComparison.OrdinalIgnoreCase) ? "sale_return"
                    : String.Equals((string)invoice["kind"], "purchase_return", StringComparison.OrdinalIgnoreCase) ? "purchase_return" : "sale";
                var isWholesaleDel = delKind == "sale" && MoneyMath.B(invoice, "isWholesaleSaleV31");
                bool canDelete = delKind == "purchase"
                    ? _sync.HasPermission("edit_delete_purchases")
                    : (delKind == "sale_return" || delKind == "purchase_return")
                        ? _sync.HasPermission("manage_returns")
                        : (_sync.HasPermission("edit_delete_sales") || (isWholesaleDel && _sync.HasPermission("manage_wholesale_sales")));
                if (!canDelete)
                    throw new UnauthorizedAccessException(delKind == "purchase" ? "لا تملك صلاحية حذف فاتورة مشتريات." : "لا تملك صلاحية حذف هذه الفاتورة.");
            }
            EnsureMutationDateAllowed((string)invoice["date"] ?? String.Empty, "حذف الفاتورة", storeSnapshot);
            var delDate = ServiceDailyInvoiceEngine.NormalizeDate((string)invoice["date"] ?? String.Empty);
            var mutations = new List<LocalMutation>(InvoicePostingEngine.BuildDelete(invoice, snapshot["products"], snapshot["stockMovements"], invoices, snapshot["transactions"], storeSnapshot, snapshot["stockAdjustments"]));
            if (!String.IsNullOrWhiteSpace(delDate))
                mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(delDate, mutations, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), snapshot, storeSnapshot));
            _sync.CommitBatch(mutations);
        }

        public void SaveAccount(JObject account)
        {
            WithWriteLock(() => SaveAccountCore(account));
        }

        private void SaveAccountCore(JObject account)
        {
            if (account == null) throw new ArgumentNullException("account");
            var id = account["id"] == null ? "" : account["id"].ToString();
            var name = ((string)account["name"] ?? String.Empty).Trim();
            var code = ((string)account["code"] ?? String.Empty).Trim();
            if (String.IsNullOrWhiteSpace(id) || String.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException("معرف الحساب واسم الحساب مطلوبان.");
            if (MoneyMath.B(account, "isDeleted") || MoneyMath.B(account, "isArchived"))
                throw new InvalidOperationException("لا يمكن حفظ حساب مؤرشف أو محذوف من محرر الحساب النشط.");
            var accountWorkspace = ReadWorkspaceSnapshot("accounts");
            var allAccounts = accountWorkspace.Collections["accounts"];
            var existing = allAccounts.FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (existing != null && (MoneyMath.B(existing, "isDeleted") || MoneyMath.B(existing, "isArchived")))
                throw new InvalidOperationException("تم حذف الحساب أو أرشفته منذ فتح المحرر؛ أعد تحميل القائمة ولا يمكن إحياؤه من هنا.");
            if (existing != null && CoreProtectedAccountIds.Contains(id))
            {
                account["code"] = existing["code"] == null ? JValue.CreateNull() : existing["code"].DeepClone();
                code = (string)existing["code"] ?? String.Empty;
                account["category"] = existing["category"] == null ? JValue.CreateNull() : existing["category"].DeepClone();
                account["nature"] = existing["nature"] == null ? JValue.CreateNull() : existing["nature"].DeepClone();
                account["isArchived"] = false;
                account["isDeleted"] = false;
            }
            if (String.IsNullOrWhiteSpace(code))
                throw new InvalidOperationException("الكود المحاسبي مطلوب.");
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
            WithWriteLock(() => SaveAccountWithOpeningTransactionCore(account, openingTransaction));
        }

        private void SaveAccountWithOpeningTransactionCore(JObject account, JObject openingTransaction)
        {
            if (account == null) throw new ArgumentNullException("account");
            var id = account["id"] == null ? "" : account["id"].ToString();
            if (String.IsNullOrWhiteSpace(id) || String.IsNullOrWhiteSpace((string)account["name"])) throw new InvalidOperationException("معرف الحساب واسمه مطلوبان.");
            if (MoneyMath.B(account, "isDeleted") || MoneyMath.B(account, "isArchived")) throw new InvalidOperationException("لا يمكن إنشاء حساب جديد بعلامة حذف أو أرشفة.");
            var openingWorkspace = ReadWorkspaceSnapshot("accounts", "transactions");
            var openingSnapshot = openingWorkspace.Collections;
            var allExistingAccounts = openingSnapshot["accounts"];
            if (openingTransaction != null)
            {
                var openingDate = (string)openingTransaction["date"] ?? String.Empty;
                EnsureMutationDateAllowed(openingDate, "إنشاء حساب بقيد افتتاحي", openingWorkspace.Store);
            }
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
                if (String.IsNullOrWhiteSpace(txId) || openingSnapshot["transactions"].Any(t => String.Equals((string)t["id"], txId, StringComparison.Ordinal)) || (openingType != "opening" && openingType != "opening_balance") ||
                    !String.Equals(partyId, id, StringComparison.Ordinal) || accountLine == null || counterpartLines.Count != 1 ||
                    !String.Equals((string)counterpartLines[0]["accountId"], "ACC-CAP-RETAINED", StringComparison.Ordinal) ||
                    !DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines))
                    throw new InvalidOperationException("قيد الرصيد الافتتاحي يجب أن يكون من نوع opening، مرتبطاً بالحساب الجديد، ومقابلاً لحساب الأرباح المحتجزة (3104) ومتوازناً.");
                var allAccounts = allExistingAccounts;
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
            WithWriteLock(() => SaveTransactionCore(transaction));
        }

        private void SaveTransactionCore(JObject transaction)
        {
            if (transaction == null) throw new ArgumentNullException("transaction");
            var lines = transaction["lines"] as JArray;
            if (lines == null || !DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines)) throw new InvalidOperationException("القيد غير متوازن؛ لم يتم حفظه.");
            var id = transaction["id"] == null ? "" : transaction["id"].ToString();
            if (String.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("معرف القيد مطلوب.");
            var workspaceSnapshot = ReadWorkspaceSnapshot("accounts", "invoices", "transactions", "dailyClosings");
            var storeSnapshot = workspaceSnapshot.Store;
            var rawTxDate = (string)transaction["date"] ?? String.Empty;
            var normalizedNewTxDate = String.IsNullOrWhiteSpace(rawTxDate) ? String.Empty : ServiceDailyInvoiceEngine.NormalizeDate(rawTxDate);
            DateTime parsedNewTxDate;
            if (!DateTime.TryParseExact(normalizedNewTxDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedNewTxDate))
                throw new InvalidOperationException("تاريخ القيد غير صالح.");
            EnsureMutationDateAllowed(normalizedNewTxDate, "حفظ القيد", storeSnapshot);
            var transactionSnapshot = workspaceSnapshot.Collections;
            var existingRecord = transactionSnapshot["transactions"].FirstOrDefault(t => String.Equals((string)t["id"], id, StringComparison.Ordinal));
            if (existingRecord != null && (MoneyMath.B(existingRecord, "isDeleted") || MoneyMath.B(existingRecord, "isArchived")))
                throw new InvalidOperationException("هذه الحركة محذوفة أو مؤرشفة؛ لا يمكن إعادة إحيائها من محرر المعاملات.");
            var existing = existingRecord;
            if (existing != null && DailyCustomersEngine.IsDailyCustomerTransaction(existing))
                throw new InvalidOperationException("هذه الحركة تخص العملاء اليوميين؛ عدّلها من شاشة العملاء اليوميين.");
            var oldTxDate = existing != null ? ServiceDailyInvoiceEngine.NormalizeDate((string)existing["date"] ?? String.Empty) : null;
            if (existing != null) EnsureMutationDateAllowed((string)existing["date"] ?? String.Empty, "تعديل القيد", storeSnapshot);
            if (existing == null)
            {
                var newTxType = (string)transaction["type"] ?? String.Empty;
                if (!String.IsNullOrWhiteSpace((string)transaction["invoiceId"]) ||
                    !String.IsNullOrWhiteSpace((string)transaction["dailyClosingId"]) ||
                    !String.IsNullOrWhiteSpace((string)transaction["annualClosingId"]) ||
                    !String.IsNullOrWhiteSpace((string)transaction["djEntryId"]) ||
                    (!String.Equals(newTxType, "manual_journal", StringComparison.OrdinalIgnoreCase) && !IsEditablePartyVoucherType(newTxType)))
                    throw new InvalidOperationException("نوع القيد أو ارتباطه غير مسموح به من محرر القيود.");
            }
            if (existing != null && !String.IsNullOrWhiteSpace((string)existing["invoiceId"]))
                throw new InvalidOperationException("لا يمكن تحرير قيد فاتورة مباشرة؛ افتح الفاتورة لتعديلها مع المخزون والأرصدة.");
            if (existing != null && !String.IsNullOrWhiteSpace((string)existing["dailyClosingId"]))
                throw new InvalidOperationException("قيد إغلاق اليومية محمي؛ افتح محضر الإغلاق لمراجعته.");
            if (existing != null && !String.IsNullOrWhiteSpace((string)existing["annualClosingId"]))
                throw new InvalidOperationException("قيد تابع لسنة مالية مغلقة ولا يمكن تعديله.");
            if (existing != null && !String.IsNullOrWhiteSpace((string)existing["djEntryId"]))
                throw new InvalidOperationException("هذه الحركة مرتبطة بدفتر اليومية؛ عدّلها من دفتر اليومية.");
            if (existing != null)
            {
                var existingType = (string)existing["type"] ?? String.Empty;
                if (existingType == "opening" || existingType == "opening_balance")
                    throw new InvalidOperationException("قيد الرصيد الافتتاحي محمي؛ استخدم قيد تسوية جديداً بدلاً من استبداله.");
                if (!String.Equals(existingType, "manual_journal", StringComparison.OrdinalIgnoreCase) && !IsEditablePartyVoucherType(existingType))
                    throw new InvalidOperationException("هذا القيد صادر عن مصدر آخر ولا يمكن تعديله من محرر السندات.");
            }
            if (existing != null)
            {
                if (existing["timestamp"] != null && existing["timestamp"].Type != JTokenType.Null) transaction["timestamp"] = existing["timestamp"].DeepClone();
                if (existing["time"] != null && existing["time"].Type != JTokenType.Null) transaction["time"] = existing["time"].DeepClone();
                if (existing["createdAt"] != null && existing["createdAt"].Type != JTokenType.Null) transaction["createdAt"] = existing["createdAt"].DeepClone();
                if (existing["createdByUid"] != null && existing["createdByUid"].Type != JTokenType.Null) transaction["createdByUid"] = existing["createdByUid"].DeepClone();
                if (existing["docRef"] != null && existing["docRef"].Type != JTokenType.Null && String.IsNullOrWhiteSpace((string)transaction["docRef"])) transaction["docRef"] = existing["docRef"].DeepClone();
            }
            var txMutations = new List<LocalMutation> { LocalMutation.Upsert("transactions", id, transaction) };
            var txRefreshNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var newTxDate = ServiceDailyInvoiceEngine.NormalizeDate((string)transaction["date"] ?? String.Empty);
            if (!String.IsNullOrWhiteSpace(oldTxDate) && !String.Equals(oldTxDate, newTxDate, StringComparison.Ordinal))
                txMutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(oldTxDate, txMutations, txRefreshNow, transactionSnapshot, storeSnapshot));
            if (!String.IsNullOrWhiteSpace(newTxDate))
                txMutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(newTxDate, txMutations, txRefreshNow, transactionSnapshot, storeSnapshot));
            _sync.CommitBatch(txMutations);
        }


        public void SaveProduct(JObject requestedProduct, string warehouseId, double requestedQuantity, bool canManageAccounts,
            bool canRevalueStockCost, bool postOpeningStockJournal, string userName)
        {
            WithWriteLock(() => SaveProductCore(requestedProduct, warehouseId, requestedQuantity, canManageAccounts, canRevalueStockCost, postOpeningStockJournal, userName));
        }

        private void SaveProductCore(JObject requestedProduct, string warehouseId, double requestedQuantity, bool canManageAccounts, bool canRevalueStockCost, bool postOpeningStockJournal, string userName)
        {
            if (requestedProduct == null) throw new InvalidOperationException("بيانات الصنف غير متاحة.");
            var workspaceSnapshot = ReadWorkspaceSnapshot("products", "warehouses", "accounts");
            var snapshot = workspaceSnapshot.Collections;
            var products = snapshot["products"].ToList();
            var warehouses = snapshot["warehouses"].Where(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived")).ToList();
            var store = workspaceSnapshot.Store;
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
            var activeAccounts = snapshot["accounts"].Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")).ToList();
            var accountsForAdjustments = activeAccounts.ToList();
            var existing = products.FirstOrDefault(p => String.Equals((string)p["id"], id, StringComparison.Ordinal) && !MoneyMath.B(p, "isDeleted"));
            if (isEdit)
            {
                if (existing == null) throw new InvalidOperationException("الصنف المراد تعديله لم يعد نشطاً.");
                if (MoneyMath.B(existing, "isComposite")) throw new InvalidOperationException("لا يمكن تحويل صنف مركّب إلى صنف أساسي من نافذة التعديل العادية.");
                if (Double.IsNaN(requestedQuantity) || Double.IsInfinity(requestedQuantity))
                    throw new InvalidOperationException("الكمية المطلوبة غير صالحة.");

                var oldMap = existing["warehouseQty"] as JObject ?? new JObject();
                if (oldMap.Properties().Count() == 0 && Math.Abs(MoneyMath.D(existing, "currentQty")) > 0.000001d)
                    oldMap["WH-MAIN"] = MoneyMath.D(existing, "currentQty");
                var oldQty = oldMap[warehouseId] == null ? 0d : MoneyMath.Safe(oldMap[warehouseId]);
                var oldTotalQty = oldMap.Properties().Sum(x => MoneyMath.Safe(x.Value));
                if (requestedQuantity < 0d && Math.Abs(oldQty - requestedQuantity) > 0.000001d)
                    throw new InvalidOperationException("لا يمكن تغيير المخزون إلى كمية سالبة من محرر الصنف؛ عالج الرصيد الحالي بتسوية مخزنية.");

                var purchasePriceChanged = Math.Abs(MoneyMath.D(product, "purchasePrice") - MoneyMath.D(existing, "purchasePrice")) > 1e-9d;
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

                if (Math.Abs(costValueDelta) > 0.005d || Math.Abs(quantityDiff) > 0.000001d)
                    EnsureMutationDateAllowed(DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "تعديل تكلفة أو كمية المخزون", store);

                // Post a separate, balanced inventory revaluation entry. Historical invoice-line costs are untouched.
                if (Math.Abs(costValueDelta) > 0.005d)
                {
                    EnsureInventoryAdjustmentAccounts(accountsForAdjustments, mutations, canManageAccounts,
                        costValueDelta > 0d, costValueDelta < 0d);
                    var impact = Math.Abs(MoneyMath.RoundDouble(costValueDelta, 2));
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
                var openingValue = (double)MoneyMath.Round((openingQty * MoneyMath.D(product, "avgCost")), 6);
                if (openingQty > 0.000001d)
                {
                    EnsureMutationDateAllowed(DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "إضافة صنف برصيد مخزني افتتاحي", store);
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
                        ["type"] = "opening", ["qtyChange"] = openingQty, ["unitCost"] = MoneyMath.D(product, "avgCost"), ["balanceAfter"] = openingQty,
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
                AddProductCategoryIfMissing(savedProduct, mutations, now, store);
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

        private void AddProductCategoryIfMissing(JObject product, IList<LocalMutation> mutations, long now, JObject store = null)
        {
            var category = (string)product["category"] ?? "عام";
            if (String.IsNullOrWhiteSpace(category)) category = "عام";
            if (category == "عام") return;
            store = store ?? ReadStore();
            var categories = store["productCategories"] as JArray ?? new JArray("عام");
            if (categories.Any(x => String.Equals(x.ToString(), category, StringComparison.OrdinalIgnoreCase))) return;
            categories.Add(category);
            var deleted = store["deletedProductCategoriesV37"] as JArray ?? new JArray();
            var cleanedDeleted = new JArray(deleted.Where(x => !String.Equals(x.ToString(), category, StringComparison.OrdinalIgnoreCase)));
            var patch = new JObject { ["productCategories"] = categories, ["deletedProductCategoriesV37"] = cleanedDeleted, ["storeUpdatedAt"] = now };
            mutations.Add(_sync.IsOwnerSession ? LocalMutation.Patch("store", "__root__", patch) : LocalMutation.PatchLocalOnly("store", "__root__", patch));
        }

        public void SaveProductCategory(string oldName, string newName)
        {
            WithWriteLock(() => SaveProductCategoryCore(oldName, newName));
        }

        private void SaveProductCategoryCore(string oldName, string newName)
        {
            var clean = (newName ?? String.Empty).Trim();
            if (clean.Length == 0) throw new InvalidOperationException("اسم الفئة مطلوب.");
            var productWs = ReadWorkspaceSnapshot("products");
            var store = productWs.Store;
            var productsSnapshot = productWs.Collections;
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
                foreach (var product in productsSnapshot["products"].Where(p => String.Equals((string)p["category"], old, StringComparison.OrdinalIgnoreCase)))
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
            WithWriteLock(() => DeleteProductCategoryCore(categoryName));
        }

        private void DeleteProductCategoryCore(string categoryName)
        {
            var clean = (categoryName ?? String.Empty).Trim();
            if (clean.Length == 0) throw new InvalidOperationException("حدد فئة لحذفها.");
            if (String.Equals(clean, "عام", StringComparison.OrdinalIgnoreCase) || String.Equals(clean, "أخرى", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("لا يمكن حذف الفئتين الأساسيتين عام وأخرى.");
            var productWs = ReadWorkspaceSnapshot("products");
            var store = productWs.Store;
            var productsSnapshot = productWs.Collections;
            var categories = store["productCategories"] as JArray ?? new JArray("عام");
            if (!categories.Any(x => String.Equals(x.ToString().Trim(), clean, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("الفئة غير موجودة.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var nextCategories = new JArray(categories.Where(x => !String.Equals(x.ToString().Trim(), clean, StringComparison.OrdinalIgnoreCase)));
            if (!nextCategories.Any(x => String.Equals(x.ToString(), "أخرى", StringComparison.OrdinalIgnoreCase))) nextCategories.Add("أخرى");
            var deleted = store["deletedProductCategoriesV37"] as JArray ?? new JArray();
            var nextDeleted = new JArray(deleted.Where(x => !String.Equals(x.ToString(), clean, StringComparison.OrdinalIgnoreCase)));
            nextDeleted.Add(clean);
            var mutations = new List<LocalMutation>();
            foreach (var product in productsSnapshot["products"].Where(p => String.Equals(((string)p["category"] ?? String.Empty).Trim(), clean, StringComparison.OrdinalIgnoreCase)))
            {
                product["category"] = "أخرى"; product["updatedAt"] = now;
                mutations.Add(LocalMutation.Upsert("products", (string)product["id"], product));
            }
            mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["productCategories"] = nextCategories, ["deletedProductCategoriesV37"] = nextDeleted, ["storeUpdatedAt"] = now }));
            _sync.CommitBatch(mutations);
        }

        public void SaveWarehouse(JObject warehouse)
        {
            WithWriteLock(() => SaveWarehouseCore(warehouse));
        }

        private void SaveWarehouseCore(JObject warehouse)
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
            WithWriteLock(() => SetDefaultWarehouseCore(warehouseId));
        }

        private void SetDefaultWarehouseCore(string warehouseId)
        {
            var warehouses = ReadCollection("warehouses");
            var warehouse = warehouses.FirstOrDefault(w => (string)w["id"] == warehouseId && !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived"));
            if (warehouse == null) throw new InvalidOperationException("المخزن الافتراضي غير موجود أو غير نشط.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var mutations = new List<LocalMutation>
            {
                LocalMutation.Patch("store", "__root__", new JObject { ["defaultWarehouseId"] = warehouseId, ["storeUpdatedAt"] = now })
            };
            foreach (var item in warehouses)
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
            WithWriteLock(() => DeleteWarehouseCore(warehouseId));
        }

        private void DeleteWarehouseCore(string warehouseId)
        {
            if (String.IsNullOrWhiteSpace(warehouseId) || warehouseId == "WH-MAIN") throw new InvalidOperationException("لا يمكن حذف المخزن الرئيسي WH-MAIN.");
            var adjWs = ReadWorkspaceSnapshot("warehouses", "products", "invoices", "stockMovements", "stockAdjustments");
            var snapshot = adjWs.Collections;
            var store = adjWs.Store;
            var warehouse = snapshot["warehouses"].FirstOrDefault(w => (string)w["id"] == warehouseId && !MoneyMath.B(w, "isDeleted"));
            if (warehouse == null || MoneyMath.B(warehouse, "isArchived")) throw new InvalidOperationException("المخزن غير موجود أو مؤرشف.");
            if (String.Equals((string)store["defaultWarehouseId"], warehouseId, StringComparison.Ordinal))
                throw new InvalidOperationException("لا يمكن حذف المخزن الافتراضي. عيّن مخزناً افتراضياً آخر أولاً.");
            var products = snapshot["products"];
            if (products.Any(p => Math.Abs(MoneyMath.D(p["warehouseQty"] as JObject ?? new JObject(), warehouseId)) > 0.000001d))
                throw new InvalidOperationException("لا يمكن حذف مخزن يحتوي على أرصدة أصناف؛ انقل الكميات أولاً.");
            if (snapshot["invoices"].Any(i => !MoneyMath.B(i, "isDeleted") && (string)i["warehouseId"] == warehouseId) ||
                snapshot["stockMovements"].Any(m => !MoneyMath.B(m, "isDeleted") && (string)m["warehouseId"] == warehouseId) ||
                snapshot["stockAdjustments"].Any(a => !MoneyMath.B(a, "isDeleted") && (string)a["warehouseId"] == warehouseId))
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
            WithWriteLock(() => TransferProductStockCore(productId, fromWarehouseId, toWarehouseId, quantity, userName));
        }

        private void TransferProductStockCore(string productId, string fromWarehouseId, string toWarehouseId, double quantity, string userName)
        {
            var transferWs = ReadWorkspaceSnapshot("products", "warehouses");
            EnsureMutationDateAllowed(DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "تحويل مخزون بين المستودعات", transferWs.Store);
            var snapshot = transferWs.Collections;
            var mutations = ProductCatalogEngine.BuildWarehouseTransfer(productId, fromWarehouseId, toWarehouseId, quantity,
                snapshot["products"], snapshot["warehouses"], transferWs.Store, userName);
            _sync.CommitBatch(mutations);
        }

        public void ArchiveProduct(string productId)
        {
            WithWriteLock(() => ArchiveProductCore(productId));
        }

        private void ArchiveProductCore(string productId)
        {
            var products = ReadCollection("products");
            var product = products.FirstOrDefault(p => String.Equals((string)p["id"], productId, StringComparison.Ordinal) && !MoneyMath.B(p, "isDeleted"));
            if (product == null) throw new InvalidOperationException("الصنف غير موجود أو محذوف.");
            if (MoneyMath.B(product, "isArchived")) throw new InvalidOperationException("الصنف مؤرشف بالفعل.");
            var usedByComposite = products.Where(p => !String.Equals((string)p["id"], productId, StringComparison.Ordinal) && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") && MoneyMath.B(p, "isComposite"))
                .Any(p => (p["compositeComponents"] as JArray ?? new JArray()).OfType<JObject>().Any(line => String.Equals((string)line["productId"], productId, StringComparison.Ordinal)));
            if (usedByComposite) throw new InvalidOperationException("لا يمكن أرشفة هذا الصنف لأنه مكوّن داخل صنف مركّب نشط. أزل ارتباطه من الصنف المركّب أولاً.");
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
            WithWriteLock(() => DeleteUnusedProductCore(productId));
        }

        private void DeleteUnusedProductCore(string productId)
        {
            var snapshot = ReadCollections("products", "invoices", "stockMovements");
            var products = snapshot["products"];
            var product = products.FirstOrDefault(p => String.Equals((string)p["id"], productId, StringComparison.Ordinal));
            if (product == null || MoneyMath.B(product, "isDeleted")) throw new InvalidOperationException("الصنف غير موجود أو محذوف مسبقاً.");
            if (MoneyMath.B(product, "isArchived")) throw new InvalidOperationException("الصنف مؤرشف؛ استعده قبل الحذف أو اتركه في الأرشيف.");
            var warehouseQty = product["warehouseQty"] as JObject;
            var hasStock = Math.Abs(MoneyMath.D(product, "currentQty")) > 0.000001d ||
                (warehouseQty != null && warehouseQty.Properties().Any(x => Math.Abs(MoneyMath.Safe(x.Value)) > 0.000001d));
            var referencedByInvoice = snapshot["invoices"].Where(i => !MoneyMath.B(i, "isDeleted"))
                .Any(i => (i["items"] as JArray ?? new JArray()).OfType<JObject>().Any(line => String.Equals((string)line["productId"], productId, StringComparison.Ordinal)));
            var usedByComposite = products.Where(p => !String.Equals((string)p["id"], productId, StringComparison.Ordinal) && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") && MoneyMath.B(p, "isComposite"))
                .Any(p => (p["compositeComponents"] as JArray ?? new JArray()).OfType<JObject>().Any(line => String.Equals((string)line["productId"], productId, StringComparison.Ordinal)));
            var hasMovements = snapshot["stockMovements"].Any(m => !MoneyMath.B(m, "isDeleted") && String.Equals((string)m["productId"], productId, StringComparison.Ordinal));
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

        /// <summary>
        /// Restores an archived Android-compatible invoice together with its linked transactions,
        /// inventory movements and the remaining stock quantities after recorded returns.
        /// It deliberately refuses to replay a historical invoice when later stock activity exists,
        /// because doing so would silently rewrite weighted-average inventory valuation.
        /// </summary>
        public void RestoreArchivedInvoice(string invoiceId)
        {
            WithWriteLock(() => RestoreArchivedInvoiceCore(invoiceId));
        }

        private void RestoreArchivedInvoiceCore(string invoiceId)
        {
            if (String.IsNullOrWhiteSpace(invoiceId)) throw new InvalidOperationException("معرف الفاتورة غير صالح.");
            var restoreWs = ReadWorkspaceSnapshot("invoices", "products", "accounts", "stockMovements", "stockAdjustments", "transactions", "dailyClosings");
            var restoreSnapshot = restoreWs.Collections;
            var store = restoreWs.Store;
            var invoices = restoreSnapshot["invoices"].ToList();
            var invoice = invoices.FirstOrDefault(x => String.Equals((string)x["id"], invoiceId, StringComparison.Ordinal));
            if (invoice == null || MoneyMath.B(invoice, "isDeleted") || !MoneyMath.B(invoice, "isArchived"))
                throw new InvalidOperationException("الفاتورة غير موجودة في الأرشيف أو سبق استعادتها أو حُذفت نهائياً.");
            if (MoneyMath.B(invoice, "isProgrammingAndPrintingDailyInvoiceV31") || invoiceId.StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal))
                throw new InvalidOperationException("فاتورة الخدمات والطباعة اليومية مولّدة من سجلاتها المصدرية؛ استعد أو عدّل سجلات الخدمة والطباعة بدلاً منها.");

            var kind = (string)invoice["kind"] ?? String.Empty;
            if (kind != "sale" && kind != "purchase" && kind != "sale_return")
                throw new InvalidOperationException("نوع الفاتورة غير مدعوم للاستعادة الآمنة في إصدار ويندوز الحالي: " + kind);
            var date = NormalizeRequiredMutationDate((string)invoice["date"], "استعادة الفاتورة");
            EnsureMutationDateAllowed(date, "استعادة الفاتورة", store);

            var products = restoreSnapshot["products"].ToList();
            var accounts = restoreSnapshot["accounts"].ToList();
            var movements = restoreSnapshot["stockMovements"].ToList();
            var adjustments = restoreSnapshot["stockAdjustments"].ToList();
            var transactions = restoreSnapshot["transactions"].ToList();
            var allowNegative = MoneyMath.B(store, "allowNegativeStock");
            var warehouseId = (string)invoice["warehouseId"];
            if (String.IsNullOrWhiteSpace(warehouseId)) warehouseId = "WH-MAIN";
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // Build the remaining original lines, allocating returns oldest-line-first per product.
            var returned = invoice["returnedQuantities"] as JObject ?? new JObject();
            var returnedLeft = new Dictionary<string, double>(StringComparer.Ordinal);
            var remainingItems = new List<JObject>();
            foreach (var sourceLine in (invoice["items"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var productId = (string)sourceLine["productId"] ?? String.Empty;
                var qty = Math.Max(0d, MoneyMath.D(sourceLine, "qty"));
                if (qty <= 0.000001d) continue;
                double left;
                if (!returnedLeft.TryGetValue(productId, out left)) left = Math.Max(0d, MoneyMath.D(returned, productId));
                var returnedFromLine = Math.Min(qty, left);
                returnedLeft[productId] = Math.Max(0d, left - returnedFromLine);
                var remainingQty = Math.Max(0d, qty - returnedFromLine);
                if (remainingQty <= 0.000001d) continue;
                var line = (JObject)sourceLine.DeepClone();
                line["qty"] = remainingQty;
                if (remainingQty < qty)
                {
                    var originalTotal = MoneyMath.D(sourceLine, "total");
                    line["total"] = (double)MoneyMath.Round((originalTotal * (remainingQty / qty)));
                }
                remainingItems.Add(line);
            }

            // Expand composite invoice lines using their saved recipe snapshot, not today's recipe.
            var productById = products.Where(x => !String.IsNullOrWhiteSpace((string)x["id"])).GroupBy(x => (string)x["id"], StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var requirements = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var line in remainingItems)
            {
                var productId = (string)line["productId"] ?? String.Empty;
                var qty = MoneyMath.D(line, "qty");
                JObject baseProduct;
                productById.TryGetValue(productId, out baseProduct);
                var components = line["compositeComponents"] as JArray;
                if ((components == null || components.Count == 0) && baseProduct != null && MoneyMath.B(baseProduct, "isComposite"))
                    components = baseProduct["compositeComponents"] as JArray;
                if (components != null && components.Count > 0)
                {
                    foreach (var component in components.OfType<JObject>())
                    {
                        var componentId = (string)component["productId"] ?? String.Empty;
                        var componentQty = MoneyMath.D(component, "quantity");
                        if (String.IsNullOrWhiteSpace(componentId) || componentQty <= 0d) continue;
                        double current; requirements.TryGetValue(componentId, out current);
                        requirements[componentId] = current + qty * componentQty;
                    }
                }
                else if (!String.IsNullOrWhiteSpace(productId))
                {
                    double current; requirements.TryGetValue(productId, out current);
                    requirements[productId] = current + qty;
                }
            }

            var affectedIds = new HashSet<string>(requirements.Where(x => x.Value > 0.000001d).Select(x => x.Key), StringComparer.Ordinal);
            var invoiceDate = date;
            var invoiceTime = (string)invoice["time"] ?? String.Empty;
            var createdAt = ParseArchiveTimestamp(invoice["createdAt"] ?? invoice["updatedAt"]);
            Func<JObject, bool> isLater = activity =>
            {
                var activityDate = ServiceDailyInvoiceEngine.NormalizeDate((string)activity["date"]);
                if (String.CompareOrdinal(activityDate, invoiceDate) > 0) return true;
                if (!String.Equals(activityDate, invoiceDate, StringComparison.Ordinal)) return false;
                var activityCreated = ParseArchiveTimestamp(activity["createdAt"] ?? activity["timestamp"]);
                if (createdAt > 0 && activityCreated > 0) return activityCreated > createdAt;
                return String.CompareOrdinal((string)activity["time"] ?? String.Empty, invoiceTime) > 0;
            };

            if (affectedIds.Count > 0)
            {
                var laterInvoice = invoices.Any(other => !String.Equals((string)other["id"], invoiceId, StringComparison.Ordinal) &&
                    !MoneyMath.B(other, "isDeleted") && !MoneyMath.B(other, "isArchived") && isLater(other) &&
                    AggregateInvoiceStockRequirements((other["items"] as JArray ?? new JArray()).OfType<JObject>(), productById).Keys.Any(affectedIds.Contains));
                var laterAdjustment = adjustments.Any(adjustment => !MoneyMath.B(adjustment, "isDeleted") &&
                    affectedIds.Contains((string)adjustment["productId"] ?? String.Empty) && IsLaterAdjustment(adjustment, invoiceDate, invoiceTime, createdAt));
                var returnPrefix = "MOV-RET-" + invoiceId + "-";
                var laterMovement = movements.Any(movement => !MoneyMath.B(movement, "isDeleted") && !MoneyMath.B(movement, "isArchived") &&
                    !(movement["id"]?.ToString() ?? String.Empty).StartsWith(returnPrefix, StringComparison.Ordinal) &&
                    affectedIds.Contains((string)movement["productId"] ?? String.Empty) && isLater(movement));
                if (laterInvoice || laterAdjustment || laterMovement)
                    throw new InvalidOperationException("لا يمكن استعادة الفاتورة لأن هناك حركات مخزنية أحدث على أصنافها. الاستعادة الآن قد تغيّر المخزون ومتوسط التكلفة بأثر رجعي.");
            }

            var costContributions = BuildInvoiceComponentCostContributions(remainingItems, productById, store);
            var discountTax = MoneyMath.D(invoice, "discount") + (MoneyMath.B(invoice, "taxIncluded") ? Math.Max(0d, MoneyMath.D(invoice, "tax")) : 0d);
            var purchaseCostRatio = MoneyMath.D(invoice, "subtotal") > 0.000001d
                ? Math.Max(0d, MoneyMath.D(invoice, "subtotal") - discountTax) / MoneyMath.D(invoice, "subtotal") : 1d;
            var productUpdates = new List<JObject>();
            foreach (var requirement in requirements.Where(x => x.Value > 0.000001d))
            {
                JObject product;
                if (!productById.TryGetValue(requirement.Key, out product) || MoneyMath.B(product, "isDeleted"))
                    throw new InvalidOperationException("تعذر استعادة الفاتورة: الصنف أو المكون المرتبط بها غير موجود أو محذوف: " + requirement.Key);
                var qty = requirement.Value;
                var delta = kind == "sale" ? -qty : qty;
                var warehouseMap = product["warehouseQty"] as JObject;
                if (warehouseMap == null || !warehouseMap.Properties().Any()) warehouseMap = new JObject { ["WH-MAIN"] = MoneyMath.D(product, "currentQty") };
                var warehouseQty = MoneyMath.D(warehouseMap, warehouseId);
                if (!allowNegative && delta < 0d && qty > warehouseQty + 0.000001d)
                    throw new InvalidOperationException("لا يمكن استعادة فاتورة البيع: رصيد مكون «" + ((string)product["name"] ?? requirement.Key) + "» لا يكفي لإعادة تطبيق الكمية المتبقية (" + qty.ToString("0.######", CultureInfo.InvariantCulture) + ").");

                double costDelta;
                if (kind == "sale" || kind == "sale_return")
                    costDelta = costContributions.ContainsKey(requirement.Key) ? costContributions[requirement.Key] : qty * MoneyMath.D(product, "avgCost");
                else
                    costDelta = remainingItems.Where(x => String.Equals((string)x["productId"], requirement.Key, StringComparison.Ordinal))
                        .Sum(x => MoneyMath.D(x, "total") * purchaseCostRatio);
                var inventoryValueDelta = kind == "sale" ? -costDelta : costDelta;
                var nextAverage = WeightedAverageInventoryEngine.RecalculateAverageCost(
                    MoneyMath.D(product, "currentQty"), MoneyMath.D(product, "avgCost"), delta, inventoryValueDelta, allowNegative);
                if (!nextAverage.HasValue)
                    throw new InvalidOperationException("لا يمكن استعادة الفاتورة بأمان لأن كمية أو قيمة مخزون «" + ((string)product["name"] ?? requirement.Key) + "» ستصبح سالبة أو غير صالحة.");

                var nextWarehouseQty = warehouseQty + delta;
                if (!allowNegative && nextWarehouseQty < -0.000001d)
                    throw new InvalidOperationException("لا يمكن استعادة الفاتورة لأن رصيد المخزن سيصبح سالباً للصنف: " + requirement.Key);
                warehouseMap[warehouseId] = (double)MoneyMath.Round(nextWarehouseQty, 6);
                product["warehouseQty"] = warehouseMap;
                product["currentQty"] = (double)MoneyMath.Round(warehouseMap.Properties().Sum(x => MoneyMath.Safe(x.Value)), 6);
                product["avgCost"] = nextAverage.Value;
                product["updatedAt"] = now;
                productUpdates.Add((JObject)product.DeepClone());
            }

            // Restore every linked record together. A deleted linked transaction is a hard stop:
            // reviving only the invoice would leave its ledger posting missing.
            var invoiceTxId = (string)invoice["txId"] ?? String.Empty;
            var paymentTxId = (string)invoice["paymentTxId"] ?? String.Empty;
            var linkedTransactions = transactions.Where(tx =>
                String.Equals((string)tx["invoiceId"], invoiceId, StringComparison.Ordinal) ||
                (!String.IsNullOrWhiteSpace(invoiceTxId) && String.Equals((string)tx["id"], invoiceTxId, StringComparison.Ordinal)) ||
                (!String.IsNullOrWhiteSpace(paymentTxId) && String.Equals((string)tx["id"], paymentTxId, StringComparison.Ordinal))).ToList();
            if (linkedTransactions.Any(x => MoneyMath.B(x, "isDeleted")))
                throw new InvalidOperationException("لا يمكن استعادة الفاتورة لأن أحد قيودها المالية المرتبطة محذوف منطقياً. راجع القيود أولاً.");

            var restoredInvoice = (JObject)invoice.DeepClone();
            restoredInvoice["isArchived"] = false;
            restoredInvoice.Remove("archivedAt");
            restoredInvoice["updatedAt"] = now;
            var mutations = new List<LocalMutation>();
            foreach (var product in productUpdates) mutations.Add(LocalMutation.Upsert("products", (string)product["id"], product));
            mutations.Add(LocalMutation.Upsert("invoices", invoiceId, restoredInvoice));
            foreach (var tx in linkedTransactions.Where(x => MoneyMath.B(x, "isArchived")))
            {
                var restoredTx = (JObject)tx.DeepClone();
                restoredTx["isArchived"] = false;
                restoredTx.Remove("archivedAt");
                restoredTx["updatedAt"] = now;
                mutations.Add(LocalMutation.Upsert("transactions", (string)restoredTx["id"], restoredTx));
            }
            foreach (var movement in movements.Where(x =>
                ((x["id"]?.ToString() ?? String.Empty).StartsWith("MOV-RET-" + invoiceId + "-", StringComparison.Ordinal) ||
                 (x["id"]?.ToString() ?? String.Empty).StartsWith("MOV-INV-" + invoiceId + "-", StringComparison.Ordinal)) &&
                MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isDeleted")))
            {
                var restoredMovement = (JObject)movement.DeepClone();
                restoredMovement["isArchived"] = false;
                restoredMovement.Remove("archivedAt");
                restoredMovement["updatedAt"] = now;
                mutations.Add(LocalMutation.Upsert("stockMovements", (string)restoredMovement["id"], restoredMovement));
            }

            // Android recalculates every active daily close for the invoice date after an
            // archive restore. Build those close + settlement updates against the post-restore
            // in-memory view and include them in the SAME local/outbox transaction.
            var virtualTransactions = transactions
                .Where(x => x != null && !String.IsNullOrWhiteSpace((string)x["id"]))
                .GroupBy(x => (string)x["id"], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (JObject)g.First().DeepClone(), StringComparer.Ordinal);
            foreach (var mutation in mutations.Where(x => x != null && x.Collection == "transactions" && x.Operation == "UPSERT" && !String.IsNullOrWhiteSpace(x.Id) && !String.IsNullOrWhiteSpace(x.RawJson)))
                virtualTransactions[mutation.Id] = JObject.Parse(mutation.RawJson);
            var virtualInvoices = invoices.Select(x => String.Equals((string)x["id"], invoiceId, StringComparison.Ordinal)
                ? restoredInvoice : x).ToList();
            var virtualTransactionsList = virtualTransactions.Values.ToList();
            mutations.AddRange(BuildDailyClosingRefreshMutations(date, accounts, virtualTransactionsList, virtualInvoices, store, now, restoreSnapshot["dailyClosings"]));
            _sync.CommitBatch(mutations);
        }

        private List<LocalMutation> BuildDailyClosingRefreshMutationsAfterBatch(string date,
            IList<LocalMutation> sourceMutations, long now)
        {
            var workspaceSnapshot = ReadWorkspaceSnapshot("accounts", "transactions", "invoices", "dailyClosings");
            return BuildDailyClosingRefreshMutationsAfterBatch(date, sourceMutations, now, workspaceSnapshot.Collections, workspaceSnapshot.Store);
        }

        private List<LocalMutation> BuildDailyClosingRefreshMutationsAfterBatch(string date,
            IList<LocalMutation> sourceMutations, long now,
            IDictionary<string, IList<JObject>> snapshot, JObject store)
        {
            var transactionMap = snapshot["transactions"]
                .Where(x => x != null && !String.IsNullOrWhiteSpace((string)x["id"]))
                .GroupBy(x => (string)x["id"], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (JObject)g.First().DeepClone(), StringComparer.Ordinal);
            var invoiceMap = snapshot["invoices"]
                .Where(x => x != null && !String.IsNullOrWhiteSpace((string)x["id"]))
                .GroupBy(x => (string)x["id"], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (JObject)g.First().DeepClone(), StringComparer.Ordinal);
            foreach (var mutation in sourceMutations ?? new List<LocalMutation>())
            {
                if (mutation == null || (mutation.Collection != "transactions" && mutation.Collection != "invoices")) continue;
                var target = mutation.Collection == "transactions" ? transactionMap : invoiceMap;
                if (mutation.Operation == "DELETE") { if (!String.IsNullOrWhiteSpace(mutation.Id)) target.Remove(mutation.Id); continue; }
                if (mutation.Operation == "UPSERT" && !String.IsNullOrWhiteSpace(mutation.Id) && !String.IsNullOrWhiteSpace(mutation.RawJson))
                    target[mutation.Id] = JObject.Parse(mutation.RawJson);
            }
            return BuildDailyClosingRefreshMutations(date, snapshot["accounts"], transactionMap.Values.ToList(),
                invoiceMap.Values.ToList(), store, now, snapshot["dailyClosings"]);
        }

        private List<LocalMutation> BuildDailyClosingRefreshMutationsAfterRestore(string date,
            IList<JObject> changedTransactions, IList<JObject> changedInvoices, long now)
        {
            var workspaceSnapshot = ReadWorkspaceSnapshot("accounts", "transactions", "invoices", "dailyClosings");
            return BuildDailyClosingRefreshMutationsAfterRestore(date, changedTransactions, changedInvoices, now, workspaceSnapshot.Collections, workspaceSnapshot.Store);
        }

        private List<LocalMutation> BuildDailyClosingRefreshMutationsAfterRestore(string date,
            IList<JObject> changedTransactions, IList<JObject> changedInvoices, long now,
            IDictionary<string, IList<JObject>> snapshot, JObject store)
        {
            var transactionMap = snapshot["transactions"]
                .Where(x => x != null && !String.IsNullOrWhiteSpace((string)x["id"]))
                .GroupBy(x => (string)x["id"], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (JObject)g.First().DeepClone(), StringComparer.Ordinal);
            foreach (var changed in changedTransactions ?? new List<JObject>())
                if (changed != null && !String.IsNullOrWhiteSpace((string)changed["id"])) transactionMap[(string)changed["id"]] = (JObject)changed.DeepClone();
            var invoiceMap = snapshot["invoices"]
                .Where(x => x != null && !String.IsNullOrWhiteSpace((string)x["id"]))
                .GroupBy(x => (string)x["id"], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (JObject)g.First().DeepClone(), StringComparer.Ordinal);
            foreach (var changed in changedInvoices ?? new List<JObject>())
                if (changed != null && !String.IsNullOrWhiteSpace((string)changed["id"])) invoiceMap[(string)changed["id"]] = (JObject)changed.DeepClone();
            return BuildDailyClosingRefreshMutations(date, snapshot["accounts"], transactionMap.Values.ToList(),
                invoiceMap.Values.ToList(), store, now, snapshot["dailyClosings"]);
        }

        private List<LocalMutation> BuildDailyClosingRefreshMutations(string date, IList<JObject> accounts,
            IList<JObject> transactions, IList<JObject> invoices, JObject store, long now)
        {
            return BuildDailyClosingRefreshMutations(date, accounts, transactions, invoices, store, now, ReadCollection("dailyClosings"));
        }

        private List<LocalMutation> BuildDailyClosingRefreshMutations(string date, IList<JObject> accounts,
            IList<JObject> transactions, IList<JObject> invoices, JObject store, long now, IList<JObject> closingRows)
        {
            var normalizedDate = NormalizeRequiredMutationDate(date, "تحديث الإغلاق اليومي");
            var result = new List<LocalMutation>();
            var activeClosings = (closingRows ?? new List<JObject>()).Where(x => !MoneyMath.B(x, "isDeleted") &&
                !MoneyMath.B(x, "isArchived") && ServiceDailyInvoiceEngine.NormalizeDate((string)x["date"]) == normalizedDate).ToList();
            if (activeClosings.Count == 0) return result;

            var definitionsToken = store == null ? null : store["dailyClosingCustomFields"];
            var definitions = definitionsToken as JArray;
            if (definitions == null && definitionsToken != null && definitionsToken.Type == JTokenType.String)
            {
                try { definitions = JArray.Parse(definitionsToken.ToString()); }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning("Invalid dailyClosingCustomFields JSON: " + ex.Message);
                    throw new InvalidOperationException("تعريفات الحقول المخصصة للإغلاق اليومي تالفة؛ راجع إعدادات المحل قبل المتابعة.", ex);
                }
            }
            definitions = definitions ?? new JArray();
            var accountById = (accounts ?? new List<JObject>()).Where(x => x != null && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && (x["active"] == null || MoneyMath.B(x, "active")))
                .Where(x => !String.IsNullOrWhiteSpace((string)x["id"]))
                .GroupBy(x => (string)x["id"], StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            foreach (var existing in activeClosings)
            {
                var cashboxId = (string)existing["cashboxId"] ?? String.Empty;
                JObject cashbox;
                if (String.IsNullOrWhiteSpace(cashboxId) || !accountById.TryGetValue(cashboxId, out cashbox))
                {
                    var defaultId = (string)(store == null ? null : store["defaultCashboxId"]) ?? String.Empty;
                    cashbox = accountById.Values.FirstOrDefault(x => (string)x["id"] == defaultId && (string)x["category"] == "cashbox")
                        ?? accountById.Values.FirstOrDefault(x => (string)x["category"] == "cashbox");
                    if (cashbox == null) throw new InvalidOperationException("تعذرت مزامنة الإغلاق اليومي بعد استعادة الفاتورة: لا يوجد صندوق نشط.");
                    cashboxId = (string)cashbox["id"];
                }

                var autoMetrics = DailyClosingMetricsEngine.Calculate(normalizedDate, cashboxId, accounts, transactions, invoices, store);
                var existingValues = existing["customFieldsValues"] as JArray ?? new JArray();
                var autoValues = autoMetrics["customFieldsAutoValues"] as JArray ?? new JArray();
                var updatedValues = new JArray();
                double customPositive = 0d, customNegative = 0d;
                foreach (var definition in definitions.OfType<JObject>())
                {
                    var id = (string)definition["id"] ?? String.Empty;
                    if (String.IsNullOrWhiteSpace(id)) continue;
                    var effect = String.IsNullOrWhiteSpace((string)definition["effect"]) ? "add" : (string)definition["effect"];
                    var linked = ((string)definition["linkedTargetType"] == "category" && !String.IsNullOrWhiteSpace((string)definition["linkedCategory"])) ||
                        !String.IsNullOrWhiteSpace((string)definition["linkedAccountId"]);
                    var oldValue = existingValues.OfType<JObject>().FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
                    var autoValue = autoValues.OfType<JObject>().FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
                    var fieldAmount = linked ? MoneyMath.D(autoValue, "amount") : (oldValue == null ? MoneyMath.D(definition, "defaultAmount") : MoneyMath.D(oldValue, "amount"));
                    var subtract = effect == "subtract" || effect == "minus" || effect == "negative";
                    if (fieldAmount >= 0d)
                    {
                        if (subtract) customNegative += fieldAmount; else customPositive += fieldAmount;
                    }
                    else
                    {
                        if (subtract) customPositive += Math.Abs(fieldAmount); else customNegative += Math.Abs(fieldAmount);
                    }
                    updatedValues.Add(new JObject { ["id"] = id, ["name"] = (string)definition["name"] ?? String.Empty,
                        ["effect"] = effect, ["amount"] = MoneyMath.Round(fieldAmount) });
                }

                // Preserve the manually approved closing inputs, while refreshing all auto-derived
                // metrics and custom-linked amounts exactly as the Android close synchronizer does.
                var sales = MoneyMath.D(existing, "sales");
                var generalExpenses = MoneyMath.D(existing, "generalExpenses");
                var dailyExpenses = MoneyMath.D(existing, "dailyExpenses");
                var cashPurchases = MoneyMath.D(existing, "cashPurchases");
                var debts = MoneyMath.D(existing, "debts");
                var extraBalance = MoneyMath.D(existing, "extraBalance");
                var customerPaymentsIn = MoneyMath.D(autoMetrics, "customerPaymentsIn");
                var cashReturns = MoneyMath.D(autoMetrics, "cashReturnsTotal");
                var supplierPayments = MoneyMath.D(autoMetrics, "supplierPaymentsTotal");
                var totalAdditions = sales + extraBalance + customPositive + customerPaymentsIn + Math.Max(0d, MoneyMath.D(autoMetrics, "bankWalletTransfersIn"));
                var totalDeductions = generalExpenses + dailyExpenses + cashPurchases + debts + customNegative + cashReturns + supplierPayments + Math.Max(0d, MoneyMath.D(autoMetrics, "bankWalletTransfersOut"));
                var netAmount = (double)MoneyMath.Round((totalAdditions - totalDeductions));
                var alreadyInCashbox = MoneyMath.D(autoMetrics, "alreadyInMainCashbox");
                var settlementDelta = (double)MoneyMath.Round((netAmount - alreadyInCashbox));
                const string settlementAccountId = "ACC-CAP-DAILY-CLOSING";
                JObject settlementAccount;
                if (Math.Abs(settlementDelta) > 0.005d && !accountById.TryGetValue(settlementAccountId, out settlementAccount))
                    throw new InvalidOperationException("تعذرت مزامنة الإغلاق اليومي: حساب تسوية الإغلاق 3105 غير نشط أو غير موجود. لم يتم حفظ استعادة الفاتورة.");

                var closingId = (string)existing["id"] ?? String.Empty;
                var settlementTxId = (string)existing["settlementTxId"];
                if (String.IsNullOrWhiteSpace(settlementTxId)) settlementTxId = "TX-DC-" + closingId;
                var previousSettlement = (transactions ?? new List<JObject>()).FirstOrDefault(x =>
                    String.Equals((string)x["id"], settlementTxId, StringComparison.Ordinal));
                var balanced = Math.Abs(settlementDelta) <= 0.005d;
                var amount = balanced ? 0d : Math.Abs(settlementDelta);
                var positive = settlementDelta >= 0d;
                // Match Android 1.3.80 (AllRepositories.kt:6645-6648, 6875-6908): balanced 0.00 vouchers
                // always list cashboxId first and ACC-CAP-DAILY-CLOSING second, and skip the non-zero validator.
                var fromAccount = balanced ? settlementAccountId : (positive ? settlementAccountId : cashboxId);
                var toAccount = balanced ? cashboxId : (positive ? cashboxId : settlementAccountId);
                var memo = balanced
                    ? "سند إغلاق يومي (متطابق) ليوم " + normalizedDate + " (الصافي: " + netAmount.ToString("N2", CultureInfo.InvariantCulture) + ")"
                    : "قيد تسوية الإغلاق اليومي ليوم " + normalizedDate + " (الصافي: " + netAmount.ToString("N2", CultureInfo.InvariantCulture) + " | المسجل مسبقاً بالصندوق: " + alreadyInCashbox.ToString("N2", CultureInfo.InvariantCulture) + " | صافي التسوية: " + settlementDelta.ToString("N2", CultureInfo.InvariantCulture) + ")";
                var lines = new JArray
                {
                    new JObject { ["accountId"] = toAccount, ["debit"] = balanced ? 0d : amount, ["credit"] = 0d, ["memo"] = memo },
                    new JObject { ["accountId"] = fromAccount, ["debit"] = 0d, ["credit"] = balanced ? 0d : amount, ["memo"] = memo }
                };
                if (!balanced && !DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines))
                    throw new InvalidOperationException("تعذر تحديث قيد تسوية الإغلاق اليومي المتوازن؛ لم يتم حفظ استعادة الفاتورة.");
                var settlementTx = previousSettlement == null ? new JObject() : (JObject)previousSettlement.DeepClone();
                settlementTx["id"] = settlementTxId;
                settlementTx["date"] = normalizedDate;
                settlementTx["time"] = (string)(previousSettlement == null ? null : previousSettlement["time"]) ?? (string)existing["time"] ?? DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                settlementTx["timestamp"] = previousSettlement == null ? now : previousSettlement["timestamp"] ?? new JValue(now);
                settlementTx["type"] = "daily_closing_settlement";
                settlementTx["typeLabel"] = balanced ? "سند إغلاق يومي (متطابق)" : "قيد تسوية إغلاق يومي";
                settlementTx["fromAccountId"] = fromAccount;
                settlementTx["toAccountId"] = toAccount;
                settlementTx["amount"] = amount;
                settlementTx["description"] = memo;
                settlementTx["docRef"] = closingId;
                settlementTx["dailyClosingId"] = closingId;
                settlementTx["user"] = (string)(previousSettlement == null ? null : previousSettlement["user"]) ?? (string)existing["createdBy"] ?? "النظام";
                settlementTx["createdBy"] = (string)(previousSettlement == null ? null : previousSettlement["createdBy"]) ?? (string)existing["createdBy"] ?? "النظام";
                settlementTx["syncStatus"] = "pending";
                settlementTx["lines"] = lines;
                settlementTx["isDeleted"] = false;
                settlementTx["isArchived"] = false;
                settlementTx["updatedAt"] = now;

                var updatedClosing = (JObject)existing.DeepClone();
                updatedClosing["cashboxId"] = cashboxId;
                updatedClosing["cashboxName"] = (string)cashbox["name"] ?? cashboxId;
                updatedClosing["cashSalesTotal"] = autoMetrics["cashSalesTotal"] ?? new JValue(0d);
                updatedClosing["servicesDailyTotal"] = autoMetrics["servicesDailyTotal"] ?? new JValue(0d);
                updatedClosing["customerReceiptsTotal"] = autoMetrics["customerReceiptsTotal"] ?? new JValue(0d);
                updatedClosing["cashReturnsTotal"] = autoMetrics["cashReturnsTotal"] ?? new JValue(0d);
                updatedClosing["customerPaymentsIn"] = autoMetrics["customerPaymentsIn"] ?? new JValue(0d);
                updatedClosing["expectedCashInDrawer"] = autoMetrics["expectedCashInDrawer"] ?? new JValue(0d);
                updatedClosing["creditSalesTotal"] = autoMetrics["creditSalesTotal"] ?? new JValue(0d);
                updatedClosing["creditTelecomTotal"] = autoMetrics["creditTelecomTotal"] ?? new JValue(0d);
                updatedClosing["dailyExpensesTotal"] = autoMetrics["dailyExpensesTotal"] ?? new JValue(0d);
                updatedClosing["operationalExpensesTotal"] = autoMetrics["operationalExpensesTotal"] ?? new JValue(0d);
                updatedClosing["supplierPaymentsTotal"] = autoMetrics["supplierPaymentsTotal"] ?? new JValue(0d);
                updatedClosing["alreadyInMainCashbox"] = MoneyMath.Round(alreadyInCashbox);
                updatedClosing["customFieldsValues"] = updatedValues;
                updatedClosing["customPositiveTotal"] = MoneyMath.Round(customPositive);
                updatedClosing["customNegativeTotal"] = MoneyMath.Round(customNegative);
                updatedClosing["totalAdditions"] = MoneyMath.Round(totalAdditions);
                updatedClosing["totalDeductions"] = MoneyMath.Round(totalDeductions);
                updatedClosing["netAmount"] = MoneyMath.Round(netAmount);
                var activeBookAccounts = accountById.Values.ToList();
                var txsForBook = (transactions ?? new List<JObject>())
                    .Where(t => t != null && !MoneyMath.B(t, "isDeleted") && !MoneyMath.B(t, "isArchived") &&
                        String.IsNullOrWhiteSpace((string)t["annualClosingId"]) &&
                        !String.Equals((string)t["id"], settlementTxId, StringComparison.Ordinal) &&
                        String.CompareOrdinal(ServiceDailyInvoiceEngine.NormalizeDate((string)t["date"]), normalizedDate) <= 0)
                    .ToList();
                txsForBook.Add(settlementTx);
                var refreshedBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(activeBookAccounts, txsForBook, false,
                    invoices, store, (store == null ? null : store["annualClosings"] as JArray)?.OfType<JObject>());
                double refreshedBook;
                if (!refreshedBalances.TryGetValue(cashboxId, out refreshedBook)) refreshedBook = MoneyMath.D(cashbox, "openingBalance");
                refreshedBook = (double)MoneyMath.Round(refreshedBook);
                var hasActualCashBalance = existing["actualCashBalance"] != null && existing["actualCashBalance"].Type != JTokenType.Null;
                var refreshedActual = hasActualCashBalance ? MoneyMath.D(existing, "actualCashBalance") : MoneyMath.D(existing, "actualCashCounted");
                var refreshedDiff = (double)MoneyMath.Round((refreshedActual - refreshedBook));
                updatedClosing["systemCashBalance"] = refreshedBook;
                updatedClosing["bookBalance"] = refreshedBook;
                updatedClosing["difference"] = refreshedDiff;
                updatedClosing["differenceAmount"] = refreshedDiff;
                updatedClosing["surplusAmount"] = Math.Max(0d, refreshedDiff);
                updatedClosing["deficitAmount"] = Math.Max(0d, -refreshedDiff);
                updatedClosing["settlementDelta"] = MoneyMath.Round(settlementDelta);
                updatedClosing["settlementTxId"] = settlementTxId;
                updatedClosing["updatedAt"] = now;
                result.Add(LocalMutation.Upsert("dailyClosings", closingId, updatedClosing));
                result.Add(LocalMutation.Upsert("transactions", settlementTxId, settlementTx));
            }
            return result;
        }

        private static long ParseArchiveTimestamp(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return 0L;
            long value;
            if (Int64.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                return value > 0 && value < 100000000000L ? value * 1000L : value;
            DateTimeOffset parsed;
            return DateTimeOffset.TryParse(token.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out parsed)
                ? parsed.ToUnixTimeMilliseconds() : 0L;
        }

        private static bool IsLaterAdjustment(JObject adjustment, string invoiceDate, string invoiceTime, long invoiceCreatedAt)
        {
            var date = ServiceDailyInvoiceEngine.NormalizeDate((string)adjustment["date"]);
            if (String.CompareOrdinal(date, invoiceDate) > 0) return true;
            if (!String.Equals(date, invoiceDate, StringComparison.Ordinal)) return false;
            var id = (string)adjustment["id"] ?? String.Empty;
            var parts = id.StartsWith("ADJ-", StringComparison.Ordinal) ? id.Substring(4).Split('-') : new string[0];
            long adjustmentTs = 0L;
            if (parts.Length > 0) Int64.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out adjustmentTs);
            if (adjustmentTs > 0 && adjustmentTs < 100000000000L) adjustmentTs *= 1000L;
            if (invoiceCreatedAt > 0 && adjustmentTs > 0) return adjustmentTs > invoiceCreatedAt;
            return String.CompareOrdinal((string)adjustment["time"] ?? String.Empty, invoiceTime) > 0;
        }

        private static Dictionary<string, double> AggregateInvoiceStockRequirements(IEnumerable<JObject> items, IDictionary<string, JObject> productsById)
        {
            var requirements = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var line in items ?? Enumerable.Empty<JObject>())
            {
                var id = (string)line["productId"] ?? String.Empty;
                var qty = MoneyMath.D(line, "qty");
                JObject product;
                productsById.TryGetValue(id, out product);
                var components = line["compositeComponents"] as JArray;
                if ((components == null || components.Count == 0) && product != null && MoneyMath.B(product, "isComposite"))
                    components = product["compositeComponents"] as JArray;
                if (components != null && components.Count > 0)
                {
                    foreach (var component in components.OfType<JObject>())
                    {
                        var componentId = (string)component["productId"] ?? String.Empty;
                        var componentQty = MoneyMath.D(component, "quantity");
                        if (String.IsNullOrWhiteSpace(componentId) || componentQty <= 0d) continue;
                        double old; requirements.TryGetValue(componentId, out old);
                        requirements[componentId] = old + qty * componentQty;
                    }
                }
                else if (!String.IsNullOrWhiteSpace(id))
                {
                    double old; requirements.TryGetValue(id, out old); requirements[id] = old + qty;
                }
            }
            return requirements;
        }

        private static Dictionary<string, double> BuildInvoiceComponentCostContributions(IEnumerable<JObject> items,
            IDictionary<string, JObject> productsById, JObject store)
        {
            var values = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var line in items ?? Enumerable.Empty<JObject>())
            {
                var id = (string)line["productId"] ?? String.Empty;
                var qty = MoneyMath.D(line, "qty");
                JObject product;
                productsById.TryGetValue(id, out product);
                var components = line["compositeComponents"] as JArray;
                if ((components == null || components.Count == 0) && product != null && MoneyMath.B(product, "isComposite"))
                    components = product["compositeComponents"] as JArray;
                if (product != null && MoneyMath.B(product, "isComposite") || (components != null && components.Count > 0))
                {
                    var savedCosts = line["compositeComponentCosts"] as JObject ?? new JObject();
                    foreach (var component in (components ?? new JArray()).OfType<JObject>())
                    {
                        var componentId = (string)component["productId"] ?? String.Empty;
                        JObject baseProduct;
                        if (String.IsNullOrWhiteSpace(componentId) || !productsById.TryGetValue(componentId, out baseProduct)) continue;
                        var savedCost = savedCosts[componentId] == null
                            ? DoubleEntryAndBalanceEngine.ResolveProductUnitCost(baseProduct, store, 0d)
                            : MoneyMath.Safe(savedCosts[componentId]);
                        double old; values.TryGetValue(componentId, out old);
                        values[componentId] = old + qty * MoneyMath.D(component, "quantity") * Math.Max(0d, savedCost);
                    }
                }
                else if (!String.IsNullOrWhiteSpace(id))
                {
                    double old; values.TryGetValue(id, out old);
                    values[id] = old + qty * Math.Max(0d, MoneyMath.D(line, "cost"));
                }
            }
            return values;
        }

        public void RestoreProduct(string productId)
        {
            WithWriteLock(() => RestoreProductCore(productId));
        }

        private void RestoreProductCore(string productId)
        {
            var products = ReadCollection("products");
            var product = products.FirstOrDefault(p => (string)p["id"] == productId && (MoneyMath.B(p, "isDeleted") || MoneyMath.B(p, "isArchived")));
            if (product == null) throw new InvalidOperationException("الصنف غير موجود في الأرشيف أو سلة المحذوفات.");
            ProductCatalogEngine.ValidateProduct(product, products);
            product["isDeleted"] = false;
            product["isArchived"] = false;
            product.Remove("deletedAt");
            product.Remove("archivedAt");
            product["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("products", productId, product) });
        }

        public void SaveCompositeProduct(JObject product)
        {
            WithWriteLock(() => SaveCompositeProductCore(product));
        }

        private void SaveCompositeProductCore(JObject product)
        {
            if (product == null) throw new InvalidOperationException("بيانات الصنف المركب غير متاحة.");
            var compWs = ReadWorkspaceSnapshot("products", "invoices", "stockMovements");
            var snapshot = compWs.Collections;
            var products = snapshot["products"].ToList();
            var store = compWs.Store;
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
                var hasInvoiceHistory = snapshot["invoices"].Where(i => !MoneyMath.B(i, "isDeleted")).Any(i => (i["items"] as JArray ?? new JArray()).OfType<JObject>().Any(line => String.Equals((string)line["productId"], id, StringComparison.Ordinal)));
                var hasMovements = snapshot["stockMovements"].Any(m => !MoneyMath.B(m, "isDeleted") && String.Equals((string)m["productId"], id, StringComparison.Ordinal));
                if (hasStock || hasInvoiceHistory || hasMovements)
                    throw new InvalidOperationException("لا يمكن تحويل صنف أساسي إلى مركب بعد وجود مخزون أو فواتير أو حركات تاريخية؛ أنشئ صنفاً مركباً جديداً للحفاظ على السجلات.");
            }
            var error = CompositeProductEngine.ValidateComponents(product["compositeComponents"] as JArray, products, id);
            if (!String.IsNullOrWhiteSpace(error)) throw new InvalidOperationException(error);
            var savedComposite = (JObject)product.DeepClone();
            savedComposite["isComposite"] = true; savedComposite["currentQty"] = 0d; savedComposite["warehouseQty"] = new JObject();
            savedComposite["avgCost"] = CompositeProductEngine.ResolveCost(savedComposite, products, store);
            savedComposite["purchasePrice"] = MoneyMath.D(savedComposite, "avgCost"); savedComposite["lastPurchasePrice"] = MoneyMath.D(savedComposite, "avgCost");
            savedComposite["isDeleted"] = false; savedComposite["isArchived"] = false; savedComposite["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (String.IsNullOrWhiteSpace((string)savedComposite["code"])) savedComposite["code"] = ProductCatalogEngine.GenerateNextCode(products);
            ProductCatalogEngine.ValidateProduct(savedComposite, products);
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("products", id, savedComposite) };
            AddProductCategoryIfMissing(savedComposite, mutations, Convert.ToInt64(MoneyMath.D(savedComposite, "updatedAt")), store);
            _sync.CommitBatch(mutations);
        }

        public void AdjustStock(string productId, string warehouseId, double newQty, string reason, bool canManageAccounts, string userName)
        {
            WithWriteLock(() => AdjustStockCore(productId, warehouseId, newQty, reason, canManageAccounts, userName));
        }

        private void AdjustStockCore(string productId, string warehouseId, double newQty, string reason, bool canManageAccounts, string userName)
        {
            var workspaceSnapshot = ReadWorkspaceSnapshot("products", "warehouses", "accounts");
            var storeSnapshot = workspaceSnapshot.Store;
            EnsureMutationDateAllowed(DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "تسوية المخزون", storeSnapshot);
            var snapshot = workspaceSnapshot.Collections;
            var mutations = StockAdjustmentEngine.Build(productId, warehouseId, newQty, reason,
                snapshot["products"], snapshot["warehouses"], snapshot["accounts"], storeSnapshot, canManageAccounts, userName);
            _sync.CommitBatch(mutations);
        }

        public void AdjustStockBatch(bool isSurplus, string warehouseId, IList<Tuple<string, double, double>> items,
            string reason, bool canManageAccounts, string userName)
        {
            WithWriteLock(() => AdjustStockBatchCore(isSurplus, warehouseId, items, reason, canManageAccounts, userName));
        }

        private void AdjustStockBatchCore(bool isSurplus, string warehouseId, IList<Tuple<string, double, double>> items,
            string reason, bool canManageAccounts, string userName)
        {
            var workspaceSnapshot = ReadWorkspaceSnapshot("products", "warehouses", "accounts", "transactions", "invoices", "dailyClosings");
            var storeSnapshot = workspaceSnapshot.Store;
            var date = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            EnsureMutationDateAllowed(date, "تسوية الجرد الجماعية", storeSnapshot);
            var snapshot = workspaceSnapshot.Collections;
            var mutations = StockAdjustmentEngine.BuildBatch(isSurplus, warehouseId, items, reason,
                snapshot["products"], snapshot["warehouses"], snapshot["accounts"], storeSnapshot, canManageAccounts, userName);
            // Android refreshes the current daily-close record after posting the batch journal.
            // Keep the refreshed close in this same SQLite/outbox commit to avoid a stale close.
            if (mutations.Any(x => x != null && x.Collection == "transactions" && x.Operation == "UPSERT"))
                mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(date, mutations,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), snapshot, storeSnapshot));
            _sync.CommitBatch(mutations);
        }

        public JObject SaveDailyJournalEntry(string id, string name, double amount, string date, string time, string details)
        {
            return WithWriteLock(() => SaveDailyJournalEntryCore(id, name, amount, date, time, details));
        }

        private JObject SaveDailyJournalEntryCore(string id, string name, double amount, string date, string time, string details)
        {
            var workspaceSnapshot = ReadWorkspaceSnapshot("accounts", "invoices", "transactions", "dailyClosings", "dailyJournalEntries");
            var storeSnapshot = workspaceSnapshot.Store;
            EnsureMutationDateAllowed(date, "حفظ قيد اليومية", storeSnapshot);
            var entrySnapshot = workspaceSnapshot.Collections;
            var existing = String.IsNullOrWhiteSpace(id) ? null : entrySnapshot["dailyJournalEntries"].FirstOrDefault(x => (string)x["id"] == id);
            if (!String.IsNullOrWhiteSpace(id) && existing == null) throw new InvalidOperationException("قيد اليومية المطلوب تعديله غير موجود؛ لم يتم إنشاء سجل بديل بالمعرف نفسه.");
            if (existing != null && (MoneyMath.B(existing, "isDeleted") || MoneyMath.B(existing, "isArchived"))) throw new InvalidOperationException("قيد اليومية محذوف أو مؤرشف؛ لا يمكن إحياؤه من محرر اليومية.");
            var oldDjDate = existing != null ? ServiceDailyInvoiceEngine.NormalizeDate((string)existing["date"] ?? String.Empty) : null;
            if (existing != null) EnsureMutationDateAllowed((string)existing["date"] ?? String.Empty, "تعديل قيد اليومية", storeSnapshot);
            var entry = DailyJournalEntryEngine.Build(id, name, amount, date, time, details, existing);
            var djMutations = new List<LocalMutation> { LocalMutation.Upsert("dailyJournalEntries", (string)entry["id"], entry) };
            var djNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var newDjDate = ServiceDailyInvoiceEngine.NormalizeDate((string)entry["date"] ?? String.Empty);
            if (!String.IsNullOrWhiteSpace(oldDjDate) && !String.Equals(oldDjDate, newDjDate, StringComparison.Ordinal))
                djMutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(oldDjDate, djMutations, djNow, entrySnapshot, storeSnapshot));
            if (!String.IsNullOrWhiteSpace(newDjDate))
                djMutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(newDjDate, djMutations, djNow, entrySnapshot, storeSnapshot));
            _sync.CommitBatch(djMutations);
            return entry;
        }

        public void SettleDailyJournalEntry(string id)
        {
            WithWriteLock(() => SettleDailyJournalEntryCore(id));
        }

        private void SettleDailyJournalEntryCore(string id)
        {
            var workspaceSnapshot = ReadWorkspaceSnapshot("accounts", "invoices", "transactions", "dailyClosings", "dailyJournalEntries");
            var entrySnapshot = workspaceSnapshot.Collections;
            var storeSnapshot = workspaceSnapshot.Store;
            var entry = entrySnapshot["dailyJournalEntries"].FirstOrDefault(x => (string)x["id"] == id);
            if (entry == null || MoneyMath.B(entry, "isDeleted") || MoneyMath.B(entry, "isArchived")) throw new InvalidOperationException("قيد اليومية غير موجود أو محذوف أو مؤرشف.");
            EnsureMutationDateAllowed((string)entry["date"] ?? String.Empty, "تسديد قيد اليومية", storeSnapshot);
            var updated = DailyJournalEntryEngine.Settle(entry);
            var settleMutations = new List<LocalMutation> { LocalMutation.Upsert("dailyJournalEntries", id, updated) };
            AppendDailyJournalNotifCleanup(id, settleMutations);
            var settleDate = ServiceDailyInvoiceEngine.NormalizeDate((string)entry["date"] ?? String.Empty);
            if (!String.IsNullOrWhiteSpace(settleDate))
                settleMutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(settleDate, settleMutations, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), entrySnapshot, storeSnapshot));
            _sync.CommitBatch(settleMutations);
        }

        public void ArchiveDailyJournalEntry(string id)
        {
            WithWriteLock(() => ArchiveDailyJournalEntryCore(id));
        }

        private void ArchiveDailyJournalEntryCore(string id)
        {
            var workspaceSnapshot = ReadWorkspaceSnapshot("dailyJournalEntries", "transactions", "accounts", "invoices", "dailyClosings");
            var entrySnapshot = workspaceSnapshot.Collections;
            var storeSnapshot = workspaceSnapshot.Store;
            var entry = entrySnapshot["dailyJournalEntries"].FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (entry == null || MoneyMath.B(entry, "isDeleted") || MoneyMath.B(entry, "isArchived")) throw new InvalidOperationException("قيد اليومية غير موجود أو محذوف أو مؤرشف.");
            var entryDate = (string)entry["date"] ?? String.Empty;
            EnsureMutationDateAllowed(entryDate, "أرشفة قيد اليومية", storeSnapshot);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var updated = DailyJournalEntryEngine.Archive(entry);
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("dailyJournalEntries", id, updated) };
            AppendDailyJournalNotifCleanup(id, mutations);
            var txId = (string)entry["txId"] ?? String.Empty;
            var settlementTxId = (string)entry["settlementTxId"] ?? String.Empty;
            var linkedTx = entrySnapshot["transactions"].Where(t =>
                !MoneyMath.B(t, "isDeleted") && !MoneyMath.B(t, "isArchived") &&
                (String.Equals((string)t["djEntryId"], id, StringComparison.Ordinal) ||
                 (!String.IsNullOrWhiteSpace(txId) && String.Equals((string)t["id"], txId, StringComparison.Ordinal)) ||
                 (!String.IsNullOrWhiteSpace(settlementTxId) && String.Equals((string)t["id"], settlementTxId, StringComparison.Ordinal)))).ToList();
            foreach (var tx in linkedTx)
            {
                var updatedTx = (JObject)tx.DeepClone();
                updatedTx["isArchived"] = true;
                updatedTx["archivedAt"] = now;
                updatedTx["updatedAt"] = now;
                mutations.Add(LocalMutation.Upsert("transactions", (string)tx["id"], updatedTx));
            }
            if (!String.IsNullOrWhiteSpace(entryDate))
                mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(entryDate, mutations, now, entrySnapshot, storeSnapshot));
            _sync.CommitBatch(mutations);
        }

        public void RestoreDailyJournalEntry(string id)
        {
            WithWriteLock(() => RestoreDailyJournalEntryCore(id));
        }

        private void RestoreDailyJournalEntryCore(string id)
        {
            var workspaceSnapshot = ReadWorkspaceSnapshot("dailyJournalEntries", "transactions", "accounts", "invoices", "dailyClosings");
            var snapshot = workspaceSnapshot.Collections;
            var store = workspaceSnapshot.Store;
            var entry = snapshot["dailyJournalEntries"].FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (entry == null || MoneyMath.B(entry, "isDeleted") || !MoneyMath.B(entry, "isArchived"))
                throw new InvalidOperationException("قيد اليومية غير موجود في الأرشيف أو محذوف نهائياً.");
            var date = NormalizeRequiredMutationDate((string)entry["date"], "استعادة قيد اليومية");
            EnsureMutationDateAllowed(date, "استعادة قيد اليومية", store);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var updated = (JObject)entry.DeepClone();
            updated["isArchived"] = false;
            updated.Remove("archivedAt");
            updated["updatedAt"] = now;
            var linkedIds = new HashSet<string>(new[] { (string)entry["txId"], (string)entry["settlementTxId"] }
                .Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var linked = snapshot["transactions"].Where(x => linkedIds.Contains((string)x["id"]) || String.Equals((string)x["djEntryId"], id, StringComparison.Ordinal)).ToList();
            if (linked.Any(x => MoneyMath.B(x, "isDeleted")))
                throw new InvalidOperationException("لا يمكن استعادة قيد اليومية لأن إحدى حركاته المرتبطة محذوفة منطقياً.");
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("dailyJournalEntries", id, updated) };
            var changedTransactions = new List<JObject>();
            foreach (var tx in linked.Where(x => MoneyMath.B(x, "isArchived")))
            {
                var copy = (JObject)tx.DeepClone(); copy["isArchived"] = false; copy.Remove("archivedAt"); copy["updatedAt"] = now;
                changedTransactions.Add(copy);
                mutations.Add(LocalMutation.Upsert("transactions", (string)copy["id"], copy));
            }
            mutations.AddRange(BuildDailyClosingRefreshMutationsAfterRestore(date, changedTransactions, null, now, snapshot, store));
            _sync.CommitBatch(mutations);
        }

        public void RestoreDailyClosing(string id)
        {
            WithWriteLock(() => RestoreDailyClosingCore(id));
        }

        private void RestoreDailyClosingCore(string id)
        {
            var dcWs = ReadWorkspaceSnapshot("dailyClosings", "accounts", "transactions");
            var snapshot = dcWs.Collections;
            var store = dcWs.Store;
            var closing = snapshot["dailyClosings"].FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (closing == null || MoneyMath.B(closing, "isDeleted") || !MoneyMath.B(closing, "isArchived"))
                throw new InvalidOperationException("محضر الإغلاق غير موجود في الأرشيف أو محذوف منطقياً.");
            var date = NormalizeRequiredMutationDate((string)closing["date"], "استعادة الإغلاق اليومي");
            EnsureMutationDateAllowed(date, "استعادة الإغلاق اليومي", store);
            var cashboxId = (string)closing["cashboxId"] ?? String.Empty;
            if (String.IsNullOrWhiteSpace(cashboxId) || !snapshot["accounts"].Any(a => String.Equals((string)a["id"], cashboxId, StringComparison.Ordinal) && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active"))))
                throw new InvalidOperationException("لا يمكن استعادة الإغلاق لأن الصندوق المرتبط غير موجود أو مؤرشف أو غير نشط.");
            var duplicate = snapshot["dailyClosings"].Any(x => !String.Equals((string)x["id"], id, StringComparison.Ordinal) &&
                !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") &&
                NormalizeQuickSaleDate((string)x["date"]) == date &&
                String.Equals((string)x["cashboxId"] ?? String.Empty, cashboxId, StringComparison.Ordinal));
            if (duplicate) throw new InvalidOperationException("يوجد إغلاق نشط للصندوق نفسه في التاريخ نفسه؛ لم تتم الاستعادة لتجنب تكرار الإغلاق.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var txIds = new HashSet<string>(new[] { (string)closing["settlementTxId"], (string)closing["transferTxId"] }.Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var linked = snapshot["transactions"].Where(x => txIds.Contains((string)x["id"]) || String.Equals((string)x["dailyClosingId"], id, StringComparison.Ordinal)).ToList();
            if (linked.Any(x => MoneyMath.B(x, "isDeleted")))
                throw new InvalidOperationException("توجد حركة مرتبطة بالإغلاق محذوفة منطقياً؛ راجع القيود المرتبطة قبل الاستعادة.");
            var restored = (JObject)closing.DeepClone(); restored["isArchived"] = false; restored.Remove("archivedAt"); restored["updatedAt"] = now;
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("dailyClosings", id, restored) };
            foreach (var tx in linked.Where(x => MoneyMath.B(x, "isArchived")))
            {
                var copy = (JObject)tx.DeepClone(); copy["isArchived"] = false; copy.Remove("archivedAt"); copy["updatedAt"] = now;
                mutations.Add(LocalMutation.Upsert("transactions", (string)copy["id"], copy));
            }
            _sync.CommitBatch(mutations);
        }

        public void RestoreArchivedManualTransaction(string id)
        {
            WithWriteLock(() => RestoreArchivedManualTransactionCore(id));
        }

        private void RestoreArchivedManualTransactionCore(string id)
        {
            var txWs = ReadWorkspaceSnapshot("transactions", "accounts", "invoices", "dailyClosings");
            var snapshot = txWs.Collections;
            var store = txWs.Store;
            var tx = snapshot["transactions"].FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (tx == null || MoneyMath.B(tx, "isDeleted") || !MoneyMath.B(tx, "isArchived"))
                throw new InvalidOperationException("الحركة غير موجودة في الأرشيف أو محذوفة منطقياً.");
            if (!String.IsNullOrWhiteSpace((string)tx["invoiceId"]) || !String.IsNullOrWhiteSpace((string)tx["dailyClosingId"]))
                throw new InvalidOperationException("هذه الحركة مرتبطة بفاتورة أو إغلاق يومي؛ لا تستعدها منفردة حتى لا تختل الحسابات.");
            var type = (string)tx["type"] ?? String.Empty;
            if (!String.Equals(type, "manual_journal", StringComparison.OrdinalIgnoreCase) && !IsEditablePartyVoucherType(type))
                throw new InvalidOperationException("هذا النوع من الحركات لا يمكن استعادته منفرداً بأمان.");
            var lines = tx["lines"] as JArray;
            if (!DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines))
                throw new InvalidOperationException("لا يمكن استعادة الحركة لأن قيدها غير موجود أو غير متوازن. لم يتم تغيير السجل.");
            var activeAccountIds = new HashSet<string>(snapshot["accounts"]
                .Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")))
                .Select(a => (string)a["id"] ?? String.Empty), StringComparer.Ordinal);
            var referencedAccountIds = new HashSet<string>(lines.OfType<JObject>().Select(line => (string)line["accountId"] ?? String.Empty), StringComparer.Ordinal);
            foreach (var key in new[] { "partyId", "counterAccountId", "fromAccountId", "toAccountId" })
            {
                var accountId = (string)tx[key];
                if (!String.IsNullOrWhiteSpace(accountId)) referencedAccountIds.Add(accountId);
            }
            if (referencedAccountIds.Any(accountId => String.IsNullOrWhiteSpace(accountId) || !activeAccountIds.Contains(accountId)))
                throw new InvalidOperationException("لا يمكن استعادة الحركة لأن أحد الحسابات المرتبطة غير موجود أو مؤرشف أو غير نشط.");
            EnsureMutationDateAllowed((string)tx["date"] ?? String.Empty, "استعادة الحركة المحاسبية", store);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var copy = (JObject)tx.DeepClone(); copy["isArchived"] = false; copy.Remove("archivedAt"); copy["updatedAt"] = now;
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("transactions", id, copy) };
            mutations.AddRange(BuildDailyClosingRefreshMutationsAfterRestore(ServiceDailyInvoiceEngine.NormalizeDate((string)tx["date"]),
                new List<JObject> { copy }, null, now, snapshot, store));
            _sync.CommitBatch(mutations);
        }

        public void RestoreServiceOrder(string id, string userName)
        {
            WithWriteLock(() => RestoreServiceOrderCore(id, userName));
        }

        private void RestoreServiceOrderCore(string id, string userName)
        {
            var srvWs = ReadWorkspaceSnapshot("serviceOrders", "printingCopyRecordsV31", "accounts", "invoices", "transactions", "dailyClosings");
            var snapshot = srvWs.Collections;
            var store = srvWs.Store;
            var order = snapshot["serviceOrders"].FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (order == null || (!MoneyMath.B(order, "isArchived") && !MoneyMath.B(order, "isDeleted")))
                throw new InvalidOperationException("طلب الخدمة غير موجود في الأرشيف.");
            var date = String.IsNullOrWhiteSpace((string)order["deliveredDate"]) ? (string)order["date"] : (string)order["deliveredDate"];
            date = NormalizeRequiredMutationDate(date, "استعادة طلب الخدمة");
            EnsureMutationDateAllowed(date, "استعادة طلب الخدمة", store);
            var restored = (JObject)order.DeepClone();
            restored["isDeleted"] = false; restored["isArchived"] = false; restored.Remove("deletedAt"); restored.Remove("archivedAt");
            restored["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var orders = snapshot["serviceOrders"].Where(x => !String.Equals((string)x["id"], id, StringComparison.Ordinal)).ToList();
            orders.Add(restored);
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("serviceOrders", id, restored) };
            if (String.Equals((string)restored["status"], "delivered", StringComparison.OrdinalIgnoreCase))
            {
                var day = ServiceDailyInvoiceEngine.NormalizeDate(String.IsNullOrWhiteSpace((string)restored["deliveredDate"]) ? (string)restored["date"] : (string)restored["deliveredDate"]);
                var generatedChanges = BuildDailyServiceInvoiceChanges(day, orders, null, userName, snapshot, store).ToList();
                mutations.AddRange(generatedChanges);
                mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(day, generatedChanges,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), snapshot, store));
            }
            _sync.CommitBatch(mutations);
        }

        /// <summary>
        /// Permanently removes an archived entity only after checking all accounting, stock,
        /// service and date-lock dependencies. The archive permission and the entity permission
        /// are both required; the owner-only rules for capital/opening entries are enforced here.
        /// </summary>
        public void HardDeleteArchivedEntity(string entityType, string id, bool canManageTrashArchive,
            bool canManageEntity, bool isOwner, string userName)
        {
            WithWriteLock(() => HardDeleteArchivedEntityCore(entityType, id, canManageTrashArchive, canManageEntity, isOwner, userName));
        }

        private void HardDeleteArchivedEntityCore(string entityType, string id, bool canManageTrashArchive, bool canManageEntity, bool isOwner, string userName)
        {
            if (!canManageTrashArchive) throw new UnauthorizedAccessException("لا تملك صلاحية إدارة الأرشيف والحذف النهائي.");
            if (String.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("معرف السجل المطلوب حذفه غير صالح.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Every dependency check below operates on one parsed snapshot. This avoids rereading
            // and reparsing the complete accounting history once per dependency condition.
            var archiveWs = ReadWorkspaceSnapshot("dailyClosings", "accounts", "products", "invoices", "transactions",
                "stockMovements", "stockAdjustments", "dailyJournalEntries", "dailyRepaymentSchedules", "serviceOrders",
                "printingCopyRecordsV31");
            var archiveSnapshot = archiveWs.Collections;
            var storeSnapshot = archiveWs.Store;
            var closings = archiveSnapshot["dailyClosings"];
            var accounts = archiveSnapshot["accounts"];
            var products = archiveSnapshot["products"];
            var invoices = archiveSnapshot["invoices"];
            var transactions = archiveSnapshot["transactions"];
            var stockMovements = archiveSnapshot["stockMovements"];
            var stockAdjustments = archiveSnapshot["stockAdjustments"];
            var dailyJournalEntries = archiveSnapshot["dailyJournalEntries"];
            var dailyRepaymentSchedules = archiveSnapshot["dailyRepaymentSchedules"];
            var serviceOrders = archiveSnapshot["serviceOrders"];

            if (!canManageEntity && !isOwner)
                throw new UnauthorizedAccessException("لا تملك صلاحية حذف هذا النوع من السجلات نهائياً.");

            if (entityType == "daily_closing")
            {
                var closing = closings.FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
                if (closing == null || MoneyMath.B(closing, "isDeleted") || !MoneyMath.B(closing, "isArchived"))
                    throw new InvalidOperationException("لا يمكن الحذف النهائي إلا لإغلاق موجود في الأرشيف.");
                DeleteDailyClosingFromSnapshot(id, now, archiveSnapshot, storeSnapshot);
                return;
            }

            if (entityType == "account")
            {
                var account = accounts.FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
                if (account == null || MoneyMath.B(account, "isDeleted") || !MoneyMath.B(account, "isArchived"))
                    throw new InvalidOperationException("لا يمكن الحذف النهائي إلا لحساب موجود في الأرشيف.");
                if (CoreProtectedAccountIds.Contains(id)) throw new InvalidOperationException("الحساب نظامي أساسي ولا يسمح بحذفه نهائياً.");
                if (Math.Abs(MoneyMath.D(account, "openingBalance")) > 0.005d)
                    throw new InvalidOperationException("لا يمكن حذف الحساب لأن لديه رصيداً افتتاحياً. احتفظ به في الأرشيف للمحافظة على التاريخ.");
                var hasReferences = transactions.Any(tx => !MoneyMath.B(tx, "isDeleted") &&
                    (String.Equals((string)tx["fromAccountId"], id, StringComparison.Ordinal) ||
                     String.Equals((string)tx["toAccountId"], id, StringComparison.Ordinal) ||
                     String.Equals((string)tx["partyId"], id, StringComparison.Ordinal) ||
                     String.Equals((string)tx["counterAccountId"], id, StringComparison.Ordinal) ||
                     (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Any(line => String.Equals((string)line["accountId"], id, StringComparison.Ordinal)))) ||
                    invoices.Any(inv => !MoneyMath.B(inv, "isDeleted") &&
                        (String.Equals((string)inv["partyId"], id, StringComparison.Ordinal) || String.Equals((string)inv["receiveAccountId"], id, StringComparison.Ordinal))) ||
                    dailyJournalEntries.Any(x => !MoneyMath.B(x, "isDeleted") && String.Equals((string)x["accountId"], id, StringComparison.Ordinal)) ||
                    dailyRepaymentSchedules.Any(x => !MoneyMath.B(x, "isDeleted") && String.Equals((string)x["partyId"], id, StringComparison.Ordinal)) ||
                    products.Any(x => !MoneyMath.B(x, "isDeleted") && String.Equals((string)x["supplierId"], id, StringComparison.Ordinal));
                if (hasReferences) throw new InvalidOperationException("لا يمكن حذف الحساب نهائياً لوجود فاتورة أو حركة أو قيد أو سجل مرتبط به. الأرشفة هي الخيار الآمن.");
                var store = storeSnapshot;
                var mutations = new List<LocalMutation> { LocalMutation.Delete("accounts", id) };
                if (String.Equals((string)store["defaultCashboxId"], id, StringComparison.Ordinal))
                    mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["defaultCashboxId"] = JValue.CreateNull(), ["storeUpdatedAt"] = now }));
                _sync.CommitBatch(mutations);
                return;
            }

            if (entityType == "product")
            {
                var product = products.FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
                if (product == null || MoneyMath.B(product, "isDeleted") || !MoneyMath.B(product, "isArchived"))
                    throw new InvalidOperationException("لا يمكن الحذف النهائي إلا لصنف موجود في الأرشيف.");
                var warehouseQty = product["warehouseQty"] as JObject;
                var hasQty = Math.Abs(MoneyMath.D(product, "currentQty")) > 0.000001d ||
                    (warehouseQty != null && warehouseQty.Properties().Any(x => Math.Abs(MoneyMath.Safe(x.Value)) > 0.000001d));
                var hasReferences = invoices.Any(inv => !MoneyMath.B(inv, "isDeleted") &&
                        (inv["items"] as JArray ?? new JArray()).OfType<JObject>().Any(line => String.Equals((string)line["productId"], id, StringComparison.Ordinal))) ||
                    stockMovements.Any(x => !MoneyMath.B(x, "isDeleted") && String.Equals((string)x["productId"], id, StringComparison.Ordinal)) ||
                    stockAdjustments.Any(x => !MoneyMath.B(x, "isDeleted") && String.Equals((string)x["productId"], id, StringComparison.Ordinal)) ||
                    products.Any(x => !String.Equals((string)x["id"], id, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && MoneyMath.B(x, "isComposite") &&
                        (x["compositeComponents"] as JArray ?? new JArray()).OfType<JObject>().Any(line => String.Equals((string)line["productId"], id, StringComparison.Ordinal)));
                if (hasQty || hasReferences) throw new InvalidOperationException("لا يمكن حذف الصنف نهائياً بسبب كمية مخزنية أو فاتورة أو حركة أو تسوية أو ارتباط بصنف مركب.");
                _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Delete("products", id) });
                return;
            }

            if (entityType == "transaction")
            {
                var tx = transactions.FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
                if (tx == null || MoneyMath.B(tx, "isDeleted") || !MoneyMath.B(tx, "isArchived"))
                    throw new InvalidOperationException("لا يمكن الحذف النهائي إلا لحركة موجودة في الأرشيف.");
                var type = (string)tx["type"] ?? String.Empty;
                var allowedTypes = new[] { "manual_journal", "voucher_receipt", "voucher_payment", "customer_payout", "customer_payment", "supplier_credit_lahu", "supplier_payment", "capital_add", "capital_withdraw", "expense", "daily_expense", "expense_refund" };
                if (!allowedTypes.Contains(type, StringComparer.OrdinalIgnoreCase) ||
                    !String.IsNullOrWhiteSpace((string)tx["invoiceId"]) || !String.IsNullOrWhiteSpace((string)tx["dailyClosingId"]) || !String.IsNullOrWhiteSpace((string)tx["djEntryId"]))
                    throw new InvalidOperationException("هذه الحركة مرتبطة بمصدر أو ليست حركة مستقلة مسموحاً بحذفها من الأرشيف.");
                if (type.StartsWith("capital", StringComparison.OrdinalIgnoreCase) || type.StartsWith("opening", StringComparison.OrdinalIgnoreCase) ||
                    type.StartsWith("owner_drawing", StringComparison.OrdinalIgnoreCase) ||
                    (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Any(line => String.Equals((string)line["accountId"], "ACC-CAP-DRAW", StringComparison.Ordinal)))
                {
                    if (!isOwner) throw new UnauthorizedAccessException("حذف قيود رأس المال والسحب والافتتاح متاح للمالك فقط.");
                }
                if (!DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(tx["lines"] as JArray))
                    throw new InvalidOperationException("لا يمكن حذف الحركة لأن القيد غير متوازن أو ناقص.");
                var linked = invoices.Any(x => !MoneyMath.B(x, "isDeleted") && (String.Equals((string)x["txId"], id, StringComparison.Ordinal) || String.Equals((string)x["paymentTxId"], id, StringComparison.Ordinal))) ||
                    closings.Any(x => !MoneyMath.B(x, "isDeleted") && (String.Equals((string)x["settlementTxId"], id, StringComparison.Ordinal) || String.Equals((string)x["transferTxId"], id, StringComparison.Ordinal) || String.Equals((string)x["id"], (string)tx["dailyClosingId"], StringComparison.Ordinal))) ||
                    dailyJournalEntries.Any(x => !MoneyMath.B(x, "isDeleted") && (String.Equals((string)x["txId"], id, StringComparison.Ordinal) || String.Equals((string)x["settlementTxId"], id, StringComparison.Ordinal))) ||
                    stockAdjustments.Any(x => !MoneyMath.B(x, "isDeleted") && String.Equals((string)x["txId"], id, StringComparison.Ordinal));
                if (linked) throw new InvalidOperationException("الحركة مرتبطة بسجل مصدر أو تسوية؛ احذف السجل الأصلي من قسمه.");
                EnsureMutationDateAllowed((string)tx["date"] ?? String.Empty, "الحذف النهائي للحركة", storeSnapshot);
                var txGuardDate = NormalizeQuickSaleDate((string)tx["date"]);
                if (!String.IsNullOrWhiteSpace(txGuardDate) && closings.Any(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && NormalizeQuickSaleDate((string)x["date"]) == txGuardDate))
                    throw new InvalidOperationException("لا يمكن حذف حركة من يوم مغلق. احتفظ بها في الأرشيف حتى لا يتغير محضر الإغلاق.");
                _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Delete("transactions", id) });
                return;
            }

            if (entityType == "daily_journal")
            {
                if (!canManageEntity) throw new UnauthorizedAccessException("لا تملك صلاحية إدارة دفتر اليومية.");
                var entry = dailyJournalEntries.FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
                if (entry == null || MoneyMath.B(entry, "isDeleted") || !MoneyMath.B(entry, "isArchived"))
                    throw new InvalidOperationException("لا يمكن الحذف النهائي إلا لقيد يومية موجود في الأرشيف.");
                EnsureMutationDateAllowed((string)entry["date"] ?? String.Empty, "الحذف النهائي لقيد اليومية", storeSnapshot);
                var djGuardDate = NormalizeQuickSaleDate((string)entry["date"]);
                if (!String.IsNullOrWhiteSpace(djGuardDate) && closings.Any(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && NormalizeQuickSaleDate((string)x["date"]) == djGuardDate))
                    throw new InvalidOperationException("لا يمكن حذف قيد يومية من يوم مغلق. احتفظ به في الأرشيف حتى لا يتغير محضر الإغلاق.");
                var linkedIds = new HashSet<string>(new[] { (string)entry["txId"], (string)entry["settlementTxId"] }.Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
                var linkedTransactions = transactions.Where(x => linkedIds.Contains((string)x["id"]) || String.Equals((string)x["djEntryId"], id, StringComparison.Ordinal)).ToList();
                if (linkedTransactions.Any(x => !String.IsNullOrWhiteSpace((string)x["invoiceId"]) || !String.IsNullOrWhiteSpace((string)x["dailyClosingId"]) ||
                    stockAdjustments.Any(adj => !MoneyMath.B(adj, "isDeleted") && String.Equals((string)adj["txId"], (string)x["id"], StringComparison.Ordinal))))
                    throw new InvalidOperationException("قيد اليومية مرتبط بفاتورة أو إغلاق أو تسوية مخزنية؛ لا يمكن حذفه نهائياً من الأرشيف.");
                var mutations = new List<LocalMutation> { LocalMutation.Delete("dailyJournalEntries", id) };
                foreach (var linkedTx in linkedTransactions) mutations.Add(LocalMutation.Delete("transactions", (string)linkedTx["id"]));
                AppendDailyJournalNotifCleanup(id, mutations);
                var archivedDjDate = ServiceDailyInvoiceEngine.NormalizeDate((string)entry["date"] ?? String.Empty);
                if (!String.IsNullOrWhiteSpace(archivedDjDate))
                    mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(archivedDjDate, mutations, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                _sync.CommitBatch(mutations);
                return;
            }

            if (entityType == "service_order")
            {
                if (!canManageEntity) throw new UnauthorizedAccessException("لا تملك صلاحية إدارة طلبات الخدمة.");
                var order = serviceOrders.FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
                if (order == null || MoneyMath.B(order, "isDeleted") || !MoneyMath.B(order, "isArchived"))
                    throw new InvalidOperationException("لا يمكن الحذف النهائي إلا لطلب خدمة موجود في الأرشيف.");
                var orderDate = String.IsNullOrWhiteSpace((string)order["deliveredDate"]) ? (string)order["date"] : (string)order["deliveredDate"];
                EnsureMutationDateAllowed(orderDate ?? String.Empty, "الحذف النهائي لطلب الخدمة", storeSnapshot);
                var date = ServiceDailyInvoiceEngine.NormalizeDate(orderDate);
                if (closings.Any(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && NormalizeQuickSaleDate((string)x["date"]) == date))
                    throw new InvalidOperationException("لا يمكن حذف طلب خدمة من يوم مغلق قبل مراجعة محضر الإغلاق.");
                var remainingOrders = serviceOrders.Where(x => !String.Equals((string)x["id"], id, StringComparison.Ordinal)).ToList();
                var mutations = new List<LocalMutation> { LocalMutation.Delete("serviceOrders", id) };
                if (String.Equals((string)order["status"], "delivered", StringComparison.OrdinalIgnoreCase))
                    mutations.AddRange(BuildDailyServiceInvoiceChanges(date, remainingOrders, null, userName, archiveSnapshot, storeSnapshot));
                _sync.CommitBatch(mutations);
                return;
            }

            if (entityType == "invoice")
            {
                var invoice = invoices.FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
                if (invoice == null || MoneyMath.B(invoice, "isDeleted") || !MoneyMath.B(invoice, "isArchived"))
                    throw new InvalidOperationException("لا يمكن الحذف النهائي إلا لفاتورة موجودة في الأرشيف.");
                if (MoneyMath.B(invoice, "isProgrammingAndPrintingDailyInvoiceV31") || id.StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal))
                    throw new InvalidOperationException("فاتورة خدمات اليوم مولّدة من سجلات الخدمة والطباعة؛ احذف أو عدّل السجلات المصدرية بدلاً منها.");
                if (!String.IsNullOrWhiteSpace((string)invoice["paymentTxId"]) && !String.Equals((string)invoice["paymentTxId"], (string)invoice["txId"], StringComparison.Ordinal))
                    throw new InvalidOperationException("للفاتورة سند قبض مستقل؛ يلزم عكس سند القبض والفاتورة معاً من محرر الفاتورة قبل الحذف النهائي.");
                var invoiceDate = NormalizeRequiredMutationDate((string)invoice["date"], "الحذف النهائي للفاتورة");
                EnsureMutationDateAllowed(invoiceDate, "الحذف النهائي للفاتورة", storeSnapshot);
                var invGuardDate = NormalizeQuickSaleDate((string)invoice["date"]);
                if (!String.IsNullOrWhiteSpace(invGuardDate) && closings.Any(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && NormalizeQuickSaleDate((string)x["date"]) == invGuardDate))
                    throw new InvalidOperationException("لا يمكن حذف فاتورة من يوم مغلق حتى لا يتغير محضر الإغلاق.");
                var linkedTransactions = transactions.Where(x =>
                    String.Equals((string)x["invoiceId"], id, StringComparison.Ordinal) ||
                    String.Equals((string)x["id"], (string)invoice["txId"], StringComparison.Ordinal)).ToList();
                var primaryTxId = (string)invoice["txId"] ?? String.Empty;
                if (linkedTransactions.Any(x => !MoneyMath.B(x, "isDeleted") &&
                    !String.Equals((string)x["id"], primaryTxId, StringComparison.Ordinal)))
                    throw new InvalidOperationException("توجد حركات مالية إضافية مرتبطة بالفاتورة؛ لا يمكن حذفها نهائياً منفردة.");
                // The invoice is already archived, so its stock/cost effects were reversed
                // when it entered the archive. Hard deletion must only remove its records.
                var mutations = new List<LocalMutation> { LocalMutation.Delete("invoices", id) };
                foreach (var linkedTransaction in linkedTransactions)
                {
                    var linkedTransactionId = (string)linkedTransaction["id"];
                    if (!String.IsNullOrWhiteSpace(linkedTransactionId))
                        mutations.Add(LocalMutation.Delete("transactions", linkedTransactionId));
                }
                var invoiceMovementPrefix = "MOV-INV-" + id + "-";
                var returnMovementPrefix = "MOV-RET-" + id + "-";
                foreach (var movement in stockMovements)
                {
                    var movementId = (string)movement["id"];
                    if (!String.IsNullOrWhiteSpace(movementId) &&
                        (movementId.StartsWith(invoiceMovementPrefix, StringComparison.Ordinal) ||
                         movementId.StartsWith(returnMovementPrefix, StringComparison.Ordinal)))
                        mutations.Add(LocalMutation.Delete("stockMovements", movementId));
                }
                if (!String.IsNullOrWhiteSpace(invoiceDate))
                    mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(invoiceDate, mutations, now, archiveSnapshot, storeSnapshot));
                _sync.CommitBatch(mutations);
                return;
            }

            throw new InvalidOperationException("نوع السجل غير مدعوم للحذف النهائي من الأرشيف.");
        }

        public void DeleteDailyJournalEntry(string id)
        {
            WithWriteLock(() => DeleteDailyJournalEntryCore(id));
        }

        private void DeleteDailyJournalEntryCore(string id)
        {
            var ws = ReadWorkspaceSnapshot("dailyJournalEntries", "transactions", "accounts", "invoices", "dailyClosings");
            var snapshot = ws.Collections;
            var storeSnapshot = ws.Store;
            var entry = snapshot["dailyJournalEntries"].FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (entry == null || MoneyMath.B(entry, "isDeleted") || MoneyMath.B(entry, "isArchived")) throw new InvalidOperationException("قيد اليومية غير موجود أو محذوف أو مؤرشف.");
            var entryDate = (string)entry["date"] ?? String.Empty;
            EnsureMutationDateAllowed(entryDate, "حذف قيد اليومية", storeSnapshot);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var mutations = new List<LocalMutation> { LocalMutation.Delete("dailyJournalEntries", id) };
            var txId = (string)entry["txId"] ?? String.Empty;
            var settlementTxId = (string)entry["settlementTxId"] ?? String.Empty;
            var linkedTx = snapshot["transactions"].Where(t =>
                !MoneyMath.B(t, "isDeleted") &&
                (String.Equals((string)t["djEntryId"], id, StringComparison.Ordinal) ||
                 (!String.IsNullOrWhiteSpace(txId) && String.Equals((string)t["id"], txId, StringComparison.Ordinal)) ||
                 (!String.IsNullOrWhiteSpace(settlementTxId) && String.Equals((string)t["id"], settlementTxId, StringComparison.Ordinal)))).ToList();
            foreach (var tx in linkedTx)
            {
                var linkedId = (string)tx["id"] ?? String.Empty;
                if (!String.IsNullOrWhiteSpace(linkedId))
                    mutations.Add(LocalMutation.Delete("transactions", linkedId));
            }
            AppendDailyJournalNotifCleanup(id, mutations);
            if (!String.IsNullOrWhiteSpace(entryDate))
                mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(entryDate, mutations, now, snapshot, storeSnapshot));
            _sync.CommitBatch(mutations);
        }

        private void AppendDailyJournalNotifCleanup(string entryId, IList<LocalMutation> mutations)
        {
            if (String.IsNullOrWhiteSpace(entryId) || mutations == null) return;
            var notifId = "NOTIF_DJ_" + FirebasePaths.Sanitize(entryId);
            if (!String.IsNullOrWhiteSpace(_sync.GetNode("notifications_outbox", notifId)))
                mutations.Add(LocalMutation.Delete("notifications_outbox", notifId));
        }


        public JObject PreviewDailyCashClosing(string date)
        {
            var previewWs = ReadWorkspaceSnapshot("accounts", "transactions", "invoices", "dailyClosings");
            return PreviewDailyCashClosing(date, previewWs.Collections, previewWs.Store);
        }

        private JObject PreviewDailyCashClosing(string date, IDictionary<string, IList<JObject>> snapshot, JObject store, JObject editing = null)
        {
            var normalizedDate = NormalizeRequiredMutationDate(date, "معاينة الإغلاق اليومي");
            DateTime parsed;
            if (!DateTime.TryParseExact(normalizedDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed) || parsed.Date > DateTime.Today)
                throw new InvalidOperationException("تاريخ الإغلاق غير صحيح أو يقع في المستقبل.");
            if (snapshot == null || store == null) { var fallbackWs = ReadWorkspaceSnapshot("accounts", "transactions", "invoices", "dailyClosings"); snapshot = snapshot ?? fallbackWs.Collections; store = store ?? fallbackWs.Store; }
            var allAccounts = snapshot["accounts"];
            var allTransactions = snapshot["transactions"];
            var editingId = editing == null ? String.Empty : (string)editing["id"] ?? String.Empty;
            if (editing != null)
            {
                // عند التعديل تُستبعد قيود المحضر نفسه حتى لا يُحتسب مرتين.
                var ownIds = new[] { (string)editing["settlementTxId"], (string)editing["transferTxId"] };
                allTransactions = allTransactions.Where(t => !String.Equals((string)t["dailyClosingId"], editingId, StringComparison.Ordinal) &&
                    !ownIds.Contains((string)t["id"])).ToList();
            }
            var accounts = allAccounts.Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active"))).ToList();
            var preferredCashId = (string)store["defaultCashboxId"] ?? String.Empty;
            var editingCashId = editing == null ? String.Empty : (string)editing["cashboxId"] ?? String.Empty;
            if (editingCashId.Length > 0)
            {
                if (!accounts.Any(a => String.Equals((string)a["id"], editingCashId, StringComparison.Ordinal)))
                    throw new InvalidOperationException("الحساب النقدي لهذا المحضر لم يعد نشطاً؛ فعّله أولاً ثم عدّل الإغلاق.");
                preferredCashId = editingCashId;
            }
            var cashLike = new HashSet<string>(new[] { "cashbox", "bank", "wallet" }, StringComparer.Ordinal);
            var cash = accounts.FirstOrDefault(a => String.Equals((string)a["id"], preferredCashId, StringComparison.Ordinal) && cashLike.Contains((string)a["category"] ?? String.Empty))
                ?? accounts.FirstOrDefault(a => (string)a["category"] == "cashbox")
                ?? accounts.FirstOrDefault(a => cashLike.Contains((string)a["category"] ?? String.Empty));
            if (cash == null) throw new InvalidOperationException("لا يوجد صندوق نقدي نشط لإجراء الإغلاق اليومي.");
            var transactions = allTransactions.Where(t => !MoneyMath.B(t, "isDeleted") && !MoneyMath.B(t, "isArchived") && String.IsNullOrWhiteSpace((string)t["annualClosingId"]) && String.CompareOrdinal(ServiceDailyInvoiceEngine.NormalizeDate((string)t["date"]), normalizedDate) <= 0).ToList();
            var balances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, transactions, false,
                snapshot.ContainsKey("invoices") ? snapshot["invoices"] : Enumerable.Empty<JObject>(), store,
                (store == null ? null : store["annualClosings"] as JArray)?.OfType<JObject>());
            var cashId = (string)cash["id"] ?? String.Empty;
            double book;
            if (!balances.TryGetValue(cashId, out book)) book = MoneyMath.D(cash, "openingBalance");
            var openingTransactions = transactions.Where(t => String.CompareOrdinal(ServiceDailyInvoiceEngine.NormalizeDate((string)t["date"]), normalizedDate) < 0).ToList();
            var openingBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, openingTransactions, false,
                snapshot.ContainsKey("invoices") ? snapshot["invoices"] : Enumerable.Empty<JObject>(), store,
                (store == null ? null : store["annualClosings"] as JArray)?.OfType<JObject>());
            double openingBalance;
            if (!openingBalances.TryGetValue(cashId, out openingBalance)) openingBalance = MoneyMath.D(cash, "openingBalance");
            var accountMap = accounts.Where(a => !String.IsNullOrWhiteSpace((string)a["id"])).GroupBy(a => (string)a["id"], StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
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
            var alreadyClosed = snapshot["dailyClosings"].Any(x => (string)x["id"] != editingId && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && String.Equals((string)x["cashboxId"] ?? String.Empty, cashId, StringComparison.Ordinal) && ServiceDailyInvoiceEngine.NormalizeDate((string)x["date"]) == normalizedDate);
            // The Android snapshot resolves historic party categories from the full account catalog,
            // even when a party account has since been archived or disabled.
            var autoMetrics = DailyClosingMetricsEngine.Calculate(normalizedDate, cashId, allAccounts,
                allTransactions, snapshot["invoices"], store);
            var preview = new JObject {
                ["date"] = normalizedDate, ["cashboxId"] = cashId, ["cashboxName"] = (string)cash["name"] ?? "الصندوق النقدي",
                ["openingCashBalance"] = MoneyMath.Round(openingBalance),
                ["bookBalance"] = MoneyMath.Round(book),
                ["actualBalance"] = MoneyMath.Round(book), ["difference"] = 0d, ["extraBalance"] = 0d,
                ["totalReceipts"] = MoneyMath.Round(receipts), ["totalPayments"] = MoneyMath.Round(payments),
                ["dayTransactionCount"] = dayTransactions.Count, ["alreadyClosed"] = alreadyClosed
            };
            foreach (var property in autoMetrics.Properties()) preview[property.Name] = property.Value.DeepClone();
            return preview;
        }

        /// <summary>المحضر النشط لنفس تاريخ ومعاينة الإغلاق (إن وجد).</summary>
        public JObject FindActiveDailyClosing(string date, string cashboxId)
        {
            var normalized = ServiceDailyInvoiceEngine.NormalizeDate(date);
            return ReadCollection("dailyClosings").FirstOrDefault(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") &&
                String.Equals((string)x["cashboxId"], cashboxId, StringComparison.Ordinal) &&
                ServiceDailyInvoiceEngine.NormalizeDate((string)x["date"]) == normalized);
        }

        private static JObject RequireEditableClosing(IList<JObject> closings, string id)
        {
            var closing = closings.FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (closing == null || MoneyMath.B(closing, "isDeleted") || MoneyMath.B(closing, "isArchived"))
                throw new InvalidOperationException("محضر الإغلاق غير موجود أو محذوف أو مؤرشف.");
            if (!String.IsNullOrWhiteSpace((string)closing["annualClosingId"]))
                throw new InvalidOperationException("المحضر تابع لسنة مالية مغلقة ولا يمكن تعديله.");
            return closing;
        }

        public JObject PreviewDailyClosingEdit(string closingId, out JObject existing)
        {
            var ws = ReadWorkspaceSnapshot("accounts", "transactions", "invoices", "dailyClosings");
            existing = RequireEditableClosing(ws.Collections["dailyClosings"], closingId);
            EnsureMutationDateAllowed((string)existing["date"], "تعديل الإغلاق اليومي", ws.Store);
            var preview = PreviewDailyCashClosing((string)existing["date"], ws.Collections, ws.Store, existing);
            preview["extraBalance"] = MoneyMath.D(existing, "extraBalance");
            return preview;
        }

        public Task<JObject> UpdateDailyCashboxAsync(string closingId, double actualBalance, string notes, string userName,
            JObject closingInput, bool canManageAdditionalBalance)
        {
            var copy = closingInput == null ? new JObject() : (JObject)closingInput.DeepClone();
            return RunLockedAsync(() => CloseDailyCashboxCore(null, actualBalance, notes, userName, copy, canManageAdditionalBalance, closingId));
        }

        public JObject CloseDailyCashbox(string date, double actualBalance, string notes, string userName, double extraBalance, bool canManageAdditionalBalance)
        {
            return WithWriteLock(() => CloseDailyCashboxCore(date, actualBalance, notes, userName, extraBalance, canManageAdditionalBalance));
        }

        private JObject CloseDailyCashboxCore(string date, double actualBalance, string notes, string userName, double extraBalance, bool canManageAdditionalBalance)
        {
            var preview = PreviewDailyCashClosing(date);
            var input = new JObject { ["extraBalance"] = extraBalance };
            var autoValues = preview["customFieldsAutoValues"] as JArray ?? new JArray();
            input["customFieldsValues"] = new JArray(autoValues.OfType<JObject>().Select(x => new JObject
            {
                ["id"] = x["id"] == null ? String.Empty : x["id"].ToString(),
                ["name"] = x["name"] == null ? String.Empty : x["name"].ToString(),
                ["effect"] = x["effect"] == null ? "add" : x["effect"].ToString(),
                ["amount"] = MoneyMath.D(x, "amount")
            }));
            return CloseDailyCashboxCore(date, actualBalance, notes, userName, input, canManageAdditionalBalance);
        }

        /// <summary>
        /// Saves a V28-compatible daily closing. The approved net is posted only after subtracting
        /// movements already posted to the selected cash-like account, preventing double posting.
        /// The physical cash count is audit data and is not posted as a second settlement.
        /// </summary>
        public JObject CloseDailyCashbox(string date, double actualBalance, string notes, string userName, JObject closingInput, bool canManageAdditionalBalance)
        {
            return WithWriteLock(() => CloseDailyCashboxCore(date, actualBalance, notes, userName, closingInput, canManageAdditionalBalance));
        }

        private JObject CloseDailyCashboxCore(string date, double actualBalance, string notes, string userName, JObject closingInput, bool canManageAdditionalBalance, string editClosingId = null)
        {
            closingInput = closingInput == null ? new JObject() : (JObject)closingInput.DeepClone();
            // Preview and posting share one parsed view of the ledgers. A fresh closing-table
            // check is still kept immediately before commit to protect against another device.
            var closingWs = ReadWorkspaceSnapshot("accounts", "transactions", "invoices", "dailyClosings");
            var closingSnapshot = closingWs.Collections;
            var closingStore = closingWs.Store;
            var editing = editClosingId == null ? null : RequireEditableClosing(closingSnapshot["dailyClosings"], editClosingId);
            if (editing != null) date = (string)editing["date"];
            var preview = PreviewDailyCashClosing(date, closingSnapshot, closingStore, editing);
            if (editing != null) preview["extraBalance"] = MoneyMath.D(editing, "extraBalance");
            if (MoneyMath.B(preview, "alreadyClosed")) throw new InvalidOperationException("تم إغلاق هذا اليوم مسبقاً.");
            EnsureMutationDateAllowed((string)preview["date"], "إغلاق اليومية", closingStore);
            if (Double.IsNaN(actualBalance) || Double.IsInfinity(actualBalance) || actualBalance < 0d)
                throw new InvalidOperationException("الجرد الفعلي للصندوق يجب أن يكون صفراً أو مبلغاً موجباً.");

            var extraBalance = MoneyMath.D(closingInput, "extraBalance");
            if (Double.IsNaN(extraBalance) || Double.IsInfinity(extraBalance) || extraBalance < 0d)
                throw new InvalidOperationException("الرصيد الإضافي يجب أن يكون صفراً أو مبلغاً موجباً.");
            var existingExtraBalance = MoneyMath.D(preview, "extraBalance");
            if (!canManageAdditionalBalance && Math.Abs(extraBalance - existingExtraBalance) > 0.005d)
                throw new UnauthorizedAccessException("لا تملك صلاحية إدارة الرصيد الإضافي في الإغلاق اليومي.");

            Func<string, string, double> readAmount = (key, previewKey) =>
            {
                var token = closingInput[key];
                double value;
                if (token == null || token.Type == JTokenType.Null) value = MoneyMath.D(preview, previewKey);
                else if (!MoneyMath.TryParseDoubleInput(token.ToString(), out value))
                    throw new InvalidOperationException("قيمة غير رقمية في حقل الإغلاق: " + key);
                if (Double.IsNaN(value) || Double.IsInfinity(value) || value < 0d)
                    throw new InvalidOperationException("قيمة غير صالحة أو سالبة في حقل الإغلاق: " + key);
                return value;
            };
            var sales = readAmount("sales", "cashSalesTotal");
            var generalExpenses = readAmount("generalExpenses", "operationalExpensesTotal");
            var dailyExpenses = readAmount("dailyExpenses", "dailyExpensesTotal");
            var cashPurchases = readAmount("cashPurchases", "cashPurchases");
            var debts = readAmount("debts", "cashDebtsOut");
            var customerPaymentsIn = readAmount("customerPaymentsIn", "customerPaymentsIn");
            var cashReturnsTotal = readAmount("cashReturnsTotal", "cashReturnsTotal");
            var supplierPaymentsTotal = readAmount("supplierPaymentsTotal", "supplierPaymentsTotal");

            var customValues = closingInput["customFieldsValues"] as JArray ?? new JArray();
            var customDefinitionsToken = closingStore["dailyClosingCustomFields"];
            var customDefinitionsArray = customDefinitionsToken as JArray;
            if (customDefinitionsArray == null && customDefinitionsToken != null && customDefinitionsToken.Type == JTokenType.String)
            {
                try { customDefinitionsArray = JArray.Parse(customDefinitionsToken.ToString()); }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning("Invalid dailyClosingCustomFields JSON during preview/save: " + ex.Message);
                    throw new InvalidOperationException("تعريفات الحقول المخصصة للإغلاق اليومي تالفة؛ راجع إعدادات المحل قبل المتابعة.", ex);
                }
            }
            var customDefinitions = (customDefinitionsArray ?? new JArray()).OfType<JObject>()
                .Where(x => !String.IsNullOrWhiteSpace((string)x["id"]))
                .GroupBy(x => (string)x["id"], StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            var customPositive = 0d;
            var customNegative = 0d;
            var normalizedCustomValues = new JArray();
            var seenCustomIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in customValues)
            {
                var field = token as JObject;
                if (field == null) throw new InvalidOperationException("بيانات أحد الحقول المخصصة غير صالحة.");
                var id = (string)field["id"] ?? String.Empty;
                JObject definition;
                if (String.IsNullOrWhiteSpace(id) || !customDefinitions.TryGetValue(id, out definition) || !seenCustomIds.Add(id))
                    throw new InvalidOperationException("يوجد حقل مخصص غير معروف أو مكرر؛ أعد فتح شاشة الإغلاق وحدّث البيانات.");
                var name = (string)definition["name"] ?? String.Empty;
                var effect = String.IsNullOrWhiteSpace((string)definition["effect"]) ? "add" : (string)definition["effect"];
                double amount;
                var amtToken = field["amount"];
                if (!MoneyMath.TryParseDoubleInput(amtToken == null || amtToken.Type == JTokenType.Null ? "0" : amtToken.ToString(), out amount) || Double.IsNaN(amount) || Double.IsInfinity(amount))
                    throw new InvalidOperationException("أدخل رقماً صالحاً في جميع الحقول المخصصة للإغلاق اليومي.");
                var subtract = effect == "subtract" || effect == "minus" || effect == "negative";
                if (amount >= 0d)
                {
                    if (subtract) customNegative += amount; else customPositive += amount;
                }
                else
                {
                    if (subtract) customPositive += Math.Abs(amount); else customNegative += Math.Abs(amount);
                }
                normalizedCustomValues.Add(new JObject { ["id"] = id, ["name"] = name, ["effect"] = effect, ["amount"] = MoneyMath.Round(amount) });
            }
            // Backward compatibility for older callers that do not send custom field values.
            // Missing fields are filled from the current auto-metric preview, not silently omitted.
            var currentAutoValues = preview["customFieldsAutoValues"] as JArray ?? new JArray();
            foreach (var definition in customDefinitions.Values)
            {
                var id = (string)definition["id"];
                if (seenCustomIds.Contains(id)) continue;
                var auto = currentAutoValues.OfType<JObject>().FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
                var amount = auto == null ? MoneyMath.D(definition, "defaultAmount") : MoneyMath.D(auto, "amount");
                var effect = String.IsNullOrWhiteSpace((string)definition["effect"]) ? "add" : (string)definition["effect"];
                var subtract = effect == "subtract" || effect == "minus" || effect == "negative";
                if (amount >= 0d)
                {
                    if (subtract) customNegative += amount; else customPositive += amount;
                }
                else
                {
                    if (subtract) customPositive += Math.Abs(amount); else customNegative += Math.Abs(amount);
                }
                normalizedCustomValues.Add(new JObject { ["id"] = id, ["name"] = (string)definition["name"] ?? String.Empty, ["effect"] = effect, ["amount"] = MoneyMath.Round(amount) });
            }

            // Android V1.3.77 calculateDailyClosingNetFormulaV28.
            var transfersIn = Math.Max(0d, MoneyMath.D(preview, "bankWalletTransfersIn"));
            var transfersOut = Math.Max(0d, MoneyMath.D(preview, "bankWalletTransfersOut"));
            var totalAdditions = sales + extraBalance + customPositive + customerPaymentsIn + transfersIn;
            var totalDeductions = generalExpenses + dailyExpenses + cashPurchases + debts + customNegative + cashReturnsTotal + supplierPaymentsTotal + transfersOut;
            var netAmount = (double)MoneyMath.Round((totalAdditions - totalDeductions));
            var alreadyInCashbox = MoneyMath.D(preview, "alreadyInMainCashbox");
            var settlementDelta = (double)MoneyMath.Round((netAmount - alreadyInCashbox));

            var transferTargetId = closingInput["transferToAccountId"] == null || closingInput["transferToAccountId"].Type == JTokenType.Null
                ? String.Empty : closingInput["transferToAccountId"].ToString().Trim();
            var transferAmount = MoneyMath.D(closingInput, "transferAmount");
            if (Double.IsNaN(transferAmount) || Double.IsInfinity(transferAmount) || transferAmount < 0d)
                throw new InvalidOperationException("مبلغ التحويل غير صالح.");
            var validAccounts = closingSnapshot["accounts"].Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active"))).ToList();
            var cashId = (string)preview["cashboxId"] ?? String.Empty;
            var cashAccount = validAccounts.FirstOrDefault(a => String.Equals((string)a["id"], cashId, StringComparison.Ordinal));
            if (cashAccount == null || !new[] { "cashbox", "bank", "wallet" }.Contains((string)cashAccount["category"]))
                throw new InvalidOperationException("الحساب النقدي المحدد غير نشط أو غير صالح.");
            JObject transferTarget = null;
            if (transferAmount > 0.005d)
            {
                transferTarget = validAccounts.FirstOrDefault(a => String.Equals((string)a["id"], transferTargetId, StringComparison.Ordinal));
                if (transferTarget == null || !new[] { "cashbox", "bank", "wallet" }.Contains((string)transferTarget["category"]) || transferTargetId == cashId)
                    throw new InvalidOperationException("حدد صندوقاً أو بنكاً أو محفظة نشطة مختلفة عن الحساب النقدي المصدر.");
            }
            else { transferAmount = 0d; transferTargetId = String.Empty; }

            var store = closingStore;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var normalizedDate = (string)preview["date"];
            var baseCloseId = "DCL-" + normalizedDate;
            var closeId = baseCloseId;
            var existingBase = closingSnapshot["dailyClosings"].FirstOrDefault(x => String.Equals((string)x["id"], baseCloseId, StringComparison.Ordinal));
            var deletedClosingIds = store["deletedClosingIdsV37"] as JArray ?? new JArray();
            var wasDeleted = deletedClosingIds.Any(x => String.Equals(x.ToString(), baseCloseId, StringComparison.Ordinal));
            if (existingBase != null || wasDeleted) closeId = baseCloseId + "-" + now.ToString(CultureInfo.InvariantCulture);
            if (editing != null) closeId = editClosingId;

            // Recheck immediately before writing to prevent two clients creating the same active close.
            if (ReadCollection("dailyClosings").Any(x => (string)x["id"] != editClosingId && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") &&
                String.Equals(ServiceDailyInvoiceEngine.NormalizeDate((string)x["date"]), normalizedDate, StringComparison.Ordinal) &&
                String.Equals((string)x["cashboxId"], cashId, StringComparison.Ordinal)))
                throw new InvalidOperationException("تم إنشاء إغلاق نشط لهذا التاريخ والحساب من جهاز آخر. حدّث البيانات ثم راجع المحضر الموجود.");

            var settlementAccountId = "ACC-CAP-DAILY-CLOSING";
            var closingAccount = validAccounts.FirstOrDefault(a => String.Equals((string)a["id"], settlementAccountId, StringComparison.Ordinal));
            if (Math.Abs(settlementDelta) > 0.005d && closingAccount == null)
                throw new InvalidOperationException("حساب تسوية الإغلاق اليومي 3105 غير موجود أو غير نشط؛ لم يتم حفظ الإغلاق.");

            var settlementTxId = editing == null ? null : (string)editing["settlementTxId"];
            if (String.IsNullOrWhiteSpace(settlementTxId)) settlementTxId = "TX-DC-" + closeId;
            var oldTransferTxId = editing == null ? null : (string)editing["transferTxId"];
            if (editing != null && String.IsNullOrWhiteSpace(oldTransferTxId)) oldTransferTxId = "TX-DC-TRF-" + closeId;
            var isBalancedVoucher = Math.Abs(settlementDelta) <= 0.005d;
            var settlementAmount = isBalancedVoucher ? 0d : Math.Abs(settlementDelta);
            var fromAccountId = isBalancedVoucher ? settlementAccountId : (settlementDelta >= 0d ? settlementAccountId : cashId);
            var toAccountId = isBalancedVoucher ? cashId : (settlementDelta >= 0d ? cashId : settlementAccountId);
            var memo = isBalancedVoucher
                ? "سند إغلاق يومي (متطابق) ليوم " + normalizedDate + " (الصافي: " + netAmount.ToString("N2", CultureInfo.InvariantCulture) + ")"
                : "قيد تسوية الإغلاق اليومي ليوم " + normalizedDate + " (الصافي: " + netAmount.ToString("N2", CultureInfo.InvariantCulture) + " | المسجل مسبقاً: " + alreadyInCashbox.ToString("N2", CultureInfo.InvariantCulture) + " | صافي التسوية: " + settlementDelta.ToString("N2", CultureInfo.InvariantCulture) + ")";
            var settlementLines = new JArray
            {
                new JObject { ["accountId"] = toAccountId, ["debit"] = isBalancedVoucher ? 0d : settlementAmount, ["credit"] = 0d, ["memo"] = memo },
                new JObject { ["accountId"] = fromAccountId, ["debit"] = 0d, ["credit"] = isBalancedVoucher ? 0d : settlementAmount, ["memo"] = memo }
            };
            if (!isBalancedVoucher && !DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(settlementLines))
                throw new InvalidOperationException("تعذر إنشاء قيد تسوية إغلاق يومي متوازن؛ لم يتم حفظ أي بيانات.");

            var mutations = new List<LocalMutation>();
            var settlementTx = new JObject
            {
                ["id"] = settlementTxId, ["date"] = normalizedDate, ["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                ["timestamp"] = now, ["type"] = "daily_closing_settlement",
                ["typeLabel"] = isBalancedVoucher ? "سند إغلاق يومي (متطابق)" : "قيد تسوية الإغلاق اليومي",
                ["fromAccountId"] = fromAccountId, ["toAccountId"] = toAccountId, ["amount"] = settlementAmount,
                ["description"] = memo, ["docRef"] = closeId, ["dailyClosingId"] = closeId,
                ["user"] = userName ?? String.Empty, ["createdBy"] = userName ?? String.Empty,
                ["syncStatus"] = "pending", ["lines"] = settlementLines, ["isDeleted"] = false,
                ["isArchived"] = false, ["updatedAt"] = now
            };
            if (editing != null) KeepOriginalStamp(settlementTx, closingSnapshot["transactions"]);
            mutations.Add(LocalMutation.Upsert("transactions", settlementTxId, settlementTx));

            string transferTxId = null;
            if (transferTarget != null && transferAmount > 0.005d)
            {
                transferTxId = oldTransferTxId ?? "TX-DC-TRF-" + closeId;
                var transferMemo = "سند ترحيل الإغلاق اليومي ليوم " + normalizedDate + " إلى " + ((string)transferTarget["name"] ?? transferTargetId);
                var transferLines = new JArray
                {
                    new JObject { ["accountId"] = transferTargetId, ["debit"] = transferAmount, ["credit"] = 0d, ["memo"] = transferMemo },
                    new JObject { ["accountId"] = cashId, ["debit"] = 0d, ["credit"] = transferAmount, ["memo"] = transferMemo }
                };
                if (!DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(transferLines))
                    throw new InvalidOperationException("تعذر إنشاء قيد التحويل المتوازن.");
                var transferTx = new JObject
                {
                    ["id"] = transferTxId, ["date"] = normalizedDate, ["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    ["timestamp"] = now, ["type"] = "daily_closing_transfer", ["typeLabel"] = "سند ترحيل الصندوق اليومي",
                    ["fromAccountId"] = cashId, ["toAccountId"] = transferTargetId, ["amount"] = transferAmount,
                    ["description"] = transferMemo, ["docRef"] = closeId, ["dailyClosingId"] = closeId,
                    ["user"] = userName ?? String.Empty, ["createdBy"] = userName ?? String.Empty,
                    ["syncStatus"] = "pending", ["lines"] = transferLines, ["isDeleted"] = false,
                    ["isArchived"] = false, ["updatedAt"] = now
                };
                if (editing != null) KeepOriginalStamp(transferTx, closingSnapshot["transactions"]);
                mutations.Add(LocalMutation.Upsert("transactions", transferTxId, transferTx));
            }
            else if (editing != null)
            {
                var oldTransfer = closingSnapshot["transactions"].FirstOrDefault(x => (string)x["id"] == oldTransferTxId && !MoneyMath.B(x, "isDeleted"));
                if (oldTransfer != null)
                {
                    var removed = (JObject)oldTransfer.DeepClone();
                    removed["isDeleted"] = true; removed["updatedAt"] = now;
                    mutations.Add(LocalMutation.Upsert("transactions", oldTransferTxId, removed));
                }
            }

            var difference = (double)MoneyMath.Round((actualBalance - MoneyMath.D(preview, "bookBalance")));
            var close = new JObject
            {
                ["id"] = closeId, ["number"] = closeId, ["date"] = normalizedDate,
                ["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                ["cashboxId"] = cashId, ["cashboxName"] = preview["cashboxName"],
                ["openingCashBalance"] = preview["openingCashBalance"], ["opening"] = preview["openingCashBalance"],
                ["systemCashBalance"] = preview["bookBalance"], ["bookBalance"] = preview["bookBalance"],
                ["actualCashBalance"] = MoneyMath.Round(actualBalance), ["actualCashCounted"] = MoneyMath.Round(actualBalance),
                ["difference"] = difference, ["differenceAmount"] = difference,
                ["surplusAmount"] = Math.Max(0d, difference), ["deficitAmount"] = Math.Max(0d, -difference),
                ["totalReceipts"] = preview["totalReceipts"], ["totalPayments"] = preview["totalPayments"],
                ["dayTransactionCount"] = preview["dayTransactionCount"], ["extraBalance"] = MoneyMath.Round(extraBalance),
                ["sales"] = sales, ["cashSalesTotal"] = sales,
                ["generalExpenses"] = generalExpenses, ["operationalExpensesTotal"] = generalExpenses,
                ["dailyExpenses"] = dailyExpenses, ["dailyExpensesTotal"] = dailyExpenses,
                ["cashPurchases"] = cashPurchases, ["debts"] = debts, ["cashDebtsOut"] = debts,
                ["customerPaymentsIn"] = customerPaymentsIn, ["customerReceiptsTotal"] = customerPaymentsIn,
                ["cashReturnsTotal"] = cashReturnsTotal, ["supplierPaymentsTotal"] = supplierPaymentsTotal,
                ["purchaseReturnsCashIn"] = MoneyMath.D(preview, "purchaseReturnsCashIn"),
                ["creditSalesTotal"] = MoneyMath.D(preview, "creditSalesTotal"),
                ["creditTelecomTotal"] = MoneyMath.D(preview, "creditTelecomTotal"),
                ["servicesDailyTotal"] = MoneyMath.D(preview, "servicesDailyTotal"),
                ["nonCashCreditDebtsToday"] = MoneyMath.D(preview, "nonCashCreditDebtsToday"),
                ["expectedCashInDrawer"] = MoneyMath.D(preview, "expectedCashInDrawer"),
                ["customFieldsValues"] = normalizedCustomValues,
                ["customPositiveTotal"] = MoneyMath.Round(customPositive),
                ["customNegativeTotal"] = MoneyMath.Round(customNegative),
                ["totalAdditions"] = MoneyMath.Round(totalAdditions),
                ["totalDeductions"] = MoneyMath.Round(totalDeductions),
                ["netAmount"] = MoneyMath.Round(netAmount),
                ["alreadyInMainCashbox"] = MoneyMath.Round(alreadyInCashbox),
                ["settlementDelta"] = MoneyMath.Round(settlementDelta),
                ["settlementTxId"] = settlementTxId,
                ["transferToAccountId"] = transferTarget == null ? JValue.CreateNull() : new JValue(transferTargetId),
                ["transferAmount"] = MoneyMath.Round(transferAmount), ["transferTxId"] = transferTxId == null ? JValue.CreateNull() : new JValue(transferTxId),
                ["notes"] = (notes ?? String.Empty).Trim(), ["createdBy"] = userName ?? String.Empty,
                ["closedAt"] = now, ["createdAtTimestamp"] = now,
                ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now
            };
            if (editing != null)
            {
                foreach (var key in new[] { "number", "time", "cashboxName", "createdBy", "closedAt", "createdAtTimestamp" })
                    if (editing[key] != null && editing[key].Type != JTokenType.Null) close[key] = editing[key].DeepClone();
                var merged = (JObject)editing.DeepClone();
                foreach (var property in close.Properties()) merged[property.Name] = property.Value.DeepClone();
                close = merged;
            }
            mutations.Add(LocalMutation.Upsert("dailyClosings", closeId, close));
            _sync.CommitBatch(mutations);
            return close;
        }

        private static void KeepOriginalStamp(JObject tx, IList<JObject> transactions)
        {
            var previous = transactions.FirstOrDefault(x => (string)x["id"] == (string)tx["id"]);
            if (previous == null) return;
            foreach (var key in new[] { "time", "timestamp", "user", "createdBy", "createdByUid" })
                if (previous[key] != null && previous[key].Type != JTokenType.Null) tx[key] = previous[key].DeepClone();
        }

        public void ArchiveDailyClosing(string id)
        {
            WithWriteLock(() => ArchiveDailyClosingCore(id));
        }

        private void ArchiveDailyClosingCore(string id)
        {
            var dcTxWs = ReadWorkspaceSnapshot("dailyClosings", "transactions");
            var snapshot = dcTxWs.Collections;
            var store = dcTxWs.Store;
            var closing = snapshot["dailyClosings"].FirstOrDefault(x => (string)x["id"] == id && !MoneyMath.B(x, "isDeleted"));
            if (closing == null) throw new InvalidOperationException("الإقفال اليومي غير موجود.");
            EnsureMutationDateAllowed((string)closing["date"] ?? String.Empty, "أرشفة الإقفال اليومي", store);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var updated = (JObject)closing.DeepClone(); updated["isArchived"] = true; updated["updatedAt"] = now;
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("dailyClosings", id, updated) };
            var txIds = new HashSet<string>(new[] { (string)closing["settlementTxId"], (string)closing["transferTxId"] }.Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            foreach (var tx in snapshot["transactions"].Where(x => txIds.Contains((string)x["id"]) || (string)x["dailyClosingId"] == id))
            { var copy = (JObject)tx.DeepClone(); copy["isArchived"] = true; copy["updatedAt"] = now; mutations.Add(LocalMutation.Upsert("transactions", (string)copy["id"], copy)); }
            _sync.CommitBatch(mutations);
        }

        public void DeleteDailyClosing(string id, long nowEpochMillis)
        {
            WithWriteLock(() => DeleteDailyClosingCore(id, nowEpochMillis));
        }

        private void DeleteDailyClosingCore(string id, long nowEpochMillis)
        {
            var dcTxWs = ReadWorkspaceSnapshot("dailyClosings", "transactions");
            var snapshot = dcTxWs.Collections;
            var store = dcTxWs.Store;
            DeleteDailyClosingFromSnapshot(id, nowEpochMillis, snapshot, store);
        }

        private void DeleteDailyClosingFromSnapshot(string id, long nowEpochMillis,
            IDictionary<string, IList<JObject>> snapshot, JObject store)
        {
            var closing = snapshot["dailyClosings"].FirstOrDefault(x => (string)x["id"] == id && !MoneyMath.B(x, "isDeleted"));
            if (closing == null) throw new InvalidOperationException("الإقفال اليومي غير موجود.");
            EnsureMutationDateAllowed((string)closing["date"] ?? String.Empty, "حذف الإقفال اليومي", store);
            if (!DailyClosingDeletionPolicy.CanHardDelete((string)closing["date"], (string)closing["time"], MoneyMath.B(store, "allowDeleteDailyClosingAfter24Hours"), nowEpochMillis))
                throw new InvalidOperationException("لا يمكن حذف هذا الإقفال نهائياً بعد مرور أكثر من 24 ساعة. فعّل السماح بحذف الإغلاقات القديمة من إعدادات الإقفال اليومي.");
            var txIds = new HashSet<string>(new[] { (string)closing["settlementTxId"], (string)closing["transferTxId"] }.Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var mutations = new List<LocalMutation> { LocalMutation.Delete("dailyClosings", id) };
            foreach (var tx in snapshot["transactions"].Where(x => txIds.Contains((string)x["id"]) || (string)x["dailyClosingId"] == id)) mutations.Add(LocalMutation.Delete("transactions", (string)tx["id"]));
            var deletedIds = store["deletedClosingIdsV37"] as JArray ?? new JArray();
            if (!deletedIds.Any(x => x.ToString() == id)) deletedIds.Add(id);
            mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["deletedClosingIdsV37"] = deletedIds, ["storeUpdatedAt"] = nowEpochMillis }));
            _sync.CommitBatch(mutations);
        }

        public AnnualClosingEstimate PreviewAnnualClosing(int year, DateTime today)
        {
            var annualWs = ReadWorkspaceSnapshot("invoices", "transactions", "dailyClosings", "accounts", "products", "stockMovements", "stockAdjustments");
            return PreviewAnnualClosing(year, today, annualWs.Store, annualWs.Collections);
        }

        private AnnualClosingEstimate PreviewAnnualClosing(int year, DateTime today, JObject store,
            IDictionary<string, IList<JObject>> snapshot)
        {
            store = store ?? new JObject();
            var annual = ParseAnnualClosingsOrThrow(store);
            return AnnualClosingEngine.Estimate(year, store, annual,
                new JArray(snapshot["invoices"]), new JArray(snapshot["transactions"]),
                new JArray(snapshot["dailyClosings"]), new JArray(snapshot["accounts"]),
                new JArray(snapshot["products"]), new JArray(snapshot["stockMovements"]), new JArray(snapshot["stockAdjustments"]), today);
        }

        private static JArray ParseAnnualClosingsOrThrow(JObject store)
        {
            var token = store == null ? null : store["annualClosings"];
            if (token == null || token.Type == JTokenType.Null) return new JArray();
            if (token is JArray arr) return arr;
            if (token.Type == JTokenType.String)
            {
                var raw = token.ToString();
                if (String.IsNullOrWhiteSpace(raw)) return new JArray();
                try { return JArray.Parse(raw); }
                catch (Exception ex) { throw new InvalidOperationException("بيانات الإغلاقات السنوية تالفة ولا يمكن قراءتها؛ تم إيقاف العملية لحماية الأرشيف.", ex); }
            }
            throw new InvalidOperationException("تنسيق بيانات الإغلاقات السنوية غير صالح؛ تم إيقاف العملية لحماية الأرشيف.");
        }

        public JObject PerformAnnualClosing(int year, string typedYear, string closedBy, bool isOwner)
        {
            return WithWriteLock(() => PerformAnnualClosingCore(year, typedYear, closedBy, isOwner));
        }

        private JObject PerformAnnualClosingCore(int year, string typedYear, string closedBy, bool isOwner)
        {
            var canAnnualClose = isOwner || _sync.HasPermission("perform_annual_closing");
            if (!canAnnualClose) throw new UnauthorizedAccessException("تنفيذ الإغلاق السنوي يتطلب صلاحية المالك أو صلاحية الإغلاق السنوي.");
            if (!String.Equals((typedYear ?? String.Empty).Trim(), year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
                throw new InvalidOperationException("لم يتطابق رقم السنة المدخل؛ لم يتم تنفيذ الإغلاق.");
            var workspaceSnapshot = ReadWorkspaceSnapshot("accounts", "invoices", "transactions", "dailyClosings", "products", "stockMovements", "stockAdjustments");
            var store = workspaceSnapshot.Store;
            var snapshot = workspaceSnapshot.Collections;
            var annual = ParseAnnualClosingsOrThrow(store);
            var estimate = PreviewAnnualClosing(year, DateTime.Today, store, snapshot);
            if (estimate == null || !estimate.CanClose)
                throw new InvalidOperationException(estimate == null ? "تعذر حساب معاينة الإغلاق السنوي." : estimate.BlockReason);
            var now = FirebaseRestClient.TrustedServerNowMs();
            var closeId = "ANNUAL-" + year.ToString(CultureInfo.InvariantCulture) + "-" + now.ToString(CultureInfo.InvariantCulture);
            var record = AnnualClosingEngine.BuildRecord(estimate, closeId, closedBy, now);
            var dateFrom = year.ToString("0000", CultureInfo.InvariantCulture) + "-01-01";
            var dateTo = year.ToString("0000", CultureInfo.InvariantCulture) + "-12-31";
            var balanceSheetCategories = new HashSet<string>(new[] { "customer", "customers", "supplier", "suppliers", "cashbox", "bank", "wallet", "inventory", "asset", "liability", "capital", "drawings" }, StringComparer.Ordinal);
            var customCategories = store["customAccountCategories"] as JArray ?? new JArray();
            foreach (var custom in customCategories)
            {
                var customObject = custom as JObject;
                var customId = customObject == null
                    ? (custom == null || custom.Type == JTokenType.Null ? String.Empty : custom.ToString())
                    : (string)(customObject["id"] ?? customObject["key"] ?? customObject["value"]);
                if (!String.IsNullOrWhiteSpace(customId)) balanceSheetCategories.Add(customId.Trim());
            }
            var mutations = new List<LocalMutation>();

            foreach (var account in snapshot["accounts"])
            {
                if (MoneyMath.B(account, "isDeleted") || MoneyMath.B(account, "isArchived") ||
                    (!balanceSheetCategories.Contains((string)account["category"] ?? String.Empty) && !((string)account["category"] ?? String.Empty).StartsWith("custom_", StringComparison.Ordinal))) continue;
                var id = (string)account["id"] ?? String.Empty;
                double closingBalance;
                if (estimate.ClosingBalances.TryGetValue(id, out closingBalance))
                {
                    closingBalance = Math.Abs(closingBalance) <= 0.005d ? 0d : MoneyMath.RoundDouble(closingBalance, 2);
                    account["openingBalance"] = closingBalance;
                    account["updatedAt"] = now;
                    mutations.Add(isOwner
                        ? LocalMutation.Upsert("accounts", id, account)
                        : LocalMutation.Patch("accounts", id, new JObject { ["openingBalance"] = closingBalance, ["updatedAt"] = now }));
                }
            }
            foreach (var invoice in snapshot["invoices"])
            {
                if (MoneyMath.B(invoice, "isDeleted") || MoneyMath.B(invoice, "isArchived") || !String.IsNullOrWhiteSpace((string)invoice["annualClosingId"])) continue;
                var date = ServiceDailyInvoiceEngine.NormalizeDate((string)invoice["date"] ?? String.Empty);
                if (String.CompareOrdinal(date, dateFrom) < 0 || String.CompareOrdinal(date, dateTo) > 0) continue;
                invoice["annualClosingId"] = closeId; invoice["closedFiscalYear"] = year; invoice["updatedAt"] = now;
                mutations.Add(isOwner
                    ? LocalMutation.Upsert("invoices", (string)invoice["id"], invoice)
                    : LocalMutation.Patch("invoices", (string)invoice["id"], new JObject { ["annualClosingId"] = closeId, ["closedFiscalYear"] = year, ["updatedAt"] = now }));
            }
            foreach (var transaction in snapshot["transactions"])
            {
                if (MoneyMath.B(transaction, "isDeleted") || MoneyMath.B(transaction, "isArchived") || !String.IsNullOrWhiteSpace((string)transaction["annualClosingId"])) continue;
                var date = ServiceDailyInvoiceEngine.NormalizeDate((string)transaction["date"] ?? String.Empty);
                if (String.CompareOrdinal(date, dateFrom) < 0 || String.CompareOrdinal(date, dateTo) > 0) continue;
                transaction["annualClosingId"] = closeId; transaction["closedFiscalYear"] = year; transaction["updatedAt"] = now;
                mutations.Add(isOwner
                    ? LocalMutation.Upsert("transactions", (string)transaction["id"], transaction)
                    : LocalMutation.Patch("transactions", (string)transaction["id"], new JObject { ["annualClosingId"] = closeId, ["closedFiscalYear"] = year, ["updatedAt"] = now }));
            }
            foreach (var daily in snapshot["dailyClosings"])
            {
                if (MoneyMath.B(daily, "isDeleted") || MoneyMath.B(daily, "isArchived") || !String.IsNullOrWhiteSpace((string)daily["annualClosingId"])) continue;
                var date = ServiceDailyInvoiceEngine.NormalizeDate((string)daily["date"] ?? String.Empty);
                if (String.CompareOrdinal(date, dateFrom) < 0 || String.CompareOrdinal(date, dateTo) > 0) continue;
                daily["annualClosingId"] = closeId; daily["closedFiscalYear"] = year; daily["updatedAt"] = now;
                mutations.Add(isOwner
                    ? LocalMutation.Upsert("dailyClosings", (string)daily["id"], daily)
                    : LocalMutation.Patch("dailyClosings", (string)daily["id"], new JObject { ["annualClosingId"] = closeId, ["closedFiscalYear"] = year, ["updatedAt"] = now }));
            }
            var nextAnnual = new JArray(annual.OfType<JObject>().Where(x => (int?)x["year"] != year).Select(x => x.DeepClone()));
            nextAnnual.Add(record);
            mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["annualClosings"] = nextAnnual, ["closedUpToDate"] = dateTo }));
            _sync.CommitBatch(mutations);
            return record;
        }

        public void CommitInvoiceReturn(JObject invoice, IDictionary<string, double> requestedQuantities, string userName)
        {
            WithWriteLock(() => CommitInvoiceReturnCore(invoice, requestedQuantities, userName));
        }

        private void CommitInvoiceReturnCore(JObject invoice, IDictionary<string, double> requestedQuantities, string userName)
        {
            if (invoice == null) throw new ArgumentNullException("invoice");
            if (!_sync.IsOwnerSession && !_sync.HasPermission("manage_returns"))
                throw new UnauthorizedAccessException("لا تملك صلاحية إدارة مرتجعات المبيعات والمشتريات.");
            var invoiceId = (string)invoice["id"] ?? String.Empty;
            var workspaceSnapshot = ReadWorkspaceSnapshot("invoices", "accounts", "products", "stockMovements", "transactions", "dailyClosings");
            var snapshot = workspaceSnapshot.Collections;
            var storeSnapshot = workspaceSnapshot.Store;
            var currentInvoice = snapshot["invoices"].FirstOrDefault(x => String.Equals((string)x["id"], invoiceId, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted"));
            if (currentInvoice == null) throw new InvalidOperationException("الفاتورة الأصلية محذوفة أو غير موجودة؛ أعد تحميل السجل قبل المرتجع.");
            var origInvDate = ServiceDailyInvoiceEngine.NormalizeDate((string)currentInvoice["date"] ?? String.Empty);
            var retDate = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            EnsureMutationDateAllowed((string)currentInvoice["date"] ?? String.Empty, "إرجاع فاتورة من فترة مغلقة", storeSnapshot);
            EnsureMutationDateAllowed(retDate, "ترحيل مرتجع جديد", storeSnapshot);
            var mutations = new List<LocalMutation>(InvoiceReturnEngine.Build(currentInvoice, requestedQuantities,
                snapshot["accounts"], snapshot["products"], snapshot["stockMovements"], storeSnapshot, userName));
            if (mutations.Count == 0) throw new InvalidOperationException("لم ينتج عن المرتجع أي تغييرات قابلة للحفظ.");
            var retNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!String.IsNullOrWhiteSpace(origInvDate))
                mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(origInvDate, mutations, retNow, snapshot, storeSnapshot));
            if (!String.Equals(retDate, origInvDate, StringComparison.Ordinal))
                mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(retDate, mutations, retNow, snapshot, storeSnapshot));
            _sync.CommitBatch(mutations);
        }

        public void SaveServiceOrder(JObject order, string userName)
        {
            WithWriteLock(() => SaveServiceOrderCore(order, userName));
        }

        private void SaveServiceOrderCore(JObject order, string userName)
        {
            if (order == null) throw new ArgumentNullException("order");
            var id = (string)order["id"];
            if (String.IsNullOrWhiteSpace(id)) id = "SRV-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var serviceWorkspaceSnapshot = ReadWorkspaceSnapshot("serviceOrders", "printingCopyRecordsV31", "accounts", "invoices", "transactions", "dailyClosings");
            var serviceSnapshot = serviceWorkspaceSnapshot.Collections;
            var serviceStore = serviceWorkspaceSnapshot.Store;
            var existing = serviceSnapshot["serviceOrders"].FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (existing != null && (MoneyMath.B(existing, "isDeleted") || MoneyMath.B(existing, "isArchived")))
                throw new InvalidOperationException("لا يمكن تعديل طلب خدمة محذوف أو مؤرشف؛ استعده من الأرشيف أولاً.");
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
            if (status == "delivered" && String.IsNullOrWhiteSpace(deliveredDate)) deliveredDate = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var invoiceDate = status == "delivered" ? ServiceDailyInvoiceEngine.NormalizeDate(deliveredDate) : date;
            EnsureMutationDateAllowed(date, "حفظ طلب البرمجة والصيانة", serviceStore);
            if (status == "delivered") EnsureMutationDateAllowed(invoiceDate, "ترحيل خدمة إلى فاتورة اليوم", serviceStore);
            if (existing != null)
            {
                var existingDate = (string)existing["deliveredDate"];
                if (String.IsNullOrWhiteSpace(existingDate)) existingDate = (string)existing["date"];
                EnsureMutationDateAllowed(existingDate ?? String.Empty, "تعديل طلب الخدمة", serviceStore);
            }
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            updated["id"] = id; updated["number"] = String.IsNullOrWhiteSpace((string)updated["number"]) ? "SRV-" + now.ToString(CultureInfo.InvariantCulture) : (string)updated["number"];
            updated["date"] = date; updated["time"] = String.IsNullOrWhiteSpace((string)updated["time"]) ? DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : (string)updated["time"];
            updated["qty"] = qty; updated["total"] = Math.Round(price * qty, 2, MidpointRounding.AwayFromZero);
            if (status == "delivered")
            {
                updated["deliveredDate"] = invoiceDate;
                updated["dailyInvoiceId"] = "INV-PRG-DAILY-" + invoiceDate;
            }
            else
            {
                updated["dailyInvoiceId"] = JValue.CreateNull();
                updated["deliveredDate"] = JValue.CreateNull();
            }
            updated["isDeleted"] = false; updated["updatedAt"] = now;
            if (updated["createdBy"] == null) updated["createdBy"] = userName ?? String.Empty;

            var orders = serviceSnapshot["serviceOrders"].Where(x => (string)x["id"] != id).ToList();
            orders.Add(updated);
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("serviceOrders", id, updated) };
            var dates = new HashSet<string>(StringComparer.Ordinal);
            if (!String.IsNullOrWhiteSpace(oldDate)) dates.Add(oldDate);
            if (status == "delivered") dates.Add(invoiceDate);
            foreach (var day in dates)
            {
                mutations.AddRange(BuildDailyServiceInvoiceChanges(day, orders, null, userName, serviceSnapshot, serviceStore));
                mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(day, mutations, now, serviceSnapshot, serviceStore));
            }
            _sync.CommitBatch(mutations);
        }

        public void DeleteServiceOrder(string id, string userName)
        {
            WithWriteLock(() => DeleteServiceOrderCore(id, userName));
        }

        private void DeleteServiceOrderCore(string id, string userName)
        {
            var serviceWorkspaceSnapshot = ReadWorkspaceSnapshot("serviceOrders", "printingCopyRecordsV31", "accounts", "invoices", "transactions", "dailyClosings");
            var serviceSnapshot = serviceWorkspaceSnapshot.Collections;
            var serviceStore = serviceWorkspaceSnapshot.Store;
            var existing = serviceSnapshot["serviceOrders"].FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (existing == null || MoneyMath.B(existing, "isDeleted")) throw new InvalidOperationException("طلب الخدمة غير موجود أو محذوف مسبقاً.");
            var existingDate = (string)existing["deliveredDate"];
            if (String.IsNullOrWhiteSpace(existingDate)) existingDate = (string)existing["date"];
            EnsureMutationDateAllowed(existingDate ?? String.Empty, "حذف طلب الخدمة", serviceStore);
            var updated = (JObject)existing.DeepClone(); updated["isDeleted"] = true; updated["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var orders = serviceSnapshot["serviceOrders"].Where(x => (string)x["id"] != id).ToList(); orders.Add(updated);
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("serviceOrders", id, updated) };
            if (String.Equals((string)existing["status"], "delivered", StringComparison.OrdinalIgnoreCase))
            {
                var day = ServiceDailyInvoiceEngine.NormalizeDate(String.IsNullOrWhiteSpace((string)existing["deliveredDate"]) ? (string)existing["date"] : (string)existing["deliveredDate"]);
                mutations.AddRange(BuildDailyServiceInvoiceChanges(day, orders, null, userName, serviceSnapshot, serviceStore));
                mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(day, mutations, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), serviceSnapshot, serviceStore));
            }
            _sync.CommitBatch(mutations);
        }

        public void SavePrintingCopyRecord(JObject record, string userName)
        {
            WithWriteLock(() => SavePrintingCopyRecordCore(record, userName));
        }

        private void SavePrintingCopyRecordCore(JObject record, string userName)
        {
            if (record == null) throw new ArgumentNullException("record");
            var id = (string)record["id"];
            if (String.IsNullOrWhiteSpace(id)) id = "PRN-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var serviceWorkspaceSnapshot = ReadWorkspaceSnapshot("serviceOrders", "printingCopyRecordsV31", "accounts", "invoices", "transactions", "dailyClosings");
            var serviceSnapshot = serviceWorkspaceSnapshot.Collections;
            var serviceStore = serviceWorkspaceSnapshot.Store;
            var existing = serviceSnapshot["printingCopyRecordsV31"].FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (existing != null && (MoneyMath.B(existing, "isDeleted") || MoneyMath.B(existing, "isArchived")))
                throw new InvalidOperationException("لا يمكن تعديل سجل طباعة محذوف أو مؤرشف؛ استعده من الأرشيف أولاً.");
            var price = MoneyMath.D(record, "price");
            var paperCount = (int)Math.Round(MoneyMath.D(record, "paperCount"));
            if (price <= 0 || Double.IsNaN(price) || Double.IsInfinity(price)) throw new InvalidOperationException("مبلغ عملية الطباعة يجب أن يكون أكبر من صفر.");
            if (paperCount < 1) throw new InvalidOperationException("عدد الأوراق يجب أن يكون واحداً على الأقل.");
            var date = ServiceDailyInvoiceEngine.NormalizeDate((string)record["date"]);
            EnsureMutationDateAllowed(date, "حفظ عملية الطباعة والتصوير", serviceStore);
            if (existing != null) EnsureMutationDateAllowed((string)existing["date"] ?? String.Empty, "تعديل عملية طباعة سابقة", serviceStore);
            var updated = (JObject)record.DeepClone(); var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            updated["id"] = id; updated["date"] = date;
            updated["time"] = String.IsNullOrWhiteSpace((string)updated["time"]) ? DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : (string)updated["time"];
            updated["price"] = Math.Round(price, 2, MidpointRounding.AwayFromZero); updated["paperCount"] = paperCount;
            updated["notes"] = ((string)updated["notes"] ?? String.Empty).Trim();
            updated["dailyInvoiceId"] = "INV-PRG-DAILY-" + date; updated["isDeleted"] = false; updated["updatedAt"] = now;
            var records = serviceSnapshot["printingCopyRecordsV31"].Where(x => (string)x["id"] != id).ToList(); records.Add(updated);
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("printingCopyRecordsV31", id, updated) };
            if (existing != null)
            {
                var oldDate = ServiceDailyInvoiceEngine.NormalizeDate((string)existing["date"]);
                if (oldDate != date)
                {
                    mutations.AddRange(BuildDailyServiceInvoiceChanges(oldDate, null, records, userName, serviceSnapshot, serviceStore));
                    mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(oldDate, mutations, now, serviceSnapshot, serviceStore));
                }
            }
            mutations.AddRange(BuildDailyServiceInvoiceChanges(date, null, records, userName, serviceSnapshot, serviceStore));
            mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(date, mutations, now, serviceSnapshot, serviceStore));
            _sync.CommitBatch(mutations);
        }

        public void DeletePrintingCopyRecord(string id, string userName)
        {
            WithWriteLock(() => DeletePrintingCopyRecordCore(id, userName));
        }

        private void DeletePrintingCopyRecordCore(string id, string userName)
        {
            var serviceWorkspaceSnapshot = ReadWorkspaceSnapshot("serviceOrders", "printingCopyRecordsV31", "accounts", "invoices", "transactions", "dailyClosings");
            var serviceSnapshot = serviceWorkspaceSnapshot.Collections;
            var serviceStore = serviceWorkspaceSnapshot.Store;
            var existing = serviceSnapshot["printingCopyRecordsV31"].FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (existing == null || MoneyMath.B(existing, "isDeleted")) throw new InvalidOperationException("سجل الطباعة غير موجود أو محذوف مسبقاً.");
            EnsureMutationDateAllowed((string)existing["date"] ?? String.Empty, "حذف عملية الطباعة", serviceStore);
            var updated = (JObject)existing.DeepClone(); updated["isDeleted"] = true; updated["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var records = serviceSnapshot["printingCopyRecordsV31"].Where(x => (string)x["id"] != id).ToList(); records.Add(updated);
            var day = ServiceDailyInvoiceEngine.NormalizeDate((string)existing["date"]);
            var mutations = new List<LocalMutation> { LocalMutation.Upsert("printingCopyRecordsV31", id, updated) };
            mutations.AddRange(BuildDailyServiceInvoiceChanges(day, null, records, userName, serviceSnapshot, serviceStore));
            mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(day, mutations, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), serviceSnapshot, serviceStore));
            _sync.CommitBatch(mutations);
        }

        private IList<LocalMutation> BuildDailyServiceInvoiceChanges(string date, IList<JObject> ordersOverride, IList<JObject> printingOverride, string userName)
        {
            var dailySrvWs = ReadWorkspaceSnapshot("serviceOrders", "printingCopyRecordsV31", "accounts", "invoices", "transactions");
            return BuildDailyServiceInvoiceChanges(date, ordersOverride, printingOverride, userName, dailySrvWs.Collections, dailySrvWs.Store);
        }

        private IList<LocalMutation> BuildDailyServiceInvoiceChanges(string date, IList<JObject> ordersOverride,
            IList<JObject> printingOverride, string userName, IDictionary<string, IList<JObject>> snapshot, JObject store)
        {
            return ServiceDailyInvoiceEngine.BuildMutations(date,
                ordersOverride ?? snapshot["serviceOrders"],
                printingOverride ?? snapshot["printingCopyRecordsV31"],
                snapshot["accounts"], snapshot["invoices"], snapshot["transactions"], store ?? new JObject(), userName);
        }

        private static readonly HashSet<string> CoreProtectedAccountIds = new HashSet<string>(new[]
        {
            "ACC-CUST-CASH", "ACC-ASSET-INV", "ACC-LIAB-TAX", "ACC-CAP-MAIN", "ACC-CAP-ADD",
            "ACC-CAP-DRAW", "ACC-CAP-RETAINED", "ACC-CAP-DAILY-CLOSING", "ACC-REV-SALES",
            "ACC-REV-RET", "ACC-REV-DISC", "ACC-REV-OTHER", "ACC-COST-COGS", "ACC-EXP-INVADJ", "ACC-CASH-MAIN"
        }, StringComparer.Ordinal);

        public void ArchiveAccount(string id)
        {
            WithWriteLock(() => ArchiveAccountCore(id));
        }

        private void ArchiveAccountCore(string id)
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
            WithWriteLock(() => RestoreAccountCore(id));
        }

        private void RestoreAccountCore(string id)
        {
            var account = ReadCollection("accounts").FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted"));
            if (account == null) throw new InvalidOperationException("لا يمكن استعادة حساب محذوف منطقياً من الأرشيف. استخدم سلة المحذوفات إن كانت متاحة.");
            if (!MoneyMath.B(account, "isArchived")) throw new InvalidOperationException("الحساب غير مؤرشف.");
            var updated = (JObject)account.DeepClone();
            var previousActive = updated["archivedPreviousActive"] == null || MoneyMath.B(updated, "archivedPreviousActive");
            updated["isArchived"] = false;
            updated["active"] = previousActive;
            updated.Remove("archivedPreviousActive");
            updated.Remove("archivedAt");
            updated["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("accounts", id, updated) });
        }

        public void DeleteUnusedAccount(string id)
        {
            WithWriteLock(() => DeleteUnusedAccountCore(id));
        }

        private void DeleteUnusedAccountCore(string id)
        {
            var ws = ReadWorkspaceSnapshot("accounts", "transactions", "invoices", "dailyJournalEntries", "dailyRepaymentSchedules", "products");
            var snapshot = ws.Collections;
            var store = ws.Store;
            var accounts = snapshot["accounts"];
            var account = accounts.FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted"));
            if (account == null) throw new InvalidOperationException("الحساب غير موجود أو محذوف مسبقاً.");
            if (CoreProtectedAccountIds.Contains(id)) throw new InvalidOperationException("هذا حساب نظامي أساسي ولا يسمح بحذفه.");
            if (String.Equals((string)store["defaultCashboxId"], id, StringComparison.Ordinal))
                throw new InvalidOperationException("هذا الحساب مضبوط كصندوق افتراضي للمحل ولا يمكن حذفه.");
            if (MoneyMath.B(account, "isArchived")) throw new InvalidOperationException("استعد الحساب من الأرشيف أولاً قبل الحذف المنطقي.");
            var nonDeletedTransactions = snapshot["transactions"].Where(t => !MoneyMath.B(t, "isDeleted")).ToList();
            var usedInTransactions = nonDeletedTransactions.Any(t =>
                String.Equals((string)t["fromAccountId"], id, StringComparison.Ordinal) ||
                String.Equals((string)t["toAccountId"], id, StringComparison.Ordinal) ||
                String.Equals((string)t["partyId"], id, StringComparison.Ordinal) ||
                String.Equals((string)t["counterAccountId"], id, StringComparison.Ordinal) ||
                (t["lines"] as JArray ?? new JArray()).OfType<JObject>().Any(l => String.Equals((string)l["accountId"], id, StringComparison.Ordinal)));
            var usedInInvoices = snapshot["invoices"].Any(i => !MoneyMath.B(i, "isDeleted") &&
                (String.Equals((string)i["accountId"], id, StringComparison.Ordinal) ||
                 String.Equals((string)i["partyId"], id, StringComparison.Ordinal) ||
                 String.Equals((string)i["receiveAccountId"], id, StringComparison.Ordinal)));
            var usedInJournal = snapshot["dailyJournalEntries"].Any(e => !MoneyMath.B(e, "isDeleted") &&
                (String.Equals((string)e["partyId"], id, StringComparison.Ordinal) ||
                 String.Equals((string)e["accountId"], id, StringComparison.Ordinal) ||
                 String.Equals((string)e["counterAccountId"], id, StringComparison.Ordinal)));
            var usedInSchedules = snapshot["dailyRepaymentSchedules"].Any(s => !MoneyMath.B(s, "isDeleted") &&
                (String.Equals((string)s["partyId"], id, StringComparison.Ordinal) ||
                 String.Equals((string)s["accountId"], id, StringComparison.Ordinal)));
            var usedInProducts = snapshot["products"].Any(pr => !MoneyMath.B(pr, "isDeleted") &&
                String.Equals((string)pr["supplierId"], id, StringComparison.Ordinal));
            var activeTransactions = nonDeletedTransactions.Where(t => !MoneyMath.B(t, "isArchived")).ToList();
            var balances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, activeTransactions, false,
                snapshot["invoices"], store, (store == null ? null : store["annualClosings"] as JArray)?.OfType<JObject>());
            double currentBalance;
            if (!balances.TryGetValue(id, out currentBalance)) currentBalance = MoneyMath.D(account, "openingBalance");
            if (usedInTransactions || usedInInvoices || usedInJournal || usedInSchedules || usedInProducts || Math.Abs(currentBalance) > 0.005d || Math.Abs(MoneyMath.D(account, "openingBalance")) > 0.005d)
                throw new InvalidOperationException("الحساب مرتبط بحركات أو فواتير أو يومية أو جداول سداد أو أصناف أو يحمل رصيداً. استخدم الأرشفة بدلاً من الحذف.");
            var updated = (JObject)account.DeepClone();
            updated["isDeleted"] = true;
            updated["active"] = false;
            updated["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("accounts", id, updated) });
        }

        public void DeleteManualTransaction(string id)
        {
            WithWriteLock(() => DeleteManualTransactionCore(id));
        }

        private void DeleteManualTransactionCore(string id)
        {
            var txDelWs = ReadWorkspaceSnapshot("accounts", "invoices", "transactions", "dailyClosings");
            var transactionSnapshot = txDelWs.Collections;
            var storeSnapshot = txDelWs.Store;
            var transaction = transactionSnapshot["transactions"].FirstOrDefault(t => String.Equals((string)t["id"], id, StringComparison.Ordinal) && !MoneyMath.B(t, "isDeleted"));
            if (transaction == null) throw new InvalidOperationException("القيد غير موجود أو محذوف.");
            if (MoneyMath.B(transaction, "isArchived")) throw new InvalidOperationException("الحركة مؤرشفة ولا يمكن حذفها من هنا.");
            if (!String.IsNullOrWhiteSpace((string)transaction["invoiceId"])) throw new InvalidOperationException("هذه الحركة مرتبطة بفاتورة؛ افتح الفاتورة لتعديلها أو حذفها حتى لا يختل المخزون.");
            if (!String.IsNullOrWhiteSpace((string)transaction["dailyClosingId"])) throw new InvalidOperationException("قيد إغلاق اليومية محمي؛ افتح محضر الإغلاق لمراجعته.");
            if (!String.IsNullOrWhiteSpace((string)transaction["annualClosingId"])) throw new InvalidOperationException("قيد تابع لسنة مالية مغلقة ولا يمكن حذفه.");
            if (!String.IsNullOrWhiteSpace((string)transaction["djEntryId"])) throw new InvalidOperationException("هذه الحركة مرتبطة بدفتر اليومية؛ احذفها أو عدّلها من دفتر اليومية.");
            if (DailyCustomersEngine.IsDailyCustomerTransaction(transaction)) throw new InvalidOperationException("هذه الحركة تخص العملاء اليوميين؛ احذفها من شاشة العملاء اليوميين.");
            var type = (string)transaction["type"] ?? "";
            if (type == "opening" || type == "opening_balance") throw new InvalidOperationException("قيد الرصيد الافتتاحي محمي. استخدم قيد تسوية متوازناً بدلاً من حذفه.");
            if (!String.Equals(type, "manual_journal", StringComparison.OrdinalIgnoreCase) && !IsEditablePartyVoucherType(type))
                throw new InvalidOperationException("هذا القيد صادر عن مصدر آخر ولا يمكن حذفه من كشف الحساب.");
            EnsureMutationDateAllowed((string)transaction["date"] ?? String.Empty, "حذف القيد", storeSnapshot);
            var updated = (JObject)transaction.DeepClone();
            updated["isDeleted"] = true;
            updated["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var delTxMutations = new List<LocalMutation> { LocalMutation.Upsert("transactions", id, updated) };
            var delTxDate = ServiceDailyInvoiceEngine.NormalizeDate((string)transaction["date"] ?? String.Empty);
            if (!String.IsNullOrWhiteSpace(delTxDate))
                delTxMutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(delTxDate, delTxMutations, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), transactionSnapshot, storeSnapshot));
            _sync.CommitBatch(delTxMutations);
        }

        public void DeleteQuotation(string id)
        {
            WithWriteLock(() => DeleteQuotationCore(id));
        }

        private void DeleteQuotationCore(string id)
        {
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentException("معرف عرض السعر مطلوب.", "id");
            var quoDelWs = ReadWorkspaceSnapshot("quotations");
            var snapshot = quoDelWs.Collections;
            var storeSnapshot = quoDelWs.Store;
            var quotation = snapshot["quotations"].FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted"));
            if (quotation == null) throw new InvalidOperationException("عرض السعر غير موجود أو محذوف مسبقاً.");
            EnsureMutationDateAllowed((string)quotation["date"] ?? String.Empty, "حذف عرض السعر", storeSnapshot);
            if (String.Equals((string)quotation["status"], "converted", StringComparison.OrdinalIgnoreCase) || !String.IsNullOrWhiteSpace((string)quotation["convertedInvoiceId"]))
                throw new InvalidOperationException("عرض السعر تم تحويله إلى فاتورة؛ لا يمكن حذف سجل التحويل المرتبط به.");
            var delNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var updated = (JObject)quotation.DeepClone();
            updated["isDeleted"] = true; updated["deletedAt"] = delNow; updated["updatedAt"] = delNow;
            _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("quotations", id, updated) });
        }


        public JObject ConvertQuotationToInvoice(string quotationId, string userName)
        {
            return WithWriteLock(() => ConvertQuotationToInvoiceCore(quotationId, userName));
        }

        private JObject ConvertQuotationToInvoiceCore(string quotationId, string userName)
        {
            if (String.IsNullOrWhiteSpace(quotationId)) throw new ArgumentException("معرف عرض السعر مطلوب.", "quotationId");
            var preflight = ReadWorkspaceSnapshot("quotations");
            var preflightQuotation = preflight.Collections["quotations"].FirstOrDefault(x => String.Equals((string)x["id"], quotationId, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted"));
            if (preflightQuotation == null) throw new InvalidOperationException("عرض السعر غير موجود أو محذوف.");
            if (String.Equals((string)preflightQuotation["status"], "converted", StringComparison.OrdinalIgnoreCase) || !String.IsNullOrWhiteSpace((string)preflightQuotation["convertedInvoiceId"]))
                throw new InvalidOperationException("تم تحويل عرض السعر مسبقاً إلى فاتورة.");
            var preflightWholesale = MoneyMath.B(preflightQuotation, "isWholesaleSaleV31");
            if (!_sync.IsOwnerSession && !(_sync.HasPermission("create_sales") || _sync.HasPermission("edit_delete_sales") ||
                (preflightWholesale && _sync.HasPermission("manage_wholesale_sales"))))
                throw new UnauthorizedAccessException("لا تملك صلاحية تحويل عرض السعر إلى فاتورة مبيعات.");
            EnsureDefaultStructuresCore();
            var convWs = ReadWorkspaceSnapshot("quotations", "accounts", "products", "warehouses", "invoices", "stockMovements", "stockAdjustments", "transactions", "dailyClosings");
            var snapshot = convWs.Collections;
            var store = convWs.Store ?? new JObject();
            var quotation = snapshot["quotations"].FirstOrDefault(x => String.Equals((string)x["id"], quotationId, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted"));
            if (quotation == null) throw new InvalidOperationException("عرض السعر غير موجود أو محذوف.");
            if (String.Equals((string)quotation["status"], "converted", StringComparison.OrdinalIgnoreCase) || !String.IsNullOrWhiteSpace((string)quotation["convertedInvoiceId"]))
                throw new InvalidOperationException("تم تحويل عرض السعر مسبقاً إلى فاتورة.");
            var isWholesaleQuote = MoneyMath.B(quotation, "isWholesaleSaleV31");
            if (!_sync.IsOwnerSession &&
                !(_sync.HasPermission("create_sales") || _sync.HasPermission("edit_delete_sales") ||
                  (isWholesaleQuote && _sync.HasPermission("manage_wholesale_sales"))))
                throw new UnauthorizedAccessException("لا تملك صلاحية تحويل عرض السعر إلى فاتورة مبيعات.");
            var partyId = (string)quotation["partyId"] ?? "ACC-CUST-CASH";
            if (String.IsNullOrWhiteSpace(partyId)) partyId = "ACC-CUST-CASH";
            var cashId = (string)store["defaultCashboxId"];
            if (String.IsNullOrWhiteSpace(cashId)) cashId = "ACC-CASH-MAIN";
            var warehouseId = (string)store["defaultWarehouseId"];
            if (String.IsNullOrWhiteSpace(warehouseId)) warehouseId = "WH-MAIN";
            EnsureMutationDateAllowed(DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "تحويل عرض السعر إلى فاتورة", store);
            var draft = new JObject
            {
                ["kind"] = "sale", ["paymentMethod"] = "cash", ["partyId"] = partyId,
                ["receiveAccountId"] = cashId, ["warehouseId"] = warehouseId,
                ["date"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["discount"] = Math.Max(0d, MoneyMath.D(quotation, "discount")), ["tax"] = 0d, ["paidAmount"] = 0d,
                ["isWholesaleSaleV31"] = MoneyMath.B(quotation, "isWholesaleSaleV31"),
                ["notes"] = "تحويل من عرض السعر " + ((string)quotation["number"] ?? quotationId) + (String.IsNullOrWhiteSpace((string)quotation["notes"]) ? "" : " • " + (string)quotation["notes"]),
                ["items"] = quotation["items"] == null ? new JArray() : quotation["items"].DeepClone()
            };
            var result = InvoicePostingEngine.Build(draft, null, snapshot["accounts"], snapshot["products"],
                snapshot["warehouses"], snapshot["invoices"], snapshot["stockMovements"], store, userName, null,
                false, _sync.HasPermission("manage_products"), _sync.IsOwnerSession, snapshot["transactions"], snapshot["stockAdjustments"]);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var converted = (JObject)quotation.DeepClone();
            converted["status"] = "converted";
            converted["convertedInvoiceId"] = (string)result.Invoice["id"];
            converted["convertedInvoiceNumber"] = (string)result.Invoice["number"];
            converted["convertedAt"] = now;
            converted["updatedAt"] = now;
            var mutations = new List<LocalMutation>(result.Mutations);
            mutations.Add(LocalMutation.Upsert("quotations", quotationId, converted));
            var convDate = ServiceDailyInvoiceEngine.NormalizeDate((string)result.Invoice["date"] ?? String.Empty);
            if (!String.IsNullOrWhiteSpace(convDate))
                mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(convDate, mutations, now, snapshot, store));
            _sync.CommitBatch(mutations);
            return result.Invoice;
        }

        public void SaveQuotation(JObject quotation)
        {
            WithWriteLock(() => SaveQuotationCore(quotation));
        }

        private void SaveQuotationCore(JObject quotation)
        {
            if (quotation == null) throw new ArgumentNullException("quotation");
            quotation = (JObject)quotation.DeepClone();
            var items = quotation["items"] as JArray;
            if (items == null || items.Count == 0) throw new InvalidOperationException("أضف بنداً واحداً على الأقل لعرض السعر.");
            var dateText = (string)quotation["date"] ?? DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            DateTime parsedDate;
            if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedDate)) throw new InvalidOperationException("تاريخ عرض السعر غير صالح.");
            var validUntilText = (string)quotation["validUntil"] ?? dateText;
            DateTime validUntil;
            if (!DateTime.TryParseExact(validUntilText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out validUntil) || validUntil.Date < parsedDate.Date)
                throw new InvalidOperationException("تاريخ انتهاء عرض السعر غير صالح أو يسبق تاريخ الإصدار.");
            var saveQuoWs = ReadWorkspaceSnapshot("quotations", "products", "accounts");
            var store = saveQuoWs.Store ?? new JObject();
            EnsureMutationDateAllowed(dateText, "حفظ عرض السعر", store);
            var id = quotation["id"] == null ? "QUO-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) : quotation["id"].ToString();
            var snapshot = saveQuoWs.Collections;
            var quotations = snapshot["quotations"];
            var isNewQuotation = quotation["id"] == null || !quotations.Any(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            var current = quotations.FirstOrDefault(x => String.Equals((string)x["id"], id, StringComparison.Ordinal));
            if (current != null && MoneyMath.B(current, "isDeleted")) throw new InvalidOperationException("عرض السعر محذوف منطقياً؛ لا يمكن إحياؤه من محرر مفتوح.");
            if (current != null && String.Equals((string)current["status"], "converted", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("تم تحويل عرض السعر إلى فاتورة؛ لا يمكن تعديله بعد التحويل.");
            var productIds = new HashSet<string>(snapshot["products"].Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived")).Select(p => (string)p["id"] ?? String.Empty), StringComparer.Ordinal);
            var number = ((string)quotation["number"] ?? String.Empty).Trim();
            var isAutoNumber = number.Length == 0;
            var nextQuotationNum = (int)MoneyMath.D(store, "nextQuotationNum");
            if (isAutoNumber) number = "QUO-" + Math.Max(1, nextQuotationNum).ToString("0000", CultureInfo.InvariantCulture);
            if (quotations.Any(x => !String.Equals((string)x["id"], id, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted") && String.Equals((string)x["number"], number, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("رقم عرض السعر مستخدم بالفعل: " + number);
            var partyId = (string)quotation["partyId"] ?? String.Empty;
            if (!String.IsNullOrWhiteSpace(partyId) && !snapshot["accounts"].Any(a => String.Equals((string)a["id"], partyId, StringComparison.Ordinal) && (String.Equals((string)a["category"], "customer", StringComparison.Ordinal) || String.Equals((string)a["category"], "customers", StringComparison.Ordinal)) && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")))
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
                var lineTotal = MoneyMath.Round((qty * price - lineDiscount));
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
            if (isNewQuotation && isAutoNumber)
            {
                var qPatch = new JObject { ["nextQuotationNum"] = Math.Max(1, nextQuotationNum) + 1 };
                if (_sync.IsOwnerSession) qPatch["storeUpdatedAt"] = now;
                mutations.Add(_sync.IsOwnerSession
                    ? LocalMutation.Patch("store", "__root__", qPatch)
                    : LocalMutation.PatchLocalOnly("store", "__root__", qPatch));
            }
            _sync.CommitBatch(mutations);
        }

        // Heavy accounting operations are intentionally callable off the WPF dispatcher.
        // The synchronous methods remain available for deterministic domain-level callers/tests.
        // All UI callers should prefer these wrappers for operations that read whole collections,
        // rebuild ledgers, or atomically post invoices/stock/closing batches.
        public Task<InvoicePostingResult> SaveInvoiceAsync(JObject draft, string editInvoiceId,
            IEnumerable<JObject> supplementalProducts, string newCategory, string userName,
            bool allowFloatingQuickSaleAppend = false)
        {
            var draftCopy = draft == null ? null : (JObject)draft.DeepClone();
            var supplements = (supplementalProducts ?? Enumerable.Empty<JObject>())
                .Where(x => x != null).Select(x => (JObject)x.DeepClone()).ToList();
            return RunLockedAsync(() => SaveInvoiceCore(draftCopy, editInvoiceId, supplements, newCategory, userName, allowFloatingQuickSaleAppend));
        }

        public Task<InvoicePostingResult> AppendFloatingQuickSaleItemsAsync(JArray incomingItems, string userName,
            string preferredCashboxId, string preferredWarehouseId)
        {
            var itemsCopy = incomingItems == null ? null : (JArray)incomingItems.DeepClone();
            return RunLockedAsync(() => AppendFloatingQuickSaleItemsCore(itemsCopy, userName, preferredCashboxId, preferredWarehouseId));
        }

        public Task SaveProductAsync(JObject product, string warehouseId, double requestedQuantity,
            bool canManageAccounts, bool canRevalueStockCost, bool postOpeningStockJournal, string userName)
        {
            var copy = product == null ? null : (JObject)product.DeepClone();
            return RunLockedAsync(() => SaveProductCore(copy, warehouseId, requestedQuantity, canManageAccounts,
                canRevalueStockCost, postOpeningStockJournal, userName));
        }

        public Task SaveCompositeProductAsync(JObject product)
        {
            var copy = product == null ? null : (JObject)product.DeepClone();
            return RunLockedAsync(() => SaveCompositeProductCore(copy));
        }

        public Task AdjustStockAsync(string productId, string warehouseId, double newQty, string reason,
            bool canManageAccounts, string userName)
        {
            return RunLockedAsync(() => AdjustStockCore(productId, warehouseId, newQty, reason, canManageAccounts, userName));
        }

        public Task AdjustStockBatchAsync(bool isSurplus, string warehouseId, IList<Tuple<string, double, double>> items,
            string reason, bool canManageAccounts, string userName)
        {
            var itemCopy = (items ?? new List<Tuple<string, double, double>>()).ToList();
            return RunLockedAsync(() => AdjustStockBatchCore(isSurplus, warehouseId, itemCopy, reason, canManageAccounts, userName));
        }

        public Task CommitInvoiceReturnAsync(JObject invoice, IDictionary<string, double> requestedQuantities, string userName)
        {
            var invoiceCopy = invoice == null ? null : (JObject)invoice.DeepClone();
            var quantities = requestedQuantities == null
                ? new Dictionary<string, double>(StringComparer.Ordinal)
                : new Dictionary<string, double>(requestedQuantities, StringComparer.Ordinal);
            return RunLockedAsync(() => CommitInvoiceReturnCore(invoiceCopy, quantities, userName));
        }

        public Task<JObject> PreviewDailyCashClosingAsync(string date)
        {
            return RunLockedAsync(() => PreviewDailyCashClosing(date));
        }

        public Task<JObject> CloseDailyCashboxAsync(string date, double actualBalance, string notes, string userName,
            JObject closingInput, bool canManageAdditionalBalance)
        {
            var inputCopy = closingInput == null ? null : (JObject)closingInput.DeepClone();
            return RunLockedAsync(() => CloseDailyCashboxCore(date, actualBalance, notes, userName, inputCopy, canManageAdditionalBalance));
        }

        public Task<AnnualClosingEstimate> PreviewAnnualClosingAsync(int year, DateTime today)
        {
            return RunLockedAsync(() => PreviewAnnualClosing(year, today));
        }

        public Task<JObject> PerformAnnualClosingAsync(int year, string typedYear, string closedBy, bool isOwner)
        {
            return RunLockedAsync(() => PerformAnnualClosingCore(year, typedYear, closedBy, isOwner));
        }

        public Task SaveServiceOrderAsync(JObject order, string userName)
        {
            var copy = order == null ? null : (JObject)order.DeepClone();
            return RunLockedAsync(() => SaveServiceOrderCore(copy, userName));
        }

        public Task DeleteServiceOrderAsync(string id, string userName)
        {
            return RunLockedAsync(() => DeleteServiceOrderCore(id, userName));
        }

        public Task SavePrintingCopyRecordAsync(JObject record, string userName)
        {
            var copy = record == null ? null : (JObject)record.DeepClone();
            return RunLockedAsync(() => SavePrintingCopyRecordCore(copy, userName));
        }

        public Task DeletePrintingCopyRecordAsync(string id, string userName)
        {
            return RunLockedAsync(() => DeletePrintingCopyRecordCore(id, userName));
        }

        public Task<JObject> ConvertQuotationToInvoiceAsync(string quotationId, string userName)
        {
            return RunLockedAsync(() => ConvertQuotationToInvoiceCore(quotationId, userName));
        }

        public Task RestoreArchivedInvoiceAsync(string invoiceId)
        {
            return RunLockedAsync(() => RestoreArchivedInvoiceCore(invoiceId));
        }

        public Task DeleteInvoiceAsync(string invoiceId)
        {
            return RunLockedAsync(() => DeleteInvoiceCore(invoiceId));
        }

        public Task ArchiveProductAsync(string productId)
        {
            return RunLockedAsync(() => ArchiveProductCore(productId));
        }

        public Task DeleteUnusedProductAsync(string productId)
        {
            return RunLockedAsync(() => DeleteUnusedProductCore(productId));
        }

        public Task RestoreProductAsync(string productId)
        {
            return RunLockedAsync(() => RestoreProductCore(productId));
        }

        public Task SaveQuotationAsync(JObject quotation)
        {
            var copy = quotation == null ? null : (JObject)quotation.DeepClone();
            return RunLockedAsync(() => SaveQuotationCore(copy));
        }

        // These wrappers keep full-ledger validation and SQLite work away from the WPF dispatcher.
        public Task SaveAccountAsync(JObject account)
        {
            var copy = account == null ? null : (JObject)account.DeepClone();
            return RunLockedAsync(() => SaveAccountCore(copy));
        }

        public Task SaveAccountWithOpeningTransactionAsync(JObject account, JObject openingTransaction)
        {
            var accountCopy = account == null ? null : (JObject)account.DeepClone();
            var transactionCopy = openingTransaction == null ? null : (JObject)openingTransaction.DeepClone();
            return RunLockedAsync(() => SaveAccountWithOpeningTransactionCore(accountCopy, transactionCopy));
        }

        public Task SaveTransactionAsync(JObject transaction)
        {
            var copy = transaction == null ? null : (JObject)transaction.DeepClone();
            return RunLockedAsync(() => SaveTransactionCore(copy));
        }

        public Task SaveDailyJournalEntryAsync(string id, string name, double amount, string date, string time, string details)
        {
            return RunLockedAsync(() => SaveDailyJournalEntryCore(id, name, amount, date, time, details));
        }

        public Task DeleteUnusedAccountAsync(string id) { return RunLockedAsync(() => DeleteUnusedAccountCore(id)); }
        public Task DeleteManualTransactionAsync(string id) { return RunLockedAsync(() => DeleteManualTransactionCore(id)); }
        public Task DeleteQuotationAsync(string id) { return RunLockedAsync(() => DeleteQuotationCore(id)); }
        public Task DeleteDailyJournalEntryAsync(string id) { return RunLockedAsync(() => DeleteDailyJournalEntryCore(id)); }
        public Task ArchiveDailyJournalEntryAsync(string id) { return RunLockedAsync(() => ArchiveDailyJournalEntryCore(id)); }
        public Task SettleDailyJournalEntryAsync(string id) { return RunLockedAsync(() => SettleDailyJournalEntryCore(id)); }
        public Task ArchiveDailyClosingAsync(string id) { return RunLockedAsync(() => ArchiveDailyClosingCore(id)); }
        public Task DeleteDailyClosingAsync(string id, long nowEpochMillis) { return RunLockedAsync(() => DeleteDailyClosingCore(id, nowEpochMillis)); }
        public Task RestoreAccountAsync(string id) { return RunLockedAsync(() => RestoreAccountCore(id)); }
        public Task RestoreArchivedManualTransactionAsync(string id) { return RunLockedAsync(() => RestoreArchivedManualTransactionCore(id)); }
        public Task RestoreDailyJournalEntryAsync(string id) { return RunLockedAsync(() => RestoreDailyJournalEntryCore(id)); }
        public Task RestoreDailyClosingAsync(string id) { return RunLockedAsync(() => RestoreDailyClosingCore(id)); }
        public Task RestoreServiceOrderAsync(string id, string userName) { return RunLockedAsync(() => RestoreServiceOrderCore(id, userName)); }
        public Task TransferProductStockAsync(string productId, string fromWarehouseId, string toWarehouseId, double quantity, string userName)
        {
            return RunLockedAsync(() => TransferProductStockCore(productId, fromWarehouseId, toWarehouseId, quantity, userName));
        }

        public Task SaveCustomAccountCategoryAsync(JObject category)
        {
            var copy = category == null ? null : (JObject)category.DeepClone();
            return RunLockedAsync(() => SaveCustomAccountCategoryCore(copy));
        }
        public Task SetCustomAccountCategoryArchivedAsync(string categoryId, bool archived)
        {
            return RunLockedAsync(() => SetCustomAccountCategoryArchivedCore(categoryId, archived));
        }
        public Task DeleteCustomAccountCategoryAsync(string categoryId)
        {
            return RunLockedAsync(() => DeleteCustomAccountCategoryCore(categoryId));
        }
        public Task SaveProductCategoryAsync(string oldName, string newName)
        {
            return RunLockedAsync(() => SaveProductCategoryCore(oldName, newName));
        }
        public Task DeleteProductCategoryAsync(string categoryName)
        {
            return RunLockedAsync(() => DeleteProductCategoryCore(categoryName));
        }

        public Task<bool> EnsureDefaultStructuresAsync() { return RunLockedAsync(() => EnsureDefaultStructuresCore()); }
        public Task SaveWarehouseAsync(JObject warehouse)
        {
            var copy = warehouse == null ? null : (JObject)warehouse.DeepClone();
            return RunLockedAsync(() => SaveWarehouseCore(copy));
        }
        public Task SetDefaultWarehouseAsync(string warehouseId) { return RunLockedAsync(() => SetDefaultWarehouseCore(warehouseId)); }
        public Task DeleteWarehouseAsync(string warehouseId) { return RunLockedAsync(() => DeleteWarehouseCore(warehouseId)); }
        public Task ArchiveAccountAsync(string id) { return RunLockedAsync(() => ArchiveAccountCore(id)); }
        public Task HardDeleteArchivedEntityAsync(string entityType, string id, bool canManageTrashArchive,
            bool canManageEntity, bool isOwner, string userName)
        {
            return RunLockedAsync(() => HardDeleteArchivedEntityCore(entityType, id, canManageTrashArchive, canManageEntity, isOwner, userName));
        }

        private AccountingWorkspaceReadSnapshot ReadDailyCustomerSnapshot()
        {
            return ReadWorkspaceSnapshot("accounts", "transactions", "invoices", "dailyClosings", "products", "stockMovements");
        }

        private static long DcNow() { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }

        private static string DcId(string prefix, long now)
        {
            return prefix + now.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6).ToUpperInvariant();
        }

        private static JObject FindDailyTransaction(AccountingWorkspaceReadSnapshot ws, string id)
        {
            var tx = ws.Collections["transactions"].FirstOrDefault(x => (string)x["id"] == id);
            if (tx == null || !DailyCustomersEngine.IsDailyCustomerTransaction(tx) || MoneyMath.B(tx, "isDeleted") || MoneyMath.B(tx, "isArchived"))
                throw new InvalidOperationException("المعاملة غير موجودة أو محذوفة أو مؤرشفة.");
            return tx;
        }

        private static void EnsureDailyCustomersAccount(AccountingWorkspaceReadSnapshot ws, IList<LocalMutation> mutations, long now)
        {
            var existing = ws.Collections["accounts"].FirstOrDefault(x => (string)x["id"] == DailyCustomersEngine.AccountId);
            if (existing != null && !MoneyMath.B(existing, "isDeleted") && !MoneyMath.B(existing, "isArchived") &&
                (existing["active"] == null || MoneyMath.B(existing, "active"))) return;
            var account = existing != null ? (JObject)existing.DeepClone() : new JObject
            {
                ["id"] = DailyCustomersEngine.AccountId, ["code"] = DailyCustomersEngine.AccountCode,
                ["name"] = DailyCustomersEngine.AccountName,
                ["createdAt"] = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["notes"] = "حساب تجميعي للعملاء اليوميين المؤقتين"
            };
            account["category"] = "customer"; account["nature"] = "debit"; account["active"] = true;
            account["isDeleted"] = false; account["isArchived"] = false; account["updatedAt"] = now;
            mutations.Add(LocalMutation.Upsert("accounts", DailyCustomersEngine.AccountId, account));
        }

        private void CommitDailyCustomers(AccountingWorkspaceReadSnapshot ws, List<LocalMutation> mutations, IEnumerable<string> dates, long now)
        {
            foreach (var date in dates.Where(x => !String.IsNullOrWhiteSpace(x)).Distinct().ToList())
                mutations.AddRange(BuildDailyClosingRefreshMutationsAfterBatch(date, mutations, now, ws.Collections, ws.Store));
            _sync.CommitBatch(mutations);
        }

        private static JObject NewDailyTransaction(string id, string date, long now, string userName, decimal amount)
        {
            return new JObject
            {
                ["id"] = id, ["date"] = date, ["time"] = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture),
                ["timestamp"] = now, ["partyId"] = DailyCustomersEngine.AccountId, ["amount"] = (double)amount,
                ["user"] = String.IsNullOrWhiteSpace(userName) ? "المدير" : userName,
                ["syncStatus"] = "pending", ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now
            };
        }

        private static void ApplyCashEntry(JObject tx, string description, decimal amount, string mode, bool isOpening)
        {
            var lahu = mode == "lahu";
            var counter = isOpening ? DailyCustomersEngine.CapitalAccountId : DailyCustomersEngine.CashAccountId;
            var from = lahu ? DailyCustomersEngine.AccountId : counter;
            var to = lahu ? counter : DailyCustomersEngine.AccountId;
            tx["type"] = isOpening ? "opening" : lahu ? "customer_payment" : "add_debt";
            tx["typeLabel"] = isOpening ? (lahu ? "عميل يومي (افتتاحي له)" : "عميل يومي (افتتاحي عليه)")
                : (lahu ? "عميل يومي (له)" : "عميل يومي (عليه)");
            tx["fromAccountId"] = from; tx["toAccountId"] = to; tx["counterAccountId"] = counter;
            tx["amount"] = (double)amount; tx["description"] = description; tx["lahuAlayhMode"] = lahu ? "lahu" : "alayh";
            tx["lines"] = DailyCustomersEngine.Lines(to, from, amount, description);
        }

        private static decimal RequirePositive(decimal amount)
        {
            var rounded = MoneyMath.Round(amount);
            if (rounded <= 0m) throw new InvalidOperationException("أدخل مبلغاً صحيحاً أكبر من صفر.");
            return rounded;
        }

        /// <summary>إضافة معاملة جديدة (entryId فارغ) أو تعديل معاملة نقدية/افتتاحية قائمة.</summary>
        public void SaveDailyCustomerEntry(string entryId, string name, string details, decimal amount, string mode,
            string date, bool isOpening, string userName)
        {
            WithWriteLock(() =>
            {
                var value = RequirePositive(amount);
                if (String.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("اسم العميل مطلوب.");
                var ws = ReadDailyCustomerSnapshot();
                EnsureMutationDateAllowed(date, "حفظ معاملة العميل اليومي", ws.Store);
                var now = DcNow();
                var mutations = new List<LocalMutation>();
                var dates = new List<string> { date };
                JObject tx;
                if (String.IsNullOrWhiteSpace(entryId))
                {
                    EnsureDailyCustomersAccount(ws, mutations, now);
                    tx = NewDailyTransaction(DcId("TX-DCUST-", now), date, now, userName, value);
                    tx["docRef"] = DailyCustomersEngine.EntryDocRef;
                }
                else
                {
                    var existing = FindDailyTransaction(ws, entryId);
                    if ((string)existing["counterAccountId"] == DailyCustomersEngine.SalesAccountId)
                        throw new InvalidOperationException("معاملة بيع الصنف لا تُعدّل؛ احذفها ثم أعد البيع حتى يبقى المخزون صحيحاً.");
                    EnsureMutationDateAllowed((string)existing["date"], "تعديل معاملة العميل اليومي", ws.Store);
                    dates.Add((string)existing["date"]);
                    tx = (JObject)existing.DeepClone();
                    tx["date"] = date; tx["updatedAt"] = now; tx["syncStatus"] = "pending";
                }
                ApplyCashEntry(tx, DailyCustomersEngine.EntryDescription(name, details), value, mode, isOpening);
                mutations.Add(LocalMutation.Upsert("transactions", (string)tx["id"], tx));
                CommitDailyCustomers(ws, mutations, dates, now);
            });
        }

        /// <summary>سداد (lahu) أو إضافة دين (alayh) على معاملة قائمة، أو تعديل دفعة سابقة.</summary>
        public void SaveDailyCustomerPayment(string entryId, string paymentId, decimal amount, string mode,
            string date, string note, string userName)
        {
            WithWriteLock(() =>
            {
                var value = RequirePositive(amount);
                var ws = ReadDailyCustomerSnapshot();
                EnsureMutationDateAllowed(date, "حفظ دفعة العميل اليومي", ws.Store);
                var root = FindDailyTransaction(ws, entryId);
                string name, details;
                DailyCustomersEngine.ParseDescription((string)root["description"], out name, out details);
                var now = DcNow();
                var mutations = new List<LocalMutation>();
                var dates = new List<string> { date };
                JObject tx;
                if (String.IsNullOrWhiteSpace(paymentId))
                {
                    EnsureDailyCustomersAccount(ws, mutations, now);
                    tx = NewDailyTransaction(DcId("TX-DCPAY-", now), date, now, userName, value);
                    tx["docRef"] = DailyCustomersEngine.PayDocRefPrefix + entryId;
                }
                else
                {
                    var existing = FindDailyTransaction(ws, paymentId);
                    if ((string)existing["counterAccountId"] == DailyCustomersEngine.SalesAccountId)
                        throw new InvalidOperationException("حركة بيع الصنف لا تُعدّل؛ احذفها ثم أعد البيع حتى يبقى المخزون صحيحاً.");
                    EnsureMutationDateAllowed((string)existing["date"], "تعديل دفعة العميل اليومي", ws.Store);
                    dates.Add((string)existing["date"]);
                    mode = (string)existing["lahuAlayhMode"];
                    tx = (JObject)existing.DeepClone();
                    tx["date"] = date; tx["updatedAt"] = now; tx["syncStatus"] = "pending";
                }
                var description = DailyCustomersEngine.PaymentDescription(name, note, mode);
                ApplyCashEntry(tx, description, value, mode, false);
                mutations.Add(LocalMutation.Upsert("transactions", (string)tx["id"], tx));
                CommitDailyCustomers(ws, mutations, dates, now);
            });
        }

        /// <summary>بيع صنف على الحساب: يخصم المخزون ولا يمس الصندوق حتى السداد.</summary>
        public void SellToDailyCustomer(string parentEntryId, string name, string note, string productId,
            decimal quantity, decimal unitPrice, string date, string userName)
        {
            WithWriteLock(() =>
            {
                var qty = MoneyMath.Round(quantity, 4);
                if (qty <= 0m || unitPrice < 0m) throw new InvalidOperationException("أدخل كمية وسعر بيع صحيحين.");
                var total = RequirePositive(qty * MoneyMath.Round(unitPrice));
                var ws = ReadDailyCustomerSnapshot();
                EnsureMutationDateAllowed(date, "بيع صنف لعميل يومي", ws.Store);
                var store = ws.Store;
                var products = ws.Collections["products"];
                var product = products.FirstOrDefault(x => (string)x["id"] == productId && !MoneyMath.B(x, "isDeleted") &&
                    !MoneyMath.B(x, "isArchived") && (x["active"] == null || MoneyMath.B(x, "active")));
                if (product == null) throw new InvalidOperationException("الصنف غير موجود أو غير نشط.");
                if (store["allowSellBelowCost"] != null && !MoneyMath.B(store, "allowSellBelowCost"))
                {
                    var composite = product["compositeComponents"] as JArray;
                    var cost = MoneyMath.B(product, "isComposite") && composite != null
                        ? composite.OfType<JObject>().Sum(c =>
                        {
                            var p = products.FirstOrDefault(x => (string)x["id"] == (string)c["productId"]);
                            return p == null ? 0d : MoneyMath.D(c, "quantity") * DoubleEntryAndBalanceEngine.ResolveProductUnitCost(p, store);
                        })
                        : DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, store);
                    if (cost > 0.005 && (double)unitPrice + 0.005 < cost)
                        throw new InvalidOperationException("غير مسموح بالبيع بأقل من التكلفة.");
                }

                var requirements = new Dictionary<string, decimal>(StringComparer.Ordinal);
                var components = product["compositeComponents"] as JArray;
                if (MoneyMath.B(product, "isComposite") && components != null && components.Count > 0)
                    foreach (var c in components.OfType<JObject>())
                    {
                        var id = (string)c["productId"] ?? "";
                        decimal previous; requirements.TryGetValue(id, out previous);
                        requirements[id] = previous + MoneyMath.Round(MoneyMath.D(c, "quantity") * (double)qty, 4);
                    }
                else requirements[productId] = qty;

                JObject root = null;
                string customer = (name ?? "").Trim(), rootDetails;
                if (!String.IsNullOrWhiteSpace(parentEntryId))
                {
                    root = FindDailyTransaction(ws, parentEntryId);
                    DailyCustomersEngine.ParseDescription((string)root["description"], out customer, out rootDetails);
                }
                if (customer.Length == 0) throw new InvalidOperationException("اسم العميل مطلوب.");

                var now = DcNow();
                var mutations = new List<LocalMutation>();
                EnsureDailyCustomersAccount(ws, mutations, now);
                var txId = DcId(root == null ? "TX-DCUST-" : "TX-DCPAY-", now);
                var allowNegative = MoneyMath.B(store, "allowNegativeStock");

                foreach (var pair in requirements)
                {
                    var item = products.FirstOrDefault(x => (string)x["id"] == pair.Key);
                    if (item == null) throw new InvalidOperationException("أحد مكونات الصنف غير موجود.");
                    var updated = (JObject)item.DeepClone();
                    var map = updated["warehouseQty"] as JObject;
                    if (map == null || !map.HasValues) map = new JObject { ["WH-MAIN"] = MoneyMath.D(updated, "currentQty") };
                    var available = MoneyMath.Round(MoneyMath.D(map, "WH-MAIN"), 4);
                    if (!allowNegative && available < pair.Value)
                        throw new InvalidOperationException("الكمية غير كافية للصنف " + (string)item["name"] + ": المطلوب " +
                            pair.Value.ToString("0.####", CultureInfo.InvariantCulture) + " والمتوفر " + available.ToString("0.####", CultureInfo.InvariantCulture) + ".");
                    map["WH-MAIN"] = (double)(available - pair.Value);
                    var newQty = MoneyMath.Round(MoneyMath.D(updated, "currentQty"), 4) - pair.Value;
                    updated["warehouseQty"] = map; updated["currentQty"] = (double)newQty; updated["updatedAt"] = now;
                    mutations.Add(LocalMutation.Upsert("products", pair.Key, updated));
                    var movementId = DcId("MOV-DCUST-", now);
                    mutations.Add(LocalMutation.Upsert("stockMovements", movementId, new JObject
                    {
                        ["id"] = movementId, ["date"] = date, ["time"] = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture),
                        ["productId"] = pair.Key, ["type"] = "بيع", ["qtyChange"] = (double)(-pair.Value),
                        ["balanceAfter"] = (double)newQty, ["warehouseId"] = "WH-MAIN",
                        ["docRef"] = DailyCustomersEngine.SaleDocRefPrefix + txId,
                        ["notes"] = "بيع عميل يومي: " + customer + " — " + (string)item["name"],
                        ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now
                    }));
                }

                var itemText = (string)product["name"] + " × " + qty.ToString("0.####", CultureInfo.InvariantCulture);
                if (!String.IsNullOrWhiteSpace(note)) itemText += " (" + note.Trim() + ")";
                var description = root == null ? DailyCustomersEngine.EntryDescription(customer, itemText) : "بيع صنف: " + itemText;
                var tx = NewDailyTransaction(txId, date, now, userName, total);
                tx["type"] = "add_debt"; tx["typeLabel"] = "بيع صنف عميل يومي (عليه)";
                tx["fromAccountId"] = DailyCustomersEngine.SalesAccountId; tx["toAccountId"] = DailyCustomersEngine.AccountId;
                tx["counterAccountId"] = DailyCustomersEngine.SalesAccountId; tx["lahuAlayhMode"] = "alayh";
                tx["description"] = description;
                tx["docRef"] = root == null ? DailyCustomersEngine.EntryDocRef : DailyCustomersEngine.PayDocRefPrefix + parentEntryId;
                tx["lines"] = DailyCustomersEngine.Lines(DailyCustomersEngine.AccountId, DailyCustomersEngine.SalesAccountId, total, description);
                mutations.Add(LocalMutation.Upsert("transactions", txId, tx));
                CommitDailyCustomers(ws, mutations, new[] { date }, now);
            });
        }

        /// <summary>حذف دفعة، أو معاملة أصلية مع كل دفعاتها، مع إرجاع المخزون المبيع.</summary>
        public void DeleteDailyCustomerTransaction(string id)
        {
            WithWriteLock(() =>
            {
                var ws = ReadDailyCustomerSnapshot();
                var target = FindDailyTransaction(ws, id);
                var targets = new List<JObject> { target };
                if ((string)target["docRef"] == DailyCustomersEngine.EntryDocRef)
                    targets.AddRange(ws.Collections["transactions"].Where(x =>
                        (string)x["docRef"] == DailyCustomersEngine.PayDocRefPrefix + id && !MoneyMath.B(x, "isDeleted")));
                foreach (var tx in targets) EnsureMutationDateAllowed((string)tx["date"], "حذف معاملة العميل اليومي", ws.Store);

                var now = DcNow();
                var mutations = new List<LocalMutation>();
                var saleRefs = new HashSet<string>(targets.Select(x => DailyCustomersEngine.SaleDocRefPrefix + (string)x["id"]), StringComparer.Ordinal);
                var restore = new Dictionary<string, decimal>(StringComparer.Ordinal);
                foreach (var movement in ws.Collections["stockMovements"].Where(x => saleRefs.Contains((string)x["docRef"] ?? "") && !MoneyMath.B(x, "isDeleted")))
                {
                    var key = ((string)movement["productId"] ?? "") + "\n" + ((string)movement["warehouseId"] ?? "WH-MAIN");
                    decimal previous; restore.TryGetValue(key, out previous);
                    restore[key] = previous - MoneyMath.Round(MoneyMath.D(movement, "qtyChange"), 4);
                    var deleted = (JObject)movement.DeepClone(); deleted["isDeleted"] = true; deleted["updatedAt"] = now;
                    mutations.Add(LocalMutation.Upsert("stockMovements", (string)movement["id"], deleted));
                }
                foreach (var group in restore.GroupBy(x => x.Key.Split('\n')[0]))
                {
                    var item = ws.Collections["products"].FirstOrDefault(x => (string)x["id"] == group.Key);
                    if (item == null) continue;
                    var updated = (JObject)item.DeepClone();
                    var map = updated["warehouseQty"] as JObject;
                    if (map == null || !map.HasValues) map = new JObject { ["WH-MAIN"] = MoneyMath.D(updated, "currentQty") };
                    foreach (var pair in group)
                    {
                        var warehouse = pair.Key.Split('\n')[1];
                        map[warehouse] = (double)(MoneyMath.Round(MoneyMath.D(map, warehouse), 4) + pair.Value);
                        updated["currentQty"] = (double)(MoneyMath.Round(MoneyMath.D(updated, "currentQty"), 4) + pair.Value);
                    }
                    updated["warehouseQty"] = map; updated["updatedAt"] = now;
                    mutations.Add(LocalMutation.Upsert("products", group.Key, updated));
                }
                foreach (var tx in targets)
                {
                    var deleted = (JObject)tx.DeepClone(); deleted["isDeleted"] = true; deleted["updatedAt"] = now;
                    mutations.Add(LocalMutation.Upsert("transactions", (string)tx["id"], deleted));
                }
                CommitDailyCustomers(ws, mutations, targets.Select(x => (string)x["date"]), now);
            });
        }
    }

    public sealed class AccountingWorkspaceReadSnapshot
    {
        public JObject Store { get; private set; }
        public IDictionary<string, IList<JObject>> Collections { get; private set; }

        public AccountingWorkspaceReadSnapshot(JObject store, IDictionary<string, IList<JObject>> collections)
        {
            Store = store ?? new JObject();
            Collections = collections ?? new Dictionary<string, IList<JObject>>(StringComparer.Ordinal);
        }
    }
}
