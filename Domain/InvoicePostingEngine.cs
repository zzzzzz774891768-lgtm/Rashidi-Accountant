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
            IEnumerable<JObject> supplementalProducts)
        {
            if (draft == null) throw new ArgumentNullException("draft");
            store = store ?? new JObject();
            accounts = accounts ?? new List<JObject>(); products = products ?? new List<JObject>();
            warehouses = warehouses ?? new List<JObject>(); invoices = invoices ?? new List<JObject>();
            movements = movements ?? new List<JObject>();

            var kind = S(draft, "kind", "sale");
            if (kind != "sale" && kind != "purchase" && kind != "sale_return")
                throw new InvalidOperationException("نوع الفاتورة غير مدعوم في نسخة Android المرجعية الحالية. saveInvoice يقبل sale وpurchase وsale_return فقط؛ purchase_return غير مفعّل في المصدر.");
            var paymentMethod = S(draft, "paymentMethod", "cash");
            if (paymentMethod != "cash" && paymentMethod != "credit" && paymentMethod != "mixed")
                throw new InvalidOperationException("طريقة الدفع يجب أن تكون cash أو credit أو mixed.");

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var date = S(draft, "date", DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            DateTime parsedDate;
            if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedDate))
                throw new InvalidOperationException("التاريخ يجب أن يكون بصيغة yyyy-MM-dd.");

            var workingProducts = products.Where(p => p != null).Select(p => (JObject)p.DeepClone()).ToList();
            var touchedProducts = new Dictionary<string, JObject>(StringComparer.Ordinal);
            var supplemental = (supplementalProducts ?? Enumerable.Empty<JObject>()).Where(x => x != null).ToDictionary(x => S(x, "id", ""), x => (JObject)x.DeepClone(), StringComparer.Ordinal);
            var draftItems = draft["items"] as JArray;
            if (draftItems == null || draftItems.Count == 0) throw new InvalidOperationException("أضف صنفاً واحداً على الأقل.");
            var oldInvoice = String.IsNullOrWhiteSpace(editInvoiceId) ? null : invoices.FirstOrDefault(x => S(x, "id", "") == editInvoiceId && !MoneyMath.B(x, "isDeleted"));
            if (!String.IsNullOrWhiteSpace(editInvoiceId) && oldInvoice == null) throw new InvalidOperationException("الفاتورة المطلوب تعديلها غير موجودة أو محذوفة.");
            if (oldInvoice != null)
            {
                if (MoneyMath.B(oldInvoice, "isArchived")) throw new InvalidOperationException("لا يمكن تعديل فاتورة مؤرشفة.");
                if (S(oldInvoice, "kind", "") != kind) throw new InvalidOperationException("لا يمكن تغيير نوع الفاتورة عند تعديلها.");
                if (S(oldInvoice, "status", "active") == "partially_returned" || S(oldInvoice, "status", "active") == "returned" || HasPositiveValues(oldInvoice["returnedQuantities"]))
                    throw new InvalidOperationException("لا يمكن تعديل فاتورة لها مرتجعات مسجلة؛ استخدم عملية تصحيح مستقلة.");
                if (S(oldInvoice, "id", "").StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal))
                    throw new InvalidOperationException("لا يمكن تعديل فاتورة البرمجة والطباعة اليومية مباشرة؛ عدّل أمر الخدمة المرتبط بها.");
                EnsureNoLaterActivity(oldInvoice, invoices, movements);
            }

            var nextProductSeq = workingProducts.Select(p => ParseCode(p)).DefaultIfEmpty(100).Max() + 1;
            var resolvedItems = new JArray();
            foreach (var token in draftItems)
            {
                var item = token as JObject;
                if (item == null) throw new InvalidOperationException("أحد بنود الفاتورة غير صالح.");
                var productId = S(item, "productId", "");
                var product = workingProducts.FirstOrDefault(p => S(p, "id", "") == productId && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived"));
                if (kind == "purchase" && product == null)
                {
                    product = FindByName(workingProducts, S(item, "name", ""));
                    if (product == null)
                    {
                        var supplementalId = productId;
                        JObject supplied;
                        if (supplementalId.Length > 0 && supplemental.TryGetValue(supplementalId, out supplied)) product = supplied;
                        if (product == null)
                        {
                            var newName = S(item, "name", "").Trim();
                            if (newName.Length == 0) throw new InvalidOperationException("أدخل اسم الصنف الجديد في فاتورة الشراء.");
                            product = new JObject {
                                ["id"] = "PRD-" + now + "-" + resolvedItems.Count,
                                ["code"] = "P-" + nextProductSeq++, ["barcode"] = S(item, "barcode", ""),
                                ["name"] = newName, ["category"] = S(item, "category", "عام"), ["unit"] = S(item, "unit", "حبة"),
                                ["purchasePrice"] = N(item, "price"), ["salePrice"] = N(item, "salePrice"),
                                ["lastPurchasePrice"] = N(item, "price"), ["avgCost"] = N(item, "price"),
                                ["minStock"] = N(store, "defaultMinStock", 5), ["openingQty"] = 0, ["currentQty"] = 0,
                                ["warehouseQty"] = new JObject { ["WH-MAIN"] = 0 }, ["supplierId"] = "",
                                ["addedDate"] = DateTime.Today.ToString("yyyy-MM-dd"), ["description"] = "",
                                ["isArchived"] = false, ["isDeleted"] = false, ["isComposite"] = false,
                                ["compositeComponents"] = new JArray(), ["updatedAt"] = now
                            };
                        }
                        var suppliedName = S(product, "name", "");
                        if (FindByName(workingProducts, suppliedName) != null) throw new InvalidOperationException("يوجد صنف بالاسم نفسه؛ اختر الصنف الموجود بدلاً من إنشاء مكرر.");
                        workingProducts.Add(product);
                        touchedProducts[S(product, "id", "")] = product;
                    }
                }
                if (product == null) throw new InvalidOperationException("الصنف المحدد غير موجود أو مؤرشف: " + S(item, "name", productId));
                if (kind == "purchase" && MoneyMath.B(product, "isComposite")) throw new InvalidOperationException("لا يمكن شراء صنف مركب؛ اشترِ مكوناته الأساسية.");

                var qty = N(item, "qty"); var price = N(item, "price"); var lineDiscount = N(item, "discount");
                if (qty <= 0 || price < 0 || lineDiscount < 0 || lineDiscount > qty * price + Epsilon || !Finite(qty) || !Finite(price) || !Finite(lineDiscount))
                    throw new InvalidOperationException("تحقق من الكمية والسعر وخصم الصنف؛ القيم يجب أن تكون غير سالبة والكمية أكبر من صفر.");
                var itemCost = kind == "purchase" ? price : DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, store, N(item, "cost"));
                var snapshot = new JObject {
                    ["productId"] = S(product, "id", ""), ["name"] = S(product, "name", ""),
                    ["unit"] = S(item, "unit", S(product, "unit", "حبة")), ["qty"] = qty,
                    ["price"] = price, ["cost"] = itemCost, ["discount"] = lineDiscount,
                    ["total"] = MoneyMath.Round((decimal)(qty * price - lineDiscount)),
                    ["barcode"] = S(item, "barcode", S(product, "barcode", "")),
                    ["sourceRecordId"] = item["sourceRecordId"] == null ? JValue.CreateNull() : item["sourceRecordId"].DeepClone(),
                    ["sourceType"] = item["sourceType"] == null ? JValue.CreateNull() : item["sourceType"].DeepClone()
                };
                if (MoneyMath.B(product, "isComposite") && (kind == "sale" || kind == "sale_return"))
                {
                    var comps = product["compositeComponents"] as JArray ?? new JArray();
                    var error = CompositeProductEngine.ValidateComponents(comps, workingProducts, S(product, "id", ""));
                    if (error != null) throw new InvalidOperationException(error);
                    var captured = new JArray(); var componentCosts = new JObject(); double compositeUnitCost = 0;
                    foreach (var component in comps.OfType<JObject>())
                    {
                        var cp = workingProducts.FirstOrDefault(x => S(x, "id", "") == S(component, "productId", ""));
                        if (cp == null) throw new InvalidOperationException("مكون الصنف المركب غير موجود.");
                        var cqty = N(component, "quantity"); var unitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(cp, store, 0);
                        compositeUnitCost += cqty * unitCost; componentCosts[S(cp, "id", "")] = unitCost;
                        captured.Add(new JObject { ["productId"] = S(cp, "id", ""), ["quantity"] = cqty });
                    }
                    snapshot["cost"] = compositeUnitCost; snapshot["compositeComponents"] = captured; snapshot["compositeComponentCosts"] = componentCosts;
                }
                resolvedItems.Add(snapshot);
            }

            double subtotal = (double)MoneyMath.Round((decimal)resolvedItems.OfType<JObject>().Sum(x => N(x, "total")));
            var discount = N(draft, "discount"); var taxInput = N(draft, "tax"); var paidInput = N(draft, "paidAmount");
            if (discount < 0 || discount > subtotal + Epsilon || taxInput < 0 || paidInput < 0 || !Finite(discount) || !Finite(taxInput) || !Finite(paidInput))
                throw new InvalidOperationException("الخصم العام أو الضريبة أو المدفوع يحتوي قيمة غير صالحة.");

            var warehouseId = S(draft, "warehouseId", "WH-MAIN");
            if (warehouseId.Length == 0) warehouseId = "WH-MAIN";
            if (warehouses.Count > 0 && !warehouses.Any(w => S(w, "id", "") == warehouseId && !MoneyMath.B(w, "isDeleted")))
                throw new InvalidOperationException("المخزن المحدد غير موجود أو محذوف.");
            var partyId = S(draft, "partyId", kind == "sale" ? "ACC-CUST-CASH" : "");
            if ((kind == "purchase" || kind == "sale_return") && partyId.Length == 0) throw new InvalidOperationException("حدد المورد أو العميل قبل الحفظ.");
            var party = accounts.FirstOrDefault(a => S(a, "id", "") == partyId && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"));
            if (party == null) throw new InvalidOperationException("حساب العميل/المورد غير موجود أو مؤرشف.");
            if (kind == "purchase" && S(party, "category", "") != "supplier") throw new InvalidOperationException("يجب اختيار حساب من فئة الموردين لفاتورة الشراء.");
            if ((kind == "sale" || kind == "sale_return") && partyId != "ACC-CUST-CASH" && S(party, "category", "") != "customer")
                throw new InvalidOperationException("يجب اختيار حساب من فئة العملاء لفاتورة البيع أو المرتجع.");
            if (kind == "sale_return" && (paymentMethod == "credit" || paymentMethod == "mixed") && partyId == "ACC-CUST-CASH")
                throw new InvalidOperationException("حدد العميل لمرتجع البيع الآجل أو الجزئي.");

            var cashId = S(draft, "receiveAccountId", S(store, "defaultCashboxId", "ACC-CASH-MAIN"));
            var cash = accounts.FirstOrDefault(a => S(a, "id", "") == cashId && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")));
            if (cash == null || !(new[] { "cashbox", "bank", "wallet" }.Contains(S(cash, "category", ""))))
                throw new InvalidOperationException("اختر صندوقاً أو بنكاً أو محفظة نشطة.");

            if (oldInvoice != null)
                ReverseOldInvoice(oldInvoice, workingProducts, touchedProducts, warehouseId, store, invoices, movements);
            var byId = workingProducts.ToDictionary(p => S(p, "id", ""), p => p, StringComparer.Ordinal);
            var stockRequirements = AggregateStockRequirements(resolvedItems, byId);
            if (kind == "sale" && !MoneyMath.B(store, "allowNegativeStock"))
            {
                foreach (var req in stockRequirements)
                {
                    JObject p; if (!byId.TryGetValue(req.Key, out p)) throw new InvalidOperationException("تعذر إيجاد مكون مخزني: " + req.Key);
                    var available = WarehouseQty(p, warehouseId);
                    if (available + Epsilon < req.Value) throw new InvalidOperationException("المخزون غير كافٍ للصنف " + S(p, "name", req.Key) + ": المطلوب " + req.Value.ToString("N3") + " والمتوفر " + available.ToString("N3") + ".");
                }
            }

            var preNet = Math.Max(0, subtotal - discount);
            var taxEnabled = MoneyMath.B(store, "taxEnabled");
            var taxRate = Math.Max(0d, Math.Min(100d, N(store, "taxRate")));
            var taxIncluded = taxEnabled && MoneyMath.B(store, "taxIncluded");
            var calculatedTax = taxEnabled && taxRate > 0d
                ? (taxIncluded ? preNet - (preNet / (1d + taxRate / 100d)) : preNet * taxRate / 100d)
                : 0d;
            var tax = (double)MoneyMath.Round((decimal)Math.Max(0d, calculatedTax));
            var total = taxIncluded ? preNet : preNet + tax;
            total = Math.Max(0d, (double)MoneyMath.Round((decimal)total));
            var paid = paymentMethod == "cash" ? total : paymentMethod == "credit" ? 0 : Math.Max(0, Math.Min(total, paidInput));
            paid = (double)MoneyMath.Round((decimal)paid); var remaining = Math.Max(0d, (double)MoneyMath.Round((decimal)(total - paid)));
            if (kind == "sale" && partyId == "ACC-CUST-CASH" && remaining > Epsilon)
                throw new InvalidOperationException("لا يجوز تسجيل بيع آجل أو جزئي على حساب العميل النقدي العام؛ اختر عميلاً مسجلاً أو أكمل السداد نقداً.");
            var netRevenueExTax = Math.Max(0d, (double)MoneyMath.Round((decimal)(taxIncluded ? preNet - tax : preNet)));
            var totalCost = kind == "sale" || kind == "sale_return"
                ? resolvedItems.OfType<JObject>().Sum(x => N(x, "cost") * N(x, "qty"))
                : netRevenueExTax;
            var grossProfit = kind == "sale" ? netRevenueExTax - totalCost : kind == "sale_return" ? -(netRevenueExTax - totalCost) : 0;

            var nowTime = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            var invoiceId = editInvoiceId ?? ("INV-" + now + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            var number = S(draft, "number", "");
            if (number.Length == 0) number = S(oldInvoice, "number", "");
            var nextNum = (int)N(store, "nextInvoiceNum", 1001);
            if (number.Length == 0) number = (kind == "sale" ? S(store, "invoicePrefix", "INV-") : kind == "sale_return" ? "RET-" : "PUR-") + nextNum;
            if (invoices.Any(i => S(i, "number", "").Equals(number, StringComparison.OrdinalIgnoreCase) && S(i, "id", "") != invoiceId && !MoneyMath.B(i, "isDeleted")))
                throw new InvalidOperationException("رقم الفاتورة مستخدم بالفعل: " + number);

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
                ["txId"] = invoiceTxId, ["paymentTxId"] = JValue.CreateNull(), ["status"] = "active",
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

            var ratio = subtotal > Epsilon ? netRevenueExTax / subtotal : 1.0;
            var newMovements = new List<JObject>();
            foreach (var pair in stockRequirements)
            {
                var product = byId[pair.Key]; var qty = pair.Value;
                var delta = kind == "sale" ? -qty : qty;
                var qtyMap = product["warehouseQty"] as JObject ?? new JObject { ["WH-MAIN"] = N(product, "currentQty") };
                var currentWarehouseQty = N(qtyMap, warehouseId); var nextWarehouseQty = currentWarehouseQty + delta;
                if (!MoneyMath.B(store, "allowNegativeStock") && nextWarehouseQty < -Epsilon)
                    throw new InvalidOperationException("سيصبح المخزون سالباً للصنف " + S(product, "name", pair.Key) + ".");
                qtyMap[warehouseId] = (double)MoneyMath.Round((decimal)nextWarehouseQty, 6);
                var newQty = qtyMap.Properties().Sum(x => MoneyMath.Safe(x.Value));
                double valueDelta = 0;
                if (kind == "purchase")
                {
                    valueDelta = resolvedItems.OfType<JObject>().Where(x => S(x, "productId", "") == pair.Key).Sum(x => N(x, "total") * ratio);
                }
                else if (kind == "sale_return") valueDelta = ComponentReturnCost(resolvedItems, pair.Key);
                double? avg = valueDelta > 0 ? WeightedAverageInventoryEngine.RecalculateAverageCost(N(product, "currentQty"), N(product, "avgCost"), qty, valueDelta, MoneyMath.B(store, "allowNegativeStock")) : (double?)N(product, "avgCost");
                if (avg == null) throw new InvalidOperationException("تعذر إعادة حساب متوسط التكلفة للصنف " + S(product, "name", pair.Key) + ".");
                product["warehouseQty"] = qtyMap; product["currentQty"] = (double)MoneyMath.Round((decimal)newQty, 6); product["avgCost"] = avg.Value;
                if (kind == "purchase")
                {
                    var boughtQty = resolvedItems.OfType<JObject>().Where(x => S(x, "productId", "") == pair.Key).Sum(x => N(x, "qty"));
                    var boughtValue = resolvedItems.OfType<JObject>().Where(x => S(x, "productId", "") == pair.Key).Sum(x => N(x, "total") * ratio);
                    if (boughtQty > Epsilon) { product["lastPurchasePrice"] = boughtValue / boughtQty; product["purchasePrice"] = boughtValue / boughtQty; }
                }
                product["updatedAt"] = now; touchedProducts[pair.Key] = product;
                newMovements.Add(new JObject {
                    ["id"] = (kind == "sale_return" ? "MOV-RET-" : "MOV-INV-") + invoiceId + "-" + pair.Key + "-" + now,
                    ["date"] = date, ["time"] = S(invoice, "time", nowTime), ["productId"] = pair.Key,
                    ["type"] = kind == "sale" ? "sale_out" : kind == "purchase" ? "purchase_in" : "return_in",
                    ["qtyChange"] = delta, ["balanceAfter"] = newQty, ["warehouseId"] = warehouseId,
                    ["docRef"] = number, ["notes"] = kind == "sale" ? "بيع #" + number : kind == "purchase" ? "شراء #" + number : "مرتجع مبيعات #" + number,
                    ["isArchived"] = false, ["isDeleted"] = false, ["updatedAt"] = now
                });
            }

            var mutations = new List<LocalMutation>();
            if (oldInvoice != null)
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
            if (oldInvoice == null)
                mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["nextInvoiceNum"] = nextNum + 1, ["storeUpdatedAt"] = now }));
            return new InvoicePostingResult { Invoice = invoice, Transaction = transaction, Mutations = mutations, TouchedProducts = touchedProducts.Values.ToList() };
        }

        public static IList<LocalMutation> BuildDelete(JObject invoice, IList<JObject> products, IList<JObject> movements, IList<JObject> invoices, IList<JObject> transactions, JObject store)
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
            EnsureNoLaterActivity(invoice, invoices ?? new List<JObject>(), movements ?? new List<JObject>());
            var invoiceId = S(invoice, "id", ""); var warehouseId = S(invoice, "warehouseId", "WH-MAIN");
            var byId = (products ?? new List<JObject>()).ToDictionary(p => S(p, "id", ""), p => (JObject)p.DeepClone(), StringComparer.Ordinal);
            var itemArray = invoice["items"] as JArray ?? new JArray(); var req = AggregateStockRequirements(itemArray, byId);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); var mutations = new List<LocalMutation>();
            foreach (var pair in req)
            {
                JObject p; if (!byId.TryGetValue(pair.Key, out p)) throw new InvalidOperationException("تعذر عكس المخزون لأن الصنف غير موجود: " + pair.Key);
                var delta = kind == "sale" ? pair.Value : -pair.Value;
                var map = p["warehouseQty"] as JObject ?? new JObject { ["WH-MAIN"] = N(p, "currentQty") };
                var next = N(map, warehouseId) + delta;
                if (!MoneyMath.B(store, "allowNegativeStock") && next < -Epsilon) throw new InvalidOperationException("لا يمكن حذف فاتورة الشراء لأن الكمية صُرفت لاحقاً من المخزون.");
                map[warehouseId] = next; p["warehouseQty"] = map; p["currentQty"] = map.Properties().Sum(x => MoneyMath.Safe(x.Value)); p["updatedAt"] = now;
                if (kind == "purchase")
                {
                    var ratio = N(invoice, "subtotal") > Epsilon ? Math.Max(0, N(invoice, "subtotal") - N(invoice, "discount") - (MoneyMath.B(invoice, "taxIncluded") ? N(invoice, "tax") : 0)) / N(invoice, "subtotal") : 1;
                    var value = itemArray.OfType<JObject>().Where(x => S(x, "productId", "") == pair.Key).Sum(x => N(x, "total") * ratio);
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
            var oldTxId = S(invoice, "txId", "");
            // Keep the invoice, journal and movement tombstones explicit. This preserves historical references
            // and lets every connected device discard the same documents without destroying audit history.
            if (oldTxId.Length > 0)
            {
                var oldTransaction = (transactions ?? new List<JObject>()).FirstOrDefault(x => S(x, "id", "") == oldTxId && !MoneyMath.B(x, "isDeleted"));
                if (oldTransaction != null)
                {
                    var deletedTransaction = (JObject)oldTransaction.DeepClone();
                    deletedTransaction["isDeleted"] = true; deletedTransaction["updatedAt"] = now;
                    mutations.Add(LocalMutation.Upsert("transactions", oldTxId, deletedTransaction));
                }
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
            var items = oldInvoice["items"] as JArray ?? new JArray(); var byId = products.ToDictionary(p => S(p, "id", ""), p => p, StringComparer.Ordinal);
            var req = AggregateStockRequirements(items, byId); var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var pair in req)
            {
                JObject p; if (!byId.TryGetValue(pair.Key, out p)) throw new InvalidOperationException("تعذر تعديل الفاتورة؛ أحد الأصناف المرتبطة بها غير موجود.");
                var delta = oldKind == "sale" ? pair.Value : -pair.Value;
                var map = p["warehouseQty"] as JObject ?? new JObject { ["WH-MAIN"] = N(p, "currentQty") };
                var next = N(map, oldWarehouse) + delta;
                if (!MoneyMath.B(store, "allowNegativeStock") && next < -Epsilon) throw new InvalidOperationException("تعذر عكس حركة المخزون للفواتير القديمة؛ الرصيد الحالي لا يسمح.");
                map[oldWarehouse] = next; p["warehouseQty"] = map; p["currentQty"] = map.Properties().Sum(x => MoneyMath.Safe(x.Value));
                if (oldKind == "purchase")
                {
                    var ratio = N(oldInvoice, "subtotal") > Epsilon ? Math.Max(0, N(oldInvoice, "subtotal") - N(oldInvoice, "discount") - (MoneyMath.B(oldInvoice, "taxIncluded") ? N(oldInvoice, "tax") : 0)) / N(oldInvoice, "subtotal") : 1;
                    var value = items.OfType<JObject>().Where(x => S(x, "productId", "") == pair.Key).Sum(x => N(x, "total") * ratio);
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

        private static void EnsureNoLaterActivity(JObject oldInvoice, IList<JObject> invoices, IList<JObject> movements)
        {
            var oldDate = S(oldInvoice, "date", ""); var oldTime = S(oldInvoice, "time", ""); var oldId = S(oldInvoice, "id", "");
            var itemIds = new HashSet<string>((oldInvoice["items"] as JArray ?? new JArray()).OfType<JObject>().Select(x => S(x, "productId", "")).Where(x => x.Length > 0), StringComparer.Ordinal);
            bool later(JObject x) { var d = S(x, "date", ""); return String.CompareOrdinal(d, oldDate) > 0 || (d == oldDate && String.CompareOrdinal(S(x, "time", ""), oldTime) > 0); }
            if ((invoices ?? new List<JObject>()).Any(x => S(x, "id", "") != oldId && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && later(x) && (x["items"] as JArray ?? new JArray()).OfType<JObject>().Any(i => itemIds.Contains(S(i, "productId", "")))))
                throw new InvalidOperationException("لا يمكن تعديل فاتورة قديمة بعد حركات فواتير لاحقة على الأصناف نفسها.");
            if ((movements ?? new List<JObject>()).Any(x => !MoneyMath.B(x, "isDeleted") && S(x, "docRef", "") != S(oldInvoice, "number", "") && later(x) && itemIds.Contains(S(x, "productId", ""))))
                throw new InvalidOperationException("لا يمكن تعديل فاتورة قديمة بعد حركة مخزنية لاحقة على أحد أصنافها.");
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
            Action<string, double, double, string> add = (id, debit, credit, memo) => { if (debit > Epsilon || credit > Epsilon) lines.Add(new JObject { ["accountId"] = id, ["debit"] = MoneyMath.Round((decimal)debit), ["credit"] = MoneyMath.Round((decimal)credit), ["memo"] = memo }); };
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
            return lines;
        }
        private static JObject FindByName(IEnumerable<JObject> products, string name)
        {
            var key = NormalizeName(name); if (key.Length == 0) return null;
            return products.FirstOrDefault(p => !MoneyMath.B(p, "isDeleted") && NormalizeName(S(p, "name", "")) == key);
        }
        private static string NormalizeName(string x) { return String.Join(" ", (x ?? "").Trim().ToLowerInvariant().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)); }
        private static int ParseCode(JObject p) { var code = S(p, "code", ""); int n; var raw = code.StartsWith("PRD-") ? code.Substring(4) : code.StartsWith("P-") ? code.Substring(2) : ""; return Int32.TryParse(raw, out n) ? n : 100; }
        private static double WarehouseQty(JObject p, string warehouse) { var map = p["warehouseQty"] as JObject; if (map != null && map[warehouse] != null) return MoneyMath.Safe(map[warehouse]); return warehouse == "WH-MAIN" ? N(p, "currentQty") : 0; }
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
