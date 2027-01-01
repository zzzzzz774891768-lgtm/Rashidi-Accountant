using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Infrastructure;

namespace Rashidi.Accountant.Windows.Domain
{
    /// <summary>
    /// Desktop invoice posting implementation based on AllRepositories.saveInvoice in the supplied Android source.
    /// The Android source currently accepts sale, purchase and sale_return only; purchase_return is deliberately rejected.
    /// All resulting nodes are committed to SQLite/outbox atomically by AccountingWorkspaceService.
    /// </summary>
    public static class InvoicePostingEngine
    {
        private const double Epsilon = 0.000001;

        public static InvoicePostingResult Build(JObject draft, string editInvoiceId,
            IList<JObject> accounts, IList<JObject> products, IList<JObject> warehouses,
            IList<JObject> invoices, IList<JObject> movements, JObject store, string userName,
            IEnumerable<JObject> supplementalProducts, bool allowFloatingQuickSaleAppend = false,
            bool canManageProducts = true, bool isOwner = true, IList<JObject> transactions = null,
            IList<JObject> stockAdjustments = null)
        {
            if (draft == null) throw new ArgumentNullException("draft");
            store = store ?? new JObject();
            accounts = accounts ?? new List<JObject>(); products = products ?? new List<JObject>();
            warehouses = warehouses ?? new List<JObject>(); invoices = invoices ?? new List<JObject>();
            movements = movements ?? new List<JObject>();
            transactions = transactions ?? new List<JObject>();
            stockAdjustments = stockAdjustments ?? new List<JObject>();

            var kind = S(draft, "kind", "sale");
            if (kind != "sale" && kind != "purchase" && kind != "sale_return")
                throw new InvalidOperationException("نوع الفاتورة غير مدعوم في نسخة Android المرجعية الحالية. saveInvoice يقبل sale وpurchase وsale_return فقط؛ purchase_return غير مفعّل في المصدر.");
            var paymentMethod = S(draft, "paymentMethod", "cash");
            if (paymentMethod != "cash" && paymentMethod != "credit" && paymentMethod != "mixed")
                throw new InvalidOperationException("طريقة الدفع يجب أن تكون cash أو credit أو mixed.");

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var date = ServiceDailyInvoiceEngine.NormalizeDateStrict(S(draft, "date", null));
            DateTime parsedDate;
            if (date.Length != 10 || !DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedDate))
                throw new InvalidOperationException("التاريخ مفقود أو غير صالح. أدخل تاريخاً صحيحاً بصيغة yyyy-MM-dd؛ لم يتم استبداله بتاريخ اليوم.");

            // The caller supplies freshly parsed, detached SQLite snapshots. Reuse these objects
            // instead of deep-cloning the entire catalogue (large catalogues multiplied peak RAM
            // usage on x86/2GB devices). Only rows mutated by this posting are emitted as updates.
            var workingProducts = (products ?? Enumerable.Empty<JObject>())
                .Where(p => p != null)
                .ToList();
            var workingProductsById = workingProducts
                .Where(p => !String.IsNullOrWhiteSpace(S(p, "id", "")))
                .GroupBy(p => S(p, "id", ""), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var workingProductsByName = new Dictionary<string, JObject>(StringComparer.Ordinal);
            var workingProductsByNameAll = new Dictionary<string, JObject>(StringComparer.Ordinal);
            foreach (var existingProduct in workingProducts)
            {
                var normalizedName = NormalizeName(S(existingProduct, "name", ""));
                if (normalizedName.Length > 0 && !workingProductsByNameAll.ContainsKey(normalizedName))
                    workingProductsByNameAll.Add(normalizedName, existingProduct);
                if (MoneyMath.B(existingProduct, "isDeleted") || MoneyMath.B(existingProduct, "isArchived")) continue;
                if (normalizedName.Length > 0 && !workingProductsByName.ContainsKey(normalizedName))
                    workingProductsByName.Add(normalizedName, existingProduct);
            }
            var touchedProducts = new Dictionary<string, JObject>(StringComparer.Ordinal);
            var supplemental = (supplementalProducts ?? Enumerable.Empty<JObject>()).Where(x => x != null)
                .GroupBy(x => S(x, "id", ""), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (JObject)g.First().DeepClone(), StringComparer.Ordinal);
            var draftItems = draft["items"] as JArray;
            if (draftItems == null || draftItems.Count == 0) throw new InvalidOperationException("أضف صنفاً واحداً على الأقل.");
            var oldInvoice = String.IsNullOrWhiteSpace(editInvoiceId) ? null : invoices.FirstOrDefault(x => S(x, "id", "") == editInvoiceId && !MoneyMath.B(x, "isDeleted"));
            if (!String.IsNullOrWhiteSpace(editInvoiceId) && oldInvoice == null) throw new InvalidOperationException("الفاتورة المطلوب تعديلها غير موجودة أو محذوفة.");
            const string floatingQuickSaleMarker = "بيع سريع موحد عبر الاختصار العائم:";
            var isFloatingQuickSaleAppend = allowFloatingQuickSaleAppend && oldInvoice != null && kind == "sale" &&
                S(oldInvoice, "kind", "") == "sale" && S(oldInvoice, "paymentMethod", "") == "cash" &&
                S(oldInvoice, "partyId", "") == "ACC-CUST-CASH" && S(oldInvoice, "notes", "").StartsWith(floatingQuickSaleMarker, StringComparison.Ordinal);
            if (allowFloatingQuickSaleAppend && !isFloatingQuickSaleAppend && oldInvoice != null)
                throw new InvalidOperationException("تعذر اعتماد مسار الإضافة العائمة على فاتورة غير مخصصة للبيع السريع.");
            if (oldInvoice != null)
            {
                if (MoneyMath.B(oldInvoice, "isArchived")) throw new InvalidOperationException("لا يمكن تعديل فاتورة مؤرشفة.");
                if (S(oldInvoice, "kind", "") != kind) throw new InvalidOperationException("لا يمكن تغيير نوع الفاتورة عند تعديلها.");
                if (S(oldInvoice, "status", "active") == "partially_returned" || S(oldInvoice, "status", "active") == "returned" || HasPositiveValues(oldInvoice["returnedQuantities"]))
                    throw new InvalidOperationException("لا يمكن تعديل فاتورة لها مرتجعات مسجلة؛ استخدم عملية تصحيح مستقلة.");
                var linkedPaymentId = S(oldInvoice, "paymentTxId", "");
                var linkedInvoiceJournalId = S(oldInvoice, "txId", "");
                if (linkedPaymentId.Length > 0 && !String.Equals(linkedPaymentId, linkedInvoiceJournalId, StringComparison.Ordinal))
                {
                    var paymentTx = transactions.FirstOrDefault(tx => String.Equals(S(tx, "id", ""), linkedPaymentId, StringComparison.Ordinal));
                    if (paymentTx == null || MoneyMath.B(paymentTx, "isDeleted"))
                        throw new InvalidOperationException("تعذر التحقق من سند السداد المرتبط بالفاتورة؛ أعد المزامنة قبل تعديلها.");
                }
                // Subsequent-activity guard is evaluated after items and warehouse are resolved (matching Android 1.3.80).
            }

            var nextProductSeq = workingProducts.Select(p => ParseCode(p)).DefaultIfEmpty(100).Max() + 1;
            var resolvedItems = new JArray();
            var oldFloatingItems = isFloatingQuickSaleAppend ? (oldInvoice["items"] as JArray ?? new JArray()) : new JArray();
            var itemIndex = 0;
            foreach (var token in draftItems)
            {
                var item = token as JObject;
                if (item == null) throw new InvalidOperationException("أحد بنود الفاتورة غير صالح.");
                var productId = S(item, "productId", "");
                JObject product;
                if (!workingProductsById.TryGetValue(productId, out product) || MoneyMath.B(product, "isDeleted") || MoneyMath.B(product, "isArchived")) product = null;
                if (kind == "purchase" && product == null)
                {
                    product = FindByName(workingProductsByName, S(item, "name", ""));
                    if (product == null)
                    {
                        var supplementalId = productId;
                        JObject supplied;
                        if (supplementalId.Length > 0 && supplemental.TryGetValue(supplementalId, out supplied)) product = supplied;
                        if (!canManageProducts)
                            throw new UnauthorizedAccessException("لا تملك صلاحية إضافة أصناف جديدة.");
                        if (product == null)
                        {
                            var newName = S(item, "name", "").Trim();
                            if (newName.Length == 0) throw new InvalidOperationException("أدخل اسم الصنف الجديد في فاتورة الشراء.");
                            product = new JObject {
                                ["id"] = "PRD-" + now + "-" + resolvedItems.Count + "-" + Guid.NewGuid().ToString("N").Substring(0, 6),
                                ["code"] = "P-" + nextProductSeq++, ["barcode"] = S(item, "barcode", ""),
                                ["name"] = newName, ["category"] = S(item, "category", "عام"), ["unit"] = S(item, "unit", "حبة"),
                                ["purchasePrice"] = N(item, "price"), ["salePrice"] = N(item, "salePrice"),
                                ["wholesalePrice"] = N(item, "wholesalePrice"),
                                ["lastPurchasePrice"] = N(item, "price"), ["avgCost"] = N(item, "price"),
                                ["minStock"] = N(store, "defaultMinStock", 5), ["openingQty"] = 0, ["currentQty"] = 0,
                                ["warehouseQty"] = new JObject { ["WH-MAIN"] = 0 }, ["supplierId"] = "",
                                ["addedDate"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["description"] = "",
                                ["isArchived"] = false, ["isDeleted"] = false, ["isComposite"] = false,
                                ["compositeComponents"] = new JArray(), ["updatedAt"] = now
                            };
                        }
                        var suppliedName = S(product, "name", "");
                        if (FindByName(workingProductsByNameAll, suppliedName, includeArchivedOrDeleted: true) != null) throw new InvalidOperationException("يوجد صنف بالاسم نفسه؛ اختر الصنف الموجود بدلاً من إنشاء مكرر.");
                        workingProducts.Add(product);
                        var newProductId = S(product, "id", "");
                        if (workingProductsById.ContainsKey(newProductId)) throw new InvalidOperationException("معرف الصنف الجديد مستخدم بالفعل؛ أعد المحاولة.");
                        workingProductsById.Add(newProductId, product);
                        var normalizedNewName = NormalizeName(suppliedName);
                        if (normalizedNewName.Length > 0 && !workingProductsByName.ContainsKey(normalizedNewName)) workingProductsByName.Add(normalizedNewName, product);
                        if (normalizedNewName.Length > 0 && !workingProductsByNameAll.ContainsKey(normalizedNewName)) workingProductsByNameAll.Add(normalizedNewName, product);
                        touchedProducts[newProductId] = product;
                    }
                }
                if (product == null) throw new InvalidOperationException("الصنف المحدد غير موجود أو مؤرشف: " + S(item, "name", productId));
                if (kind == "purchase" && MoneyMath.B(product, "isComposite")) throw new InvalidOperationException("لا يمكن شراء صنف مركب؛ اشترِ مكوناته الأساسية.");

                var qty = N(item, "qty"); var price = N(item, "price"); var lineDiscount = N(item, "discount");
                if (qty <= 0 || price < 0 || lineDiscount < 0 || !Finite(qty) || !Finite(price) || !Finite(lineDiscount) ||
                    qty > 1000000000000d || price > 1000000000000d || lineDiscount > 1000000000000d ||
                    qty * price > 1000000000000d || lineDiscount > qty * price + Epsilon)
                    throw new InvalidOperationException("تحقق من الكمية والسعر وخصم الصنف؛ القيم يجب أن تكون غير سالبة والكمية أكبر من صفر.");
                var priorItemsForEdit = (oldInvoice != null) && (kind == "sale" || kind == "sale_return")
                    ? (oldInvoice["items"] as JArray ?? new JArray())
                    : oldFloatingItems;
                var priorFloatingLine = itemIndex < priorItemsForEdit.Count
                    ? priorItemsForEdit[itemIndex] as JObject : null;
                if ((priorFloatingLine == null || !String.Equals(S(priorFloatingLine, "productId", ""), S(product, "id", ""), StringComparison.Ordinal)) &&
                    (oldInvoice != null) && (kind == "sale" || kind == "sale_return"))
                    priorFloatingLine = priorItemsForEdit.OfType<JObject>().FirstOrDefault(x => String.Equals(S(x, "productId", ""), S(product, "id", ""), StringComparison.Ordinal));
                var preservePriorFloatingLine = (isFloatingQuickSaleAppend || ((oldInvoice != null) && (kind == "sale" || kind == "sale_return"))) &&
                    priorFloatingLine != null &&
                    String.Equals(S(priorFloatingLine, "productId", ""), S(product, "id", ""), StringComparison.Ordinal);
                var hasPriorCost = preservePriorFloatingLine && priorFloatingLine["cost"] != null && priorFloatingLine["cost"].Type != JTokenType.Null && N(priorFloatingLine, "cost") >= 0;
                var itemCost = kind == "purchase" ? price : (hasPriorCost
                    ? N(priorFloatingLine, "cost") : DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, store, N(item, "cost")));
                var snapshot = new JObject {
                    ["productId"] = S(product, "id", ""), ["name"] = S(product, "name", ""),
                    ["unit"] = S(item, "unit", S(product, "unit", "حبة")), ["qty"] = qty,
                    ["price"] = price, ["cost"] = itemCost, ["discount"] = lineDiscount,
                    ["total"] = MoneyMath.Round((qty * price - lineDiscount)),
                    ["barcode"] = S(item, "barcode", S(product, "barcode", "")),
                    ["sourceRecordId"] = item["sourceRecordId"] == null ? JValue.CreateNull() : item["sourceRecordId"].DeepClone(),
                    ["sourceType"] = item["sourceType"] == null ? JValue.CreateNull() : item["sourceType"].DeepClone()
                };
                if (preservePriorFloatingLine)
                {
                    foreach (var key in new[] { "compositeComponents", "compositeComponentCosts", "sourceRecordId", "sourceType" })
                        if (priorFloatingLine[key] != null && priorFloatingLine[key].Type != JTokenType.Null) snapshot[key] = priorFloatingLine[key].DeepClone();
                }
                if (!preservePriorFloatingLine && MoneyMath.B(product, "isComposite") && (kind == "sale" || kind == "sale_return"))
                {
                    var comps = product["compositeComponents"] as JArray ?? new JArray();
                    var error = CompositeProductEngine.ValidateComponents(comps, workingProducts, S(product, "id", ""));
                    if (error != null) throw new InvalidOperationException(error);
                    var captured = new JArray(); var componentCosts = new JObject(); double compositeUnitCost = 0;
                    foreach (var component in comps.OfType<JObject>())
                    {
                        JObject cp;
                        workingProductsById.TryGetValue(S(component, "productId", ""), out cp);
                        if (cp == null) throw new InvalidOperationException("مكون الصنف المركب غير موجود.");
                        var cqty = N(component, "quantity"); var unitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(cp, store, 0);
                        compositeUnitCost += cqty * unitCost; componentCosts[S(cp, "id", "")] = unitCost;
                        captured.Add(new JObject { ["productId"] = S(cp, "id", ""), ["quantity"] = cqty });
                    }
                    snapshot["cost"] = compositeUnitCost; snapshot["compositeComponents"] = captured; snapshot["compositeComponentCosts"] = componentCosts;
                }
                var effectiveSellUnit = qty > 0d ? Math.Max(0d, (qty * price - lineDiscount) / qty) : price;
                if (kind == "sale" && store != null && store["allowSellBelowCost"] != null && !MoneyMath.B(store, "allowSellBelowCost") &&
                    N(snapshot, "cost") > 0.000001d && effectiveSellUnit + 0.005d < N(snapshot, "cost"))
                    throw new InvalidOperationException("غير مسموح بالبيع بأقل من التكلفة للصنف: " + S(product, "name", "") + ".");
                resolvedItems.Add(snapshot);
                itemIndex++;
            }

            double subtotal = (double)MoneyMath.Round(resolvedItems.OfType<JObject>().Sum(x => N(x, "total")));
            var discount = N(draft, "discount"); var taxInput = N(draft, "tax"); var paidInput = N(draft, "paidAmount");
            if (kind == "sale" && discount > 0.005d && subtotal > 0.000001d && store != null && store["allowSellBelowCost"] != null && !MoneyMath.B(store, "allowSellBelowCost"))
            {
                var netRatio = Math.Max(0d, (subtotal - discount) / subtotal);
                foreach (var row in resolvedItems.OfType<JObject>())
                {
                    var rowQty = N(row, "qty");
                    var rowCost = N(row, "cost");
                    if (rowQty <= 0d || rowCost <= 0.000001d) continue;
                    var netUnitAfterGlobal = (N(row, "total") * netRatio) / rowQty;
                    if (netUnitAfterGlobal + 0.005d < rowCost)
                        throw new InvalidOperationException("الخصم العام يجعل سعر البيع أقل من التكلفة للصنف: " + S(row, "name", "") + ".");
                }
            }
            if (discount < 0 || discount > subtotal + Epsilon || taxInput < 0 || paidInput < 0 ||
                !Finite(discount) || !Finite(taxInput) || !Finite(paidInput) || subtotal > 1000000000000d ||
                discount > 1000000000000d || taxInput > 1000000000000d || paidInput > 1000000000000d)
                throw new InvalidOperationException("الخصم العام أو الضريبة أو المدفوع يحتوي قيمة غير صالحة.");

            var warehouseId = S(draft, "warehouseId", "WH-MAIN");
            if (warehouseId.Length == 0) warehouseId = "WH-MAIN";
            if (warehouses.Count > 0 && !warehouses.Any(w => S(w, "id", "") == warehouseId && !MoneyMath.B(w, "isDeleted")))
                throw new InvalidOperationException("المخزن المحدد غير موجود أو محذوف.");
            var partyId = S(draft, "partyId", kind == "sale" ? "ACC-CUST-CASH" : "");
            if ((kind == "purchase" || kind == "sale_return") && partyId.Length == 0) throw new InvalidOperationException("حدد المورد أو العميل قبل الحفظ.");
            var party = accounts.FirstOrDefault(a => S(a, "id", "") == partyId && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"));
            if (party == null) throw new InvalidOperationException("حساب العميل/المورد غير موجود أو مؤرشف.");
            if (kind == "purchase" && S(party, "category", "") != "supplier" && S(party, "category", "") != "suppliers") throw new InvalidOperationException("يجب اختيار حساب من فئة الموردين لفاتورة الشراء.");
            if ((kind == "sale" || kind == "sale_return") && partyId != "ACC-CUST-CASH" && S(party, "category", "") != "customer" && S(party, "category", "") != "customers")
                throw new InvalidOperationException("يجب اختيار حساب من فئة العملاء لفاتورة البيع أو المرتجع.");
            if (kind == "sale_return" && (paymentMethod == "credit" || paymentMethod == "mixed") && partyId == "ACC-CUST-CASH")
                throw new InvalidOperationException("حدد العميل لمرتجع البيع الآجل أو الجزئي.");

            var cashId = S(draft, "receiveAccountId", S(store, "defaultCashboxId", "ACC-CASH-MAIN"));
            var cash = accounts.FirstOrDefault(a => S(a, "id", "") == cashId && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")));
            if (cash == null || !(new[] { "cashbox", "bank", "wallet" }.Contains(S(cash, "category", ""))))
                throw new InvalidOperationException("اختر صندوقاً أو بنكاً أو محفظة نشطة.");

            if (oldInvoice != null && !isFloatingQuickSaleAppend)
            {
                var oldReqCheck = AggregateStockRequirements(oldInvoice["items"] as JArray ?? new JArray(), workingProductsById);
                var newReqCheck = AggregateStockRequirements(resolvedItems, workingProductsById);
                var warehouseChanged = !String.Equals(S(oldInvoice, "warehouseId", "WH-MAIN"), warehouseId, StringComparison.Ordinal);
                var changedProductIds = new HashSet<string>(StringComparer.Ordinal);
                if (warehouseChanged)
                {
                    foreach (var k in oldReqCheck.Keys) changedProductIds.Add(k);
                    foreach (var k in newReqCheck.Keys) changedProductIds.Add(k);
                }
                else
                {
                    foreach (var k in oldReqCheck.Keys.Union(newReqCheck.Keys))
                    {
                        double oq = 0d, nq = 0d;
                        oldReqCheck.TryGetValue(k, out oq);
                        newReqCheck.TryGetValue(k, out nq);
                        if (Math.Abs(oq - nq) > Epsilon) changedProductIds.Add(k);
                    }
                }
                if (kind == "purchase")
                {
                    var storeTaxEnabled = MoneyMath.B(store, "taxEnabled");
                    var storeTaxRate = Math.Max(0d, Math.Min(100d, N(store, "taxRate")));
                    var storeTaxIncluded = storeTaxEnabled && MoneyMath.B(store, "taxIncluded");
                    var newPreNetForCost = Math.Max(0d, subtotal - discount);
                    var newTaxForCost = storeTaxEnabled && storeTaxRate > 0d
                        ? (storeTaxIncluded ? newPreNetForCost - newPreNetForCost / (1d + storeTaxRate / 100d) : newPreNetForCost * storeTaxRate / 100d)
                        : Math.Max(0d, taxInput);
                    var oldCostMap = PurchaseCostByProduct(oldInvoice["items"] as JArray, N(oldInvoice, "subtotal"),
                        N(oldInvoice, "discount"), N(oldInvoice, "tax"), MoneyMath.B(oldInvoice, "taxIncluded"));
                    var newCostMap = PurchaseCostByProduct(resolvedItems, subtotal, discount, newTaxForCost, storeTaxIncluded);
                    foreach (var productKey in oldCostMap.Keys.Union(newCostMap.Keys))
                    {
                        double oldValue, newValue;
                        oldCostMap.TryGetValue(productKey, out oldValue);
                        newCostMap.TryGetValue(productKey, out newValue);
                        if (Math.Abs(oldValue - newValue) > 0.005d) changedProductIds.Add(productKey);
                    }
                }
                if (changedProductIds.Count > 0)
                    EnsureNoLaterActivity(oldInvoice, invoices, movements, changedProductIds, stockAdjustments);
                ReverseOldInvoice(oldInvoice, workingProducts, touchedProducts, warehouseId, store, invoices, movements);
            }
            var byId = workingProductsById;
            var stockRequirements = AggregateStockRequirements(resolvedItems, byId);
            if (isFloatingQuickSaleAppend)
            {
                var previousRequirements = AggregateStockRequirements(oldInvoice["items"] as JArray ?? new JArray(), byId);
                foreach (var key in stockRequirements.Keys.ToList())
                {
                    double previous; previousRequirements.TryGetValue(key, out previous);
                    var incremental = stockRequirements[key] - previous;
                    if (incremental < -Epsilon) throw new InvalidOperationException("لا يمكن تقليل كميات الفاتورة الموحدة من نافذة البيع السريع؛ استخدم محرر الفاتورة بعد التحقق من الحركات.");
                    if (incremental <= Epsilon) stockRequirements.Remove(key);
                    else stockRequirements[key] = incremental;
                }
            }
            if (kind == "sale" && !MoneyMath.B(store, "allowNegativeStock"))
            {
                foreach (var req in stockRequirements)
                {
                    JObject p; if (!byId.TryGetValue(req.Key, out p)) throw new InvalidOperationException("تعذر إيجاد مكون مخزني: " + req.Key);
                    var available = WarehouseQty(p, warehouseId);
                    if (available + Epsilon < req.Value) throw new InvalidOperationException("المخزون غير كافٍ للصنف " + S(p, "name", req.Key) + ": المطلوب " + req.Value.ToString("N3", System.Globalization.CultureInfo.InvariantCulture) + " والمتوفر " + available.ToString("N3", System.Globalization.CultureInfo.InvariantCulture) + ".");
                }
            }

            var preNet = Math.Max(0, subtotal - discount);
            var taxEnabled = MoneyMath.B(store, "taxEnabled");
            var taxRate = Math.Max(0d, Math.Min(100d, N(store, "taxRate")));
            var taxIncluded = taxEnabled && MoneyMath.B(store, "taxIncluded");
            var calculatedTax = taxEnabled && taxRate > 0d
                ? (taxIncluded ? preNet - (preNet / (1d + taxRate / 100d)) : preNet * taxRate / 100d)
                : 0d;
            var tax = (double)MoneyMath.Round(Math.Max(0d, calculatedTax));
            var total = taxIncluded ? preNet : preNet + tax;
            total = Math.Max(0d, (double)MoneyMath.Round(total));
            var preservedPaymentTxId = S(oldInvoice, "paymentTxId", "");
            if (preservedPaymentTxId.Length > 0 && !String.Equals(preservedPaymentTxId, S(oldInvoice, "txId", ""), StringComparison.Ordinal))
            {
                var paymentTx = transactions.FirstOrDefault(tx => String.Equals(S(tx, "id", ""), preservedPaymentTxId, StringComparison.Ordinal) && !MoneyMath.B(tx, "isDeleted"));
                if (paymentTx == null) throw new InvalidOperationException("سند السداد المستقل المرتبط بالفاتورة غير موجود؛ لم يتم تعديلها.");
                if (!String.Equals(S(oldInvoice, "partyId", ""), partyId, StringComparison.Ordinal) ||
                    !String.Equals(S(oldInvoice, "paymentMethod", ""), paymentMethod, StringComparison.Ordinal))
                    throw new InvalidOperationException("لا يمكن تغيير الطرف أو طريقة السداد مع وجود سند مستقل مرتبط بالفاتورة.");
                var linkedAmount = Math.Abs(N(paymentTx, "amount"));
                if (linkedAmount <= Epsilon)
                    linkedAmount = (paymentTx["lines"] as JArray ?? new JArray()).OfType<JObject>().Sum(line => Math.Max(N(line, "debit"), N(line, "credit")));
                if (total + 0.005d < linkedAmount)
                    throw new InvalidOperationException("إجمالي الفاتورة الجديد أقل من قيمة سند السداد المرتبط بها؛ سوِّ السند أولاً.");
            }
            var paid = paymentMethod == "cash" ? total : paymentMethod == "credit" ? 0 : Math.Max(0, Math.Min(total, paidInput));
            paid = (double)MoneyMath.Round(paid); var remaining = Math.Max(0d, (double)MoneyMath.Round((total - paid)));
            if (kind == "sale" && partyId == "ACC-CUST-CASH" && remaining > Epsilon)
                throw new InvalidOperationException("لا يجوز تسجيل بيع آجل أو جزئي على حساب العميل النقدي العام؛ اختر عميلاً مسجلاً أو أكمل السداد نقداً.");
            var netRevenueExTax = Math.Max(0d, (double)MoneyMath.Round((taxIncluded ? preNet - tax : preNet)));
            var totalCost = kind == "sale" || kind == "sale_return"
                ? (double)MoneyMath.Round(resolvedItems.OfType<JObject>().Sum(x => N(x, "cost") * N(x, "qty")))
                : netRevenueExTax;
            var grossProfit = kind == "sale" ? netRevenueExTax - totalCost : kind == "sale_return" ? -(netRevenueExTax - totalCost) : 0;

            var nowTime = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            var invoiceId = String.IsNullOrWhiteSpace(editInvoiceId)
                ? ("INV-" + now.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8))
                : editInvoiceId.Trim();
            var invoicePrefix = InvoicePrefix(store, kind);
            var nextNum = GetNextAvailableInvoiceNumber(invoices, store);
            var requestedNumber = S(draft, "number", "").Trim();
            var number = requestedNumber.Length == 0 ? S(oldInvoice, "number", "") : requestedNumber;
            if (number.Length == 0) number = invoicePrefix + nextNum.ToString(CultureInfo.InvariantCulture);

            var duplicateNumber = invoices.Any(i => S(i, "number", "").Trim().Equals(number, StringComparison.OrdinalIgnoreCase) &&
                S(i, "id", "") != invoiceId && !MoneyMath.B(i, "isDeleted"));
            // A stale local/cloud counter used to stop a new sale with "invoice number already used".
            // Mirror Android: advance an automatically-shaped number to the next free slot, but keep
            // rejecting a duplicate custom paper number so we never silently rewrite user-entered IDs.
            if (duplicateNumber && oldInvoice == null && IsAutomaticInvoiceNumber(number, invoicePrefix))
            {
                number = ResolveUniqueInvoiceNumber(invoices, invoicePrefix, nextNum, invoiceId);
                duplicateNumber = invoices.Any(i => S(i, "number", "").Trim().Equals(number, StringComparison.OrdinalIgnoreCase) &&
                    S(i, "id", "") != invoiceId && !MoneyMath.B(i, "isDeleted"));
            }
            if (duplicateNumber)
                throw new InvalidOperationException("رقم الفاتورة مستخدم بالفعل: " + number + ". أدخل رقماً آخر أو أعد المزامنة ثم حاول مجدداً.");

            var savedNumberValue = IsAutomaticInvoiceNumber(number, invoicePrefix) ? InvoiceNumberValue(number) : (int?)null;
            var highestExistingNumberValue = HighestSequentialInvoiceNumber(invoices);
            var safeStoredNext = SanitizeInvoiceNumber(N(store, "nextInvoiceNum", 1001d));
            var nextFromExisting = highestExistingNumberValue.HasValue ? NextInvoiceValue(highestExistingNumberValue) : 1;
            int nextAfterSave;
            if (isFloatingQuickSaleAppend && oldInvoice != null)
            {
                nextAfterSave = Math.Max(safeStoredNext, nextFromExisting);
            }
            else if (oldInvoice != null)
            {
                // Editing an existing invoice never consumes a new number.
                nextAfterSave = Math.Max(safeStoredNext, nextFromExisting);
            }
            else if (savedNumberValue.HasValue)
            {
                if (savedNumberValue.Value == nextNum)
                    nextAfterSave = NextInvoiceValue(nextNum);
                else if ((long)savedNumberValue.Value <= (long)nextNum + 100L)
                    nextAfterSave = Math.Max(NextInvoiceValue(nextNum), NextInvoiceValue(savedNumberValue));
                else
                    nextAfterSave = safeStoredNext;
            }
            else
            {
                // Manual supplier/customer paper numbers do not consume the automatic counter.
                nextAfterSave = Math.Max(safeStoredNext, nextFromExisting);
            }
            nextAfterSave = Math.Max(1, Math.Min(MaxSafeInvoiceNumber, nextAfterSave));

            var invoiceTxId = (kind == "sale_return" ? "TX-RET-" : "TX-INV-") + invoiceId;
            var invoice = new JObject {
                ["id"] = invoiceId, ["number"] = number, ["kind"] = kind,
                ["partyName"] = S(party, "name", ""),
                ["createdAt"] = oldInvoice == null ? now : N(oldInvoice, "createdAt", N(oldInvoice, "updatedAt", now)),
                ["createdBy"] = oldInvoice == null ? (userName ?? "") : S(oldInvoice, "createdBy", userName ?? ""),
                ["isWholesaleSaleV31"] = MoneyMath.B(draft, "isWholesaleSaleV31"),
                ["isProgrammingAndPrintingDailyInvoiceV31"] = false,
                ["date"] = date, ["time"] = S(oldInvoice, "time", nowTime), ["partyId"] = partyId,
                ["paymentMethod"] = paymentMethod, ["receiveAccountId"] = cashId, ["warehouseId"] = warehouseId,
                ["items"] = resolvedItems, ["subtotal"] = subtotal, ["discount"] = discount, ["tax"] = tax,
                ["taxIncluded"] = taxIncluded, ["total"] = total, ["paidAmount"] = paid,
                ["remainingAmount"] = remaining, ["totalCost"] = totalCost, ["grossProfit"] = grossProfit,
                ["txId"] = invoiceTxId, ["paymentTxId"] = oldInvoice == null || oldInvoice["paymentTxId"] == null ? (JToken)JValue.CreateNull() : oldInvoice["paymentTxId"].DeepClone(), ["status"] = "active",
                ["returnedQuantities"] = oldInvoice?["returnedQuantities"] == null ? new JObject() : oldInvoice["returnedQuantities"].DeepClone(),
                ["isArchived"] = false, ["isDeleted"] = false, ["annualClosingId"] = JValue.CreateNull(),
                ["closedFiscalYear"] = JValue.CreateNull(), ["notes"] = S(draft, "notes", ""), ["updatedAt"] = now
            };

            var journal = BuildJournal(kind, number, partyId, cashId, paid, remaining, netRevenueExTax, tax, totalCost);
            var journalArray = new JArray(journal);
            if (!DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(journalArray))
                throw new InvalidOperationException("فشل توازن القيد المزدوج؛ ألغيت العملية ولم تُحفظ أي بيانات.");
            var transaction = new JObject {
                ["id"] = invoiceTxId, ["date"] = date, ["time"] = S(invoice, "time", nowTime), ["timestamp"] = now,
                ["type"] = kind == "sale" ? "sale_invoice" : kind == "sale_return" ? "sale_return" : "purchase_invoice",
                ["typeLabel"] = kind == "sale" ? (MoneyMath.B(draft, "isWholesaleSaleV31") ? "فاتورة مبيعات جملة" : "فاتورة مبيعات") : kind == "sale_return" ? "فاتورة مرتجع مبيعات" : "فاتورة مشتريات",
                ["fromAccountId"] = kind == "sale" ? "ACC-REV-SALES" : kind == "sale_return" ? "ACC-REV-RET" : partyId,
                ["toAccountId"] = paymentMethod == "cash" ? cashId : partyId, ["partyId"] = partyId,
                ["counterAccountId"] = JValue.CreateNull(), ["amount"] = total,
                ["description"] = (kind == "sale" ? "فاتورة بيع" : kind == "sale_return" ? "فاتورة مرتجع مبيعات" : "فاتورة شراء") + " #" + number,
                ["user"] = userName ?? "", ["createdByUid"] = "", ["docRef"] = number, ["invoiceId"] = invoiceId,
                ["dailyClosingId"] = JValue.CreateNull(), ["djEntryId"] = JValue.CreateNull(), ["lahuAlayhMode"] = JValue.CreateNull(),
                ["supplierCashLahuAlayhV39"] = false, ["syncStatus"] = "pending", ["lines"] = journalArray,
                ["isArchived"] = false, ["isDeleted"] = false, ["archivedEntityType"] = JValue.CreateNull(),
                ["archivedByAccountIds"] = new JArray(), ["annualClosingId"] = JValue.CreateNull(),
                ["closedFiscalYear"] = JValue.CreateNull(), ["updatedAt"] = now
            };

            var purchaseValues = kind == "purchase"
                ? AllocatePurchaseCostValues(resolvedItems, stockRequirements.Keys, netRevenueExTax, subtotal)
                : new Dictionary<string, double>(StringComparer.Ordinal);
            var newMovements = new List<JObject>();
            foreach (var pair in stockRequirements)
            {
                var product = byId[pair.Key]; var qty = pair.Value;
                var priorUnitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, store, 0d);
                var delta = kind == "sale" ? -qty : qty;
                var qtyMap = (product["warehouseQty"] as JObject); if (qtyMap == null || !qtyMap.HasValues) qtyMap = new JObject { ["WH-MAIN"] = N(product, "currentQty") };
                var currentWarehouseQty = N(qtyMap, warehouseId); var nextWarehouseQty = currentWarehouseQty + delta;
                if (!MoneyMath.B(store, "allowNegativeStock") && nextWarehouseQty < -Epsilon)
                    throw new InvalidOperationException("سيصبح المخزون سالباً للصنف " + S(product, "name", pair.Key) + ".");
                qtyMap[warehouseId] = (double)MoneyMath.Round(nextWarehouseQty, 6);
                var newQty = qtyMap.Properties().Sum(x => MoneyMath.Safe(x.Value));
                double valueDelta = 0;
                if (kind == "purchase")
                {
                    double pv;
                    purchaseValues.TryGetValue(pair.Key, out pv);
                    valueDelta = pv;
                }
                else if (kind == "sale_return") valueDelta = ComponentReturnCost(resolvedItems, pair.Key);
                double? avg = ((kind == "purchase" || kind == "sale_return") && qty > Epsilon) || valueDelta > Epsilon ? WeightedAverageInventoryEngine.RecalculateAverageCost(N(product, "currentQty"), N(product, "avgCost"), qty, valueDelta, MoneyMath.B(store, "allowNegativeStock")) : (double?)N(product, "avgCost");
                if (avg == null) throw new InvalidOperationException("تعذر إعادة حساب متوسط التكلفة للصنف " + S(product, "name", pair.Key) + ".");
                product["warehouseQty"] = qtyMap; product["currentQty"] = (double)MoneyMath.Round(newQty, 6); product["avgCost"] = avg.Value;
                if (kind == "purchase")
                {
                    var boughtQty = resolvedItems.OfType<JObject>().Where(x => S(x, "productId", "") == pair.Key).Sum(x => N(x, "qty"));
                    double boughtValue;
                    purchaseValues.TryGetValue(pair.Key, out boughtValue);
                    if (boughtQty > Epsilon && boughtValue > Epsilon) { product["lastPurchasePrice"] = boughtValue / boughtQty; product["purchasePrice"] = boughtValue / boughtQty; }
                }
                product["updatedAt"] = now; touchedProducts[pair.Key] = product;
                var movementUnitCost = kind == "purchase" ? (qty > Epsilon ? valueDelta / qty : priorUnitCost) :
                    kind == "sale_return" ? (qty > Epsilon ? valueDelta / qty : priorUnitCost) : priorUnitCost;
                if (!Finite(movementUnitCost) || movementUnitCost < 0d) movementUnitCost = priorUnitCost;
                newMovements.Add(new JObject {
                    ["id"] = (kind == "sale_return" ? "MOV-RET-" : "MOV-INV-") + invoiceId + "-" + pair.Key + "-" + now + "-" + Guid.NewGuid().ToString("N").Substring(0, 6),
                    ["date"] = date, ["time"] = S(invoice, "time", nowTime), ["productId"] = pair.Key,
                    ["type"] = kind == "sale" ? "sale_out" : kind == "purchase" ? "purchase_in" : "return_in",
                    ["qtyChange"] = delta, ["balanceAfter"] = newQty, ["unitCost"] = movementUnitCost, ["warehouseId"] = warehouseId,
                    ["docRef"] = number, ["notes"] = kind == "sale" ? "بيع #" + number : kind == "purchase" ? "شراء #" + number : "مرتجع مبيعات #" + number,
                    ["isArchived"] = false, ["isDeleted"] = false, ["updatedAt"] = now
                });
            }

            var mutations = new List<LocalMutation>();
            if (oldInvoice != null && !isFloatingQuickSaleAppend)
            {
                foreach (var oldMovement in movements.Where(m => !MoneyMath.B(m, "isDeleted") && (S(m, "id", "").StartsWith("MOV-INV-" + invoiceId + "-", StringComparison.Ordinal) || S(m, "id", "").StartsWith("MOV-RET-" + invoiceId + "-", StringComparison.Ordinal))))
                {
                    var deletedMovement = (JObject)oldMovement.DeepClone();
                    deletedMovement["isDeleted"] = true; deletedMovement["updatedAt"] = now;
                    mutations.Add(LocalMutation.Upsert("stockMovements", S(oldMovement, "id", ""), deletedMovement));
                }
            }
            foreach (var p in touchedProducts.Values) mutations.Add(LocalMutation.Upsert("products", S(p, "id", ""), p));
            foreach (var movement in newMovements) mutations.Add(LocalMutation.Upsert("stockMovements", S(movement, "id", ""), movement));
            mutations.Add(LocalMutation.Upsert("invoices", invoiceId, invoice));
            mutations.Add(LocalMutation.Upsert("transactions", invoiceTxId, transaction));
            if (oldInvoice != null && !isFloatingQuickSaleAppend)
            {
                var previousType = S(oldInvoice, "kind", "") == "purchase" ? "purchase_invoice" :
                    S(oldInvoice, "kind", "") == "sale_return" ? "sale_return" : "sale_invoice";
                var storedOldTxId = S(oldInvoice, "txId", "");
                var oldLinkedTransaction = transactions.FirstOrDefault(tx => !MoneyMath.B(tx, "isDeleted") &&
                    String.Equals(S(tx, "id", ""), storedOldTxId, StringComparison.Ordinal));
                if (oldLinkedTransaction == null)
                    oldLinkedTransaction = transactions.FirstOrDefault(tx => !MoneyMath.B(tx, "isDeleted") &&
                        String.Equals(S(tx, "invoiceId", ""), invoiceId, StringComparison.Ordinal) &&
                        String.Equals(S(tx, "type", ""), previousType, StringComparison.Ordinal));
                var oldLinkedId = S(oldLinkedTransaction, "id", "");
                if (oldLinkedId.Length > 0 && !String.Equals(oldLinkedId, invoiceTxId, StringComparison.Ordinal) &&
                    !String.Equals(oldLinkedId, preservedPaymentTxId, StringComparison.Ordinal))
                    mutations.Add(LocalMutation.Delete("transactions", oldLinkedId));
            }
            if (!(isFloatingQuickSaleAppend && oldInvoice != null))
            {
                if (isOwner)
                    mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["nextInvoiceNum"] = nextAfterSave, ["storeUpdatedAt"] = now }));
                else
                    mutations.Add(LocalMutation.PatchLocalOnly("store", "__root__", new JObject { ["nextInvoiceNum"] = nextAfterSave }));
            }
            return new InvoicePostingResult { Invoice = invoice, Transaction = transaction, Mutations = mutations, TouchedProducts = touchedProducts.Values.ToList() };
        }

        private static Dictionary<string, double> AllocatePurchaseCostValues(JArray items, IEnumerable<string> productIds, double netValue, double subtotal)
        {
            var result = new Dictionary<string, double>(StringComparer.Ordinal);
            var keys = (productIds ?? Enumerable.Empty<string>()).Where(x => !String.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
            if (keys.Count == 0) return result;
            var ratio = subtotal > Epsilon ? netValue / subtotal : 1d;
            var allocated = 0d;
            for (var index = 0; index < keys.Count; index++)
            {
                var key = keys[index];
                double value;
                if (index == keys.Count - 1 && subtotal > Epsilon)
                    value = Math.Max(0d, (double)MoneyMath.Round((netValue - allocated)));
                else
                {
                    value = (double)MoneyMath.Round((items ?? new JArray()).OfType<JObject>()
                        .Where(x => String.Equals(S(x, "productId", ""), key, StringComparison.Ordinal))
                        .Sum(x => N(x, "total") * ratio));
                    allocated += value;
                }
                result[key] = value;
            }
            return result;
        }

        public static IList<LocalMutation> BuildDelete(JObject invoice, IList<JObject> products, IList<JObject> movements, IList<JObject> invoices, IList<JObject> transactions, JObject store, IList<JObject> stockAdjustments = null)
        {
            if (invoice == null) throw new ArgumentNullException("invoice");
            if (MoneyMath.B(invoice, "isDeleted")) throw new InvalidOperationException("الفاتورة محذوفة مسبقاً؛ لن يتم عكس المخزون أو القيود مرة ثانية.");
            if (MoneyMath.B(invoice, "isArchived")) throw new InvalidOperationException("لا يمكن حذف فاتورة مؤرشفة.");
            if (MoneyMath.B(invoice, "isProgrammingAndPrintingDailyInvoiceV31") || S(invoice, "id", "").StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal))
                throw new InvalidOperationException("فاتورة البرمجة والطباعة اليومية محمية؛ احذف أو عدّل سجلات الخدمة والطباعة المصدرية بدلاً منها.");
            if (HasPositiveValues(invoice["returnedQuantities"])) throw new InvalidOperationException("لا يمكن حذف فاتورة لها مرتجعات مسجلة.");
            var kind = S(invoice, "kind", "");
            if (kind != "sale" && kind != "purchase" && kind != "sale_return") throw new InvalidOperationException("نوع الفاتورة غير مدعوم للحذف.");
            // Deleting an old stock document after later activity would rewrite historical average-cost layers.
            // Refuse rather than silently produce a different inventory valuation.
            EnsureNoLaterActivity(invoice, invoices ?? new List<JObject>(), movements ?? new List<JObject>(), null, stockAdjustments ?? new List<JObject>());
            var invoiceId = S(invoice, "id", ""); var warehouseId = S(invoice, "warehouseId", "WH-MAIN");
            var byId = (products ?? new List<JObject>())
                .Where(p => p != null && !String.IsNullOrWhiteSpace(S(p, "id", "")))
                .GroupBy(p => S(p, "id", ""), StringComparer.Ordinal)
                // products is a detached workspace snapshot; mutations are returned as JSON patches,
                // so cloning every catalogue row here needlessly doubles peak x86 memory.
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var itemArray = invoice["items"] as JArray ?? new JArray(); var req = AggregateStockRequirements(itemArray, byId);
            var purchaseValues = kind == "purchase"
                ? AllocatePurchaseCostValues(itemArray, req.Keys, Math.Max(0d, N(invoice, "subtotal") - N(invoice, "discount") - (MoneyMath.B(invoice, "taxIncluded") ? N(invoice, "tax") : 0d)), N(invoice, "subtotal"))
                : new Dictionary<string, double>(StringComparer.Ordinal);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); var mutations = new List<LocalMutation>();
            foreach (var pair in req)
            {
                JObject p; if (!byId.TryGetValue(pair.Key, out p)) throw new InvalidOperationException("تعذر عكس المخزون لأن الصنف غير موجود: " + pair.Key);
                var delta = kind == "sale" ? pair.Value : -pair.Value;
                var map = (p["warehouseQty"] as JObject); if (map == null || !map.HasValues) map = new JObject { ["WH-MAIN"] = N(p, "currentQty") };
                var next = N(map, warehouseId) + delta;
                if (!MoneyMath.B(store, "allowNegativeStock") && next < -Epsilon) throw new InvalidOperationException("لا يمكن حذف فاتورة الشراء لأن الكمية صُرفت لاحقاً من المخزون.");
                map[warehouseId] = next; p["warehouseQty"] = map; p["currentQty"] = map.Properties().Sum(x => MoneyMath.Safe(x.Value)); p["updatedAt"] = now;
                if (kind == "purchase")
                {
                    double value;
                    if (!purchaseValues.TryGetValue(pair.Key, out value)) value = 0d;
                    var avg = WeightedAverageInventoryEngine.RecalculateAverageCost(N(p, "currentQty") - delta, N(p, "avgCost"), delta, -value, MoneyMath.B(store, "allowNegativeStock"));
                    if (avg == null) throw new InvalidOperationException("تعذر إعادة حساب متوسط التكلفة عند حذف الفاتورة."); p["avgCost"] = avg.Value;
                }
                else if (kind == "sale_return")
                {
                    var value = ComponentReturnCost(itemArray, pair.Key);
                    var avg = WeightedAverageInventoryEngine.RecalculateAverageCost(N(p, "currentQty") - delta, N(p, "avgCost"), delta, -value, MoneyMath.B(store, "allowNegativeStock"));
                    if (avg == null) throw new InvalidOperationException("تعذر عكس متوسط تكلفة المرتجع عند حذف الفاتورة."); p["avgCost"] = avg.Value;
                }
                mutations.Add(LocalMutation.Upsert("products", pair.Key, p));
            }
            var oldTxIds = new HashSet<string>(StringComparer.Ordinal);
            var oldTxId = S(invoice, "txId", "");
            if (oldTxId.Length > 0) oldTxIds.Add(oldTxId);
            var oldPayTxId = S(invoice, "paymentTxId", "");
            if (oldPayTxId.Length > 0) oldTxIds.Add(oldPayTxId);
            // Keep the invoice, journal and movement tombstones explicit. This preserves historical references
            // and lets every connected device discard the same documents without destroying audit history.
            foreach (var oldTransaction in (transactions ?? new List<JObject>()).Where(x => !MoneyMath.B(x, "isDeleted") &&
                (oldTxIds.Contains(S(x, "id", "")) || (invoiceId.Length > 0 && String.Equals(S(x, "invoiceId", ""), invoiceId, StringComparison.Ordinal)))))
            {
                var tid = S(oldTransaction, "id", "");
                if (tid.Length == 0) continue;
                var deletedTransaction = (JObject)oldTransaction.DeepClone();
                deletedTransaction["isDeleted"] = true; deletedTransaction["updatedAt"] = now;
                mutations.Add(LocalMutation.Upsert("transactions", tid, deletedTransaction));
            }
            foreach (var m in (movements ?? new List<JObject>()).Where(x => !MoneyMath.B(x, "isDeleted") && (S(x, "id", "").StartsWith("MOV-INV-" + invoiceId + "-", StringComparison.Ordinal) || S(x, "id", "").StartsWith("MOV-RET-" + invoiceId + "-", StringComparison.Ordinal))))
            {
                var deletedMovement = (JObject)m.DeepClone(); deletedMovement["isDeleted"] = true; deletedMovement["updatedAt"] = now;
                mutations.Add(LocalMutation.Upsert("stockMovements", S(m, "id", ""), deletedMovement));
            }
            var deletedInvoice = (JObject)invoice.DeepClone(); deletedInvoice["isDeleted"] = true; deletedInvoice["updatedAt"] = now;
            mutations.Add(LocalMutation.Upsert("invoices", invoiceId, deletedInvoice));
            return mutations;
        }

        private static void ReverseOldInvoice(JObject oldInvoice, IList<JObject> products, IDictionary<string, JObject> touched,
            string newWarehouseId, JObject store, IList<JObject> invoices, IList<JObject> movements)
        {
            var oldKind = S(oldInvoice, "kind", ""); var oldWarehouse = S(oldInvoice, "warehouseId", "WH-MAIN");
            var items = oldInvoice["items"] as JArray ?? new JArray();
            var byId = (products ?? Enumerable.Empty<JObject>())
                .Where(p => p != null && !String.IsNullOrWhiteSpace(S(p, "id", "")))
                .GroupBy(p => S(p, "id", ""), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var req = AggregateStockRequirements(items, byId);
            var purchaseValues = oldKind == "purchase"
                ? AllocatePurchaseCostValues(items, req.Keys, Math.Max(0d, N(oldInvoice, "subtotal") - N(oldInvoice, "discount") - (MoneyMath.B(oldInvoice, "taxIncluded") ? N(oldInvoice, "tax") : 0d)), N(oldInvoice, "subtotal"))
                : new Dictionary<string, double>(StringComparer.Ordinal);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var pair in req)
            {
                JObject p; if (!byId.TryGetValue(pair.Key, out p)) throw new InvalidOperationException("تعذر تعديل الفاتورة؛ أحد الأصناف المرتبطة بها غير موجود.");
                var delta = oldKind == "sale" ? pair.Value : -pair.Value;
                var map = (p["warehouseQty"] as JObject); if (map == null || !map.HasValues) map = new JObject { ["WH-MAIN"] = N(p, "currentQty") };
                var next = N(map, oldWarehouse) + delta;
                if (!MoneyMath.B(store, "allowNegativeStock") && next < -Epsilon) throw new InvalidOperationException("تعذر عكس حركة المخزون للفواتير القديمة؛ الرصيد الحالي لا يسمح.");
                map[oldWarehouse] = next; p["warehouseQty"] = map; p["currentQty"] = map.Properties().Sum(x => MoneyMath.Safe(x.Value));
                if (oldKind == "purchase")
                {
                    double value;
                    if (!purchaseValues.TryGetValue(pair.Key, out value)) value = 0d;
                    var avg = WeightedAverageInventoryEngine.RecalculateAverageCost(N(p, "currentQty") - delta, N(p, "avgCost"), delta, -value, MoneyMath.B(store, "allowNegativeStock"));
                    if (avg == null) throw new InvalidOperationException("تعذر عكس متوسط تكلفة فاتورة الشراء القديمة."); p["avgCost"] = avg.Value;
                }
                else if (oldKind == "sale_return")
                {
                    var value = ComponentReturnCost(items, pair.Key);
                    var avg = WeightedAverageInventoryEngine.RecalculateAverageCost(N(p, "currentQty") - delta, N(p, "avgCost"), delta, -value, MoneyMath.B(store, "allowNegativeStock"));
                    if (avg == null) throw new InvalidOperationException("تعذر عكس متوسط تكلفة مرتجع البيع القديم."); p["avgCost"] = avg.Value;
                }
                p["updatedAt"] = now; touched[pair.Key] = p;
            }
        }

        private static void EnsureNoLaterActivity(JObject oldInvoice, IList<JObject> invoices, IList<JObject> movements, ISet<string> restrictedProductIds = null, IList<JObject> stockAdjustments = null)
        {
            var oldDate = ServiceDailyInvoiceEngine.NormalizeDate(S(oldInvoice, "date", ""));
            var oldTime = S(oldInvoice, "time", "");
            var oldStamp = ExtractTimestamp(oldInvoice);
            var oldId = S(oldInvoice, "id", "");
            var itemIds = new HashSet<string>(StringComparer.Ordinal);
            if (restrictedProductIds != null)
            {
                foreach (var rid in restrictedProductIds)
                    if (!String.IsNullOrWhiteSpace(rid)) itemIds.Add(rid);
                if (itemIds.Count == 0) return;
            }
            else
            {
            foreach (var invItem in (oldInvoice["items"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var pid = S(invItem, "productId", "");
                if (pid.Length > 0) itemIds.Add(pid);
                var comps = invItem["compositeComponents"] as JArray;
                if (comps != null)
                {
                    foreach (var comp in comps.OfType<JObject>())
                    {
                        var cid = S(comp, "productId", "");
                        if (cid.Length > 0) itemIds.Add(cid);
                    }
                }
            }
            }
            bool later(JObject x)
            {
                var d = ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date", ""));
                var dc = String.CompareOrdinal(d, oldDate);
                if (dc != 0) return dc > 0;
                var candidateTime = S(x, "time", "");
                if (!String.IsNullOrWhiteSpace(oldTime) && !String.IsNullOrWhiteSpace(candidateTime))
                {
                    var tc = String.CompareOrdinal(candidateTime, oldTime);
                    if (tc != 0) return tc > 0;
                }
                var xStamp = ExtractTimestamp(x);
                return oldStamp > 0d && xStamp > oldStamp;
            }
            if ((invoices ?? new List<JObject>()).Any(x => S(x, "id", "") != oldId && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && later(x) && (x["items"] as JArray ?? new JArray()).OfType<JObject>().Any(i => itemIds.Contains(S(i, "productId", "")) || (i["compositeComponents"] as JArray ?? new JArray()).OfType<JObject>().Any(c => itemIds.Contains(S(c, "productId", ""))))))
                throw new InvalidOperationException("لا يمكن تعديل فاتورة قديمة بعد حركات فواتير لاحقة على الأصناف نفسها.");
            var invPrefix = "MOV-INV-" + oldId + "-";
            var retPrefix = "MOV-RET-" + oldId + "-";
            if ((movements ?? new List<JObject>()).Any(x => !MoneyMath.B(x, "isDeleted") && !S(x, "id", "").StartsWith(invPrefix, StringComparison.Ordinal) && !S(x, "id", "").StartsWith(retPrefix, StringComparison.Ordinal) && later(x) && itemIds.Contains(S(x, "productId", ""))))
                throw new InvalidOperationException("لا يمكن تعديل فاتورة قديمة بعد حركة مخزنية لاحقة على أحد أصنافها.");
            if ((stockAdjustments ?? new List<JObject>()).Any(x => !MoneyMath.B(x, "isDeleted") && later(x) && itemIds.Contains(S(x, "productId", ""))))
                throw new InvalidOperationException("لا يمكن تعديل أو حذف فاتورة قديمة بعد تسوية جرد لاحقة على أحد أصنافها.");
        }

        private const int MaxSafeInvoiceNumber = 999999999;

        public static string SuggestNextInvoiceNumber(IEnumerable<JObject> invoiceRows, JObject store, string kind)
        {
            var prefix = InvoicePrefix(store, kind);
            return prefix + GetNextAvailableInvoiceNumber(invoiceRows, store).ToString(CultureInfo.InvariantCulture);
        }

        private static string InvoicePrefix(JObject store, string kind)
        {
            if (String.Equals(kind, "purchase", StringComparison.OrdinalIgnoreCase)) return "PUR-";
            if (String.Equals(kind, "sale_return", StringComparison.OrdinalIgnoreCase)) return "RET-";
            var configured = S(store, "invoicePrefix", "INV-").Trim();
            return String.IsNullOrWhiteSpace(configured) ? "INV-" : configured;
        }

        private static bool IsAutomaticInvoiceNumber(string number, string prefix)
        {
            if (String.IsNullOrWhiteSpace(number) || String.IsNullOrWhiteSpace(prefix)) return false;
            return System.Text.RegularExpressions.Regex.IsMatch(number.Trim(), "^" + System.Text.RegularExpressions.Regex.Escape(prefix.Trim()) + "(\\d+)$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        }

        private static int SanitizeInvoiceNumber(double value)
        {
            if (Double.IsNaN(value) || Double.IsInfinity(value) || value < 1d || value > MaxSafeInvoiceNumber) return 1;
            return (int)Math.Truncate(value);
        }

        private static int NextInvoiceValue(int? value)
        {
            if (!value.HasValue || value.Value < 1 || value.Value > MaxSafeInvoiceNumber) return 1;
            return value.Value >= MaxSafeInvoiceNumber ? 1 : value.Value + 1;
        }

        private static int GetNextAvailableInvoiceNumber(IEnumerable<JObject> invoiceRows, JObject store)
        {
            var storedNext = SanitizeInvoiceNumber(N(store, "nextInvoiceNum", 1001d));
            var highest = HighestSequentialInvoiceNumber(invoiceRows);
            var nextFromExisting = highest.HasValue ? NextInvoiceValue(highest) : 1;
            return Math.Max(storedNext, nextFromExisting);
        }

        private static int? HighestSequentialInvoiceNumber(IEnumerable<JObject> invoiceRows)
        {
            var regex = new System.Text.RegularExpressions.Regex("^(?:INV|PUR|RET|POS|SALE)-(\\d+)$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            var values = (invoiceRows ?? Enumerable.Empty<JObject>())
                .Where(i => i != null && !MoneyMath.B(i, "isDeleted") && !MoneyMath.B(i, "isProgrammingAndPrintingDailyInvoiceV31") &&
                    !S(i, "id", "").StartsWith("INV-PRG-DAILY-", StringComparison.OrdinalIgnoreCase))
                .Select(i => regex.Match(S(i, "number", "").Trim()))
                .Where(m => m.Success)
                .Select(m => { int parsed; return Int32.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) && parsed >= 1 && parsed <= MaxSafeInvoiceNumber ? (int?)parsed : null; })
                .Where(v => v.HasValue).Select(v => v.Value).ToList();
            return values.Count == 0 ? (int?)null : values.Max();
        }

        private static string ResolveUniqueInvoiceNumber(IEnumerable<JObject> invoiceRows, string prefix, int startingNumber, string excludeInvoiceId)
        {
            var used = new HashSet<string>((invoiceRows ?? Enumerable.Empty<JObject>())
                .Where(i => i != null && !MoneyMath.B(i, "isDeleted") && S(i, "id", "") != excludeInvoiceId)
                .Select(i => S(i, "number", "").Trim()), StringComparer.OrdinalIgnoreCase);
            var candidateNumber = SanitizeInvoiceNumber(startingNumber);
            for (var attempt = 0; attempt < 10000; attempt++)
            {
                var candidate = prefix + candidateNumber.ToString(CultureInfo.InvariantCulture);
                if (!used.Contains(candidate)) return candidate;
                candidateNumber = NextInvoiceValue(candidateNumber);
            }
            var fallback = prefix + (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() % 1000000L).ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 4).ToUpperInvariant();
            while (used.Contains(fallback)) fallback = prefix + Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
            return fallback;
        }

        private static int? InvoiceNumberValue(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return null;
            var match = System.Text.RegularExpressions.Regex.Match(value.Trim(), @"(\d+)\s*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            int parsed;
            return match.Success && Int32.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) ? (int?)parsed : null;
        }

        private static Dictionary<string, double> PurchaseCostByProduct(JArray items, double subtotal, double discount, double tax, bool taxIncluded)
        {
            var result = new Dictionary<string, double>(StringComparer.Ordinal);
            var source = (items ?? new JArray()).OfType<JObject>().ToList();
            var lineTotal = source.Sum(x => Math.Max(0d, N(x, "total", N(x, "qty") * N(x, "price") - N(x, "discount"))));
            if (lineTotal <= Epsilon) return result;
            var netFactor = Math.Max(0d, (subtotal - Math.Max(0d, discount) - (taxIncluded ? Math.Max(0d, tax) : 0d)) / lineTotal);
            foreach (var item in source)
            {
                var id = S(item, "productId", "");
                if (id.Length == 0) continue;
                var value = Math.Max(0d, N(item, "total", N(item, "qty") * N(item, "price") - N(item, "discount"))) * netFactor;
                double prior; result.TryGetValue(id, out prior);
                result[id] = prior + value;
            }
            return result;
        }

        private static double ExtractTimestamp(JObject obj)
        {
            if (obj == null) return 0d;
            var value = N(obj, "createdAt", 0d);
            if (value > 0d) return value;
            value = N(obj, "timestamp", 0d);
            if (value > 0d) return value;
            var id = S(obj, "id", "");
            var digits = new System.Text.RegularExpressions.Regex(@"(?<!\d)(1\d{12,})(?!\d)").Match(id);
            long parsed;
            if (digits.Success && Int64.TryParse(digits.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)) return parsed;
            return N(obj, "updatedAt", 0d);
        }

        private static Dictionary<string, double> AggregateStockRequirements(JArray items, IDictionary<string, JObject> byId)
        {
            var result = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var item in (items ?? new JArray()).OfType<JObject>())
            {
                var id = S(item, "productId", ""); var qty = N(item, "qty");
                var comps = item["compositeComponents"] as JArray;
                JObject product; if ((comps == null || comps.Count == 0) && byId.TryGetValue(id, out product) && MoneyMath.B(product, "isComposite")) comps = product["compositeComponents"] as JArray;
                if (comps != null && comps.Count > 0)
                {
                    foreach (var c in comps.OfType<JObject>()) Add(result, S(c, "productId", ""), qty * N(c, "quantity"));
                }
                else Add(result, id, qty);
            }
            return result;
        }
        private static double ComponentReturnCost(JArray items, string productId)
        {
            double total = 0;
            foreach (var item in (items ?? new JArray()).OfType<JObject>())
            {
                var qty = N(item, "qty"); var comps = item["compositeComponents"] as JArray;
                if (comps == null || comps.Count == 0)
                {
                    if (S(item, "productId", "") == productId) total += N(item, "cost") * qty;
                }
                else
                {
                    var costs = item["compositeComponentCosts"] as JObject;
                    foreach (var c in comps.OfType<JObject>()) if (S(c, "productId", "") == productId) total += qty * N(c, "quantity") * N(costs, productId);
                }
            }
            return total;
        }
        private static List<JObject> BuildJournal(string kind, string number, string party, string cash, double paid, double remaining, double net, double tax, double cost)
        {
            var lines = new List<JObject>();
            Action<string, double, double, string> add = (id, debit, credit, memo) =>
            {
                var roundedDebit = MoneyMath.Round(debit);
                var roundedCredit = MoneyMath.Round(credit);
                if (roundedDebit > 0m || roundedCredit > 0m)
                    lines.Add(new JObject { ["accountId"] = id, ["debit"] = roundedDebit, ["credit"] = roundedCredit, ["memo"] = memo });
            };
            if (kind == "sale")
            {
                add(cash, paid, 0, "تحصيل فاتورة مبيعات #" + number); add(party, remaining, 0, "آجل فاتورة مبيعات #" + number);
                add("ACC-REV-SALES", 0, net, "صافي إيرادات مبيعات #" + number); add("ACC-LIAB-TAX", 0, tax, "ضريبة مبيعات مستحقة #" + number);
                add("ACC-COST-COGS", cost, 0, "تكلفة مبيعات #" + number); add("ACC-ASSET-INV", 0, cost, "صرف مخزون #" + number);
            }
            else if (kind == "sale_return")
            {
                add("ACC-REV-RET", net, 0, "مرتجع مبيعات #" + number); add("ACC-LIAB-TAX", tax, 0, "عكس ضريبة مرتجع مبيعات #" + number);
                add(cash, 0, paid, "رد قيمة مرتجع مبيعات #" + number); add(party, 0, remaining, "تسوية آجل مرتجع مبيعات #" + number);
                add("ACC-ASSET-INV", cost, 0, "إرجاع مخزون بالتكلفة #" + number); add("ACC-COST-COGS", 0, cost, "عكس تكلفة البضاعة المباعة #" + number);
            }
            else
            {
                add("ACC-ASSET-INV", cost, 0, "توريد مخزون مشتريات صافي #" + number); add("ACC-LIAB-TAX", tax, 0, "ضريبة مدخلات مشتريات #" + number);
                add(cash, 0, paid, "سداد نقدي مشتريات #" + number); add(party, 0, remaining, "استحقاق مورد فاتورة #" + number);
            }
            if (lines.Count == 0)
            {
                var zeroAccountId = String.IsNullOrWhiteSpace(party) ? cash : party;
                lines.Add(new JObject { ["accountId"] = zeroAccountId, ["debit"] = 0.01m, ["credit"] = 0.00m, ["memo"] = "تسوية فاتورة صفرية #" + number });
                lines.Add(new JObject { ["accountId"] = zeroAccountId, ["debit"] = 0.00m, ["credit"] = 0.01m, ["memo"] = "تسوية فاتورة صفرية #" + number });
            }
            return lines;
        }
        private static JObject FindByName(IDictionary<string, JObject> productsByName, string name, bool includeArchivedOrDeleted = false)
        {
            var key = NormalizeName(name);
            if (key.Length == 0 || productsByName == null) return null;
            JObject product;
            if (!productsByName.TryGetValue(key, out product) || product == null) return null;
            if (includeArchivedOrDeleted) return product;
            return !MoneyMath.B(product, "isDeleted") && !MoneyMath.B(product, "isArchived") ? product : null;
        }
        private static string NormalizeName(string x) { return String.Join(" ", (x ?? "").Trim().ToLowerInvariant().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)); }
        private static int ParseCode(JObject p) { var code = S(p, "code", ""); int n; var raw = code.StartsWith("PRD-") ? code.Substring(4) : code.StartsWith("P-") ? code.Substring(2) : ""; return Int32.TryParse(raw, out n) ? n : 100; }
        private static double WarehouseQty(JObject p, string warehouse) { var map = p["warehouseQty"] as JObject; if (map != null && map[warehouse] != null) return MoneyMath.Safe(map[warehouse]); return warehouse == "WH-MAIN" && (map == null || !map.HasValues) ? N(p, "currentQty") : 0; }
        private static void Add(IDictionary<string, double> d, string k, double v) { if (String.IsNullOrWhiteSpace(k)) return; double old; d.TryGetValue(k, out old); d[k] = old + v; }
        private static bool HasPositiveValues(JToken token) { if (token is JObject) return ((JObject)token).Properties().Any(p => MoneyMath.Safe(p.Value) > Epsilon); if (token is JArray) return ((JArray)token).Any(x => MoneyMath.Safe(x) > Epsilon); return false; }
        private static bool Finite(double x) { return !Double.IsNaN(x) && !Double.IsInfinity(x); }
        private static string S(JObject o, string key, string fallback) { return o == null || o[key] == null || o[key].Type == JTokenType.Null ? fallback : o[key].ToString(); }
        private static double N(JObject o, string key, double fallback = 0) { return o == null || o[key] == null || o[key].Type == JTokenType.Null ? fallback : MoneyMath.Safe(o[key]); }
    }

    public sealed class InvoicePostingResult
    {
        public JObject Invoice { get; set; }
        public JObject Transaction { get; set; }
        public IList<LocalMutation> Mutations { get; set; }
        public IList<JObject> TouchedProducts { get; set; }
    }
}
