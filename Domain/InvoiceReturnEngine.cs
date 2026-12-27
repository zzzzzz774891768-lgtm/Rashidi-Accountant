using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Infrastructure;

namespace Rashidi.Accountant.Windows.Domain
{
    /// <summary>
    /// Implements the Android processInvoiceReturn contract: update the original invoice's
    /// returnedQuantities/status and write one return transaction plus stock movements.
    /// It deliberately does not create a second invoice document.
    /// </summary>
    public static class InvoiceReturnEngine
    {
        private const double Epsilon = 0.000001d;

        public static IList<LocalMutation> Build(JObject invoice, IDictionary<string, double> requested,
            IList<JObject> accounts, IList<JObject> products, IList<JObject> movements, JObject store, string userName)
        {
            if (invoice == null) throw new ArgumentNullException("invoice");
            accounts = accounts ?? new List<JObject>();
            products = products ?? new List<JObject>();
            movements = movements ?? new List<JObject>();
            store = store ?? new JObject();

            var invoiceId = S(invoice, "id", "");
            var kind = S(invoice, "kind", "");
            if (String.IsNullOrWhiteSpace(invoiceId) || (kind != "sale" && kind != "purchase"))
                throw new InvalidOperationException("المرتجع متاح لفاتورة بيع أو شراء أصلية فقط.");
            if (MoneyMath.B(invoice, "isDeleted") || MoneyMath.B(invoice, "isArchived") || S(invoice, "status", "") == "returned")
                throw new InvalidOperationException("الفاتورة محذوفة أو مؤرشفة أو مرتجعة بالكامل.");
            if (invoiceId.StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal) || MoneyMath.B(invoice, "isProgrammingAndPrintingDailyInvoiceV31"))
                throw new InvalidOperationException("لا يمكن إرجاع فاتورة خدمات اليوم مباشرة؛ عدّل أو ألغِ سجل الخدمة أو الطباعة المصدر.");

            var items = (invoice["items"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            if (items.Count == 0) throw new InvalidOperationException("الفاتورة الأصلية لا تحتوي على أصناف قابلة للإرجاع.");
            var invoiceIds = new HashSet<string>(items.Select(x => S(x, "productId", "")).Where(x => x.Length > 0), StringComparer.Ordinal);
            if (requested != null && requested.Keys.Any(x => !invoiceIds.Contains(x)))
                throw new InvalidOperationException("طلب المرتجع يحتوي صنفاً غير موجود في الفاتورة الأصلية.");

            var returned = invoice["returnedQuantities"] as JObject;
            if (returned == null) returned = new JObject();
            var returnMap = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var group in items.GroupBy(x => S(x, "productId", ""), StringComparer.Ordinal))
            {
                if (String.IsNullOrWhiteSpace(group.Key)) continue;
                var originalQty = group.Sum(x => N(x, "qty"));
                var alreadyReturned = N(returned, group.Key);
                var maxReturnable = Math.Max(0d, originalQty - alreadyReturned);
                double requestedQty;
                if (requested == null) requestedQty = maxReturnable;
                else if (!requested.TryGetValue(group.Key, out requestedQty)) requestedQty = 0d;
                if (!Finite(requestedQty) || requestedQty < 0d || requestedQty > maxReturnable + Epsilon)
                    throw new InvalidOperationException("كمية المرتجع للصنف «" + S(group.First(), "name", group.Key) + "» تتجاوز الكمية المتبقية القابلة للإرجاع.");
                if (requestedQty > Epsilon) returnMap[group.Key] = requestedQty;
            }
            if (returnMap.Count == 0) throw new InvalidOperationException("لا توجد كمية موجبة محددة للإرجاع.");

            // `products` comes from a freshly parsed SQLite workspace snapshot. It is already
            // detached from persistent state; copy only the rows actually mutated below.
            var working = products.Where(x => x != null).ToList();
            var byId = working.Where(x => !String.IsNullOrWhiteSpace(S(x, "id", ""))).GroupBy(x => S(x, "id", ""), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var warehouseId = S(invoice, "warehouseId", "WH-MAIN");
            if (String.IsNullOrWhiteSpace(warehouseId)) warehouseId = "WH-MAIN";
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var returnTransactionId = "TX-RET-" + invoiceId + "-" + now.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var today = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

            // Re-check the inventory available for purchase returns before any local writes.
            if (kind == "purchase")
            {
                foreach (var pair in returnMap)
                {
                    JObject product;
                    if (!byId.TryGetValue(pair.Key, out product)) throw new InvalidOperationException("الصنف المرتبط بالفاتورة غير موجود: " + pair.Key);
                    var qtyMap = product["warehouseQty"] as JObject;
                    var warehouseQty = qtyMap != null && qtyMap[warehouseId] != null && qtyMap[warehouseId].Type != JTokenType.Null ? N(qtyMap, warehouseId) : (warehouseId == "WH-MAIN" && (qtyMap == null || !qtyMap.HasValues) ? N(product, "currentQty") : 0d);
                    if (pair.Value > warehouseQty + Epsilon || pair.Value > N(product, "currentQty") + Epsilon)
                        throw new InvalidOperationException("لا يمكن إرجاع كمية من «" + S(product, "name", pair.Key) + "» للمورد لأن رصيد المخزون الحالي غير كافٍ.");
                    // Cost compatibility is validated after applying the exact proportional scale below.
                    // Checking the unscaled line cost here could reject or approve a value different from the journal credit.
                }
            }

            var subtotal = Math.Max(0d, N(invoice, "subtotal"));
            var effectiveSubtotal = subtotal > Epsilon ? subtotal : items.Sum(x =>
            {
                var t = N(x, "total");
                return t > 0d ? t : Math.Max(0d, N(x, "qty") * N(x, "price") - N(x, "discount"));
            });
            if (effectiveSubtotal <= Epsilon) effectiveSubtotal = Math.Max(0d, N(invoice, "total"));
            var discount = Math.Max(0d, N(invoice, "discount"));
            var tax = Math.Max(0d, N(invoice, "tax"));
            var taxIncluded = MoneyMath.B(invoice, "taxIncluded");
            var discountRatio = effectiveSubtotal > Epsilon ? Math.Max(0d, effectiveSubtotal - discount) / effectiveSubtotal : 1d;
            double returnedSubtotal = 0d;
            double returnedSaleCost = 0d;
            foreach (var pair in returnMap)
            {
                var productLines = items.Where(x => S(x, "productId", "") == pair.Key).ToList();
                var originalQty = productLines.Sum(x => N(x, "qty"));
                if (originalQty <= Epsilon) continue;
                var originalLineTotal = productLines.Sum(x =>
                {
                    var t = N(x, "total");
                    return t > 0d ? t : Math.Max(0d, N(x, "qty") * N(x, "price") - N(x, "discount"));
                });
                returnedSubtotal += (originalLineTotal / originalQty) * pair.Value;
                if (kind == "sale") returnedSaleCost += productLines.Sum(x => N(x, "cost") * N(x, "qty")) / originalQty * pair.Value;
            }
            var returnProportion = effectiveSubtotal > Epsilon ? Math.Max(0d, Math.Min(1d, returnedSubtotal / effectiveSubtotal)) : 1d;
            var returnedNetAfterDiscount = (double)MoneyMath.Round(Math.Max(0d, returnedSubtotal * discountRatio));
            var returnedTax = (double)MoneyMath.Round(Math.Max(0d, tax * returnProportion));
            var adjustedTax = taxIncluded ? Math.Min(returnedTax, returnedNetAfterDiscount) : returnedTax;
            returnedTax = adjustedTax;
            var returnedNetExTax = taxIncluded
                ? (double)MoneyMath.Round(Math.Max(0d, returnedNetAfterDiscount - returnedTax))
                : returnedNetAfterDiscount;
            var returnedTotal = taxIncluded ? returnedNetAfterDiscount : (double)MoneyMath.Round((returnedNetAfterDiscount + returnedTax));

            // Preserve the source Android's historical item cost for sales returns, and
            // distribute purchase-return stock value according to original invoice lines.
            var purchaseReturnCostByProduct = new Dictionary<string, double>(StringComparer.Ordinal);
            if (kind == "purchase")
            {
                foreach (var pair in returnMap)
                {
                    var productLines = items.Where(x => S(x, "productId", "") == pair.Key).ToList();
                    var originalQty = productLines.Sum(x => N(x, "qty"));
                    var lineTotal = productLines.Sum(x =>
                    {
                        var savedTotal = N(x, "total");
                        return savedTotal > 0d ? savedTotal : Math.Max(0d, N(x, "qty") * N(x, "price") - N(x, "discount"));
                    });
                    var productReturnCost = WeightedAverageInventoryEngine.ComputePurchaseReturnCostValue(
                        effectiveSubtotal, discount, tax, taxIncluded, originalQty, lineTotal, pair.Value);
                    purchaseReturnCostByProduct[pair.Key] = productReturnCost;
                }
            }
            if (kind == "purchase") returnedSaleCost = returnedNetExTax;

            var newReturned = (JObject)returned.DeepClone();
            foreach (var pair in returnMap) newReturned[pair.Key] = N(newReturned, pair.Key) + pair.Value;
            var fullyReturned = items.GroupBy(x => S(x, "productId", ""), StringComparer.Ordinal).All(g =>
                N(newReturned, g.Key) >= g.Sum(x => N(x, "qty")) - Epsilon);
            if (fullyReturned)
            {
                var fullyReturnedAmount = N(invoice, "remainingAmount") + N(invoice, "paidAmount");
                if (fullyReturnedAmount <= Epsilon) fullyReturnedAmount = N(invoice, "total");
                if (fullyReturnedAmount <= Epsilon) fullyReturnedAmount = Math.Max(0d, effectiveSubtotal - discount + (taxIncluded ? 0d : tax));
                returnedTotal = (double)MoneyMath.Round(Math.Max(0d, fullyReturnedAmount));
                returnedTax = Math.Min(returnedTax, returnedTotal);
                returnedNetExTax = (double)MoneyMath.Round(Math.Max(0d, returnedTotal - returnedTax));
                if (kind == "purchase") returnedSaleCost = returnedNetExTax;
            }

            var remainingBefore = Math.Max(0d, N(invoice, "remainingAmount"));
            var paidBefore = Math.Max(0d, N(invoice, "paidAmount"));
            var reduceRemaining = (double)MoneyMath.Round(Math.Min(remainingBefore, returnedTotal));
            var cashRefundRaw = Math.Max(0d, (double)MoneyMath.Round((returnedTotal - reduceRemaining)));
            var cashRefund = Math.Min(cashRefundRaw, paidBefore);
            var capDifference = Math.Max(0d, (double)MoneyMath.Round((cashRefundRaw - cashRefund)));
            if (capDifference > 0d)
            {
                returnedTotal = (double)MoneyMath.Round((reduceRemaining + cashRefund));
                var deductNet = Math.Min(returnedNetExTax, capDifference);
                returnedNetExTax = Math.Max(0d, (double)MoneyMath.Round((returnedNetExTax - deductNet)));
                var deductTax = Math.Max(0d, (double)MoneyMath.Round((capDifference - deductNet)));
                returnedTax = Math.Max(0d, (double)MoneyMath.Round((returnedTax - deductTax)));
                if (kind == "purchase") returnedSaleCost = returnedNetExTax;
            }

            var purchaseCostSum = purchaseReturnCostByProduct.Values.Sum();
            // Match Android's bounded allocation: a malformed return total must not multiply
            // inventory credits beyond twice the source cost or diverge from the journal credit.
            double purchaseCostScale = 1d;
            if (kind == "purchase" && purchaseCostSum > Epsilon)
            {
                var rawScale = returnedSaleCost / purchaseCostSum;
                if (!Finite(rawScale) || rawScale < 0d || rawScale > 2d + Epsilon)
                    throw new InvalidOperationException("قيمة مرتجع المشتريات تتجاوز الحد الآمن لتكلفة الأصناف؛ لم تُحفظ أي تغييرات.");
                purchaseCostScale = rawScale;
            }
            if (kind == "purchase")
            {
                foreach (var pair in returnMap)
                {
                    JObject product;
                    if (!byId.TryGetValue(pair.Key, out product)) throw new InvalidOperationException("الصنف المرتبط بالمرتجع غير موجود: " + pair.Key);
                    double baseCost;
                    if (!purchaseReturnCostByProduct.TryGetValue(pair.Key, out baseCost)) baseCost = 0d;
                    var adjustedCost = baseCost * purchaseCostScale;
                    var inventoryValue = Math.Max(0d, N(product, "currentQty")) * Math.Max(0d, N(product, "avgCost"));
                    if (!Finite(adjustedCost) || adjustedCost > inventoryValue + 0.005d)
                        throw new InvalidOperationException("قيمة المرتجع بعد التناسب تتجاوز قيمة مخزون الصنف «" + S(product, "name", pair.Key) + "» بالتكلفة المتوسطة؛ لم تُحفظ أي تغييرات.");
                }
            }

            // Allocate each product's returned quantity across its original invoice lines so
            // composite recipes remain the exact snapshot used at sale time.
            var selectedLines = new List<JObject>();
            foreach (var group in items.GroupBy(x => S(x, "productId", ""), StringComparer.Ordinal))
            {
                double left;
                if (!returnMap.TryGetValue(group.Key, out left)) continue;
                foreach (var sourceLine in group)
                {
                    if (left <= Epsilon) break;
                    var take = Math.Min(N(sourceLine, "qty"), left);
                    if (take <= Epsilon) continue;
                    var selectedLine = (JObject)sourceLine.DeepClone(); selectedLine["qty"] = take;
                    selectedLines.Add(selectedLine); left -= take;
                }
            }

            var requirements = AggregateStockRequirements(selectedLines, byId);
            var componentCosts = ComponentCostContributions(selectedLines, byId, store);
            if (kind == "sale" && componentCosts.Count > 0)
            {
                // The restored inventory value must equal the exact component-cost snapshot
                // used to update stock, including composite products with historical recipes.
                returnedSaleCost = (double)MoneyMath.Round(componentCosts.Values.Sum());
            }
            var touchedProducts = new List<JObject>();
            var mutations = new List<LocalMutation>();
            var purchaseAllocatedTotal = 0d;
            var requirementKeys = requirements.Keys.ToList();
            var requirementIndex = 0;
            foreach (var pair in requirements)
            {
                requirementIndex++;
                var isLastReturnProduct = requirementIndex == requirementKeys.Count;
                JObject product;
                if (!byId.TryGetValue(pair.Key, out product)) throw new InvalidOperationException("مكون الصنف المركب غير موجود: " + pair.Key);
                var qtyDelta = kind == "sale" ? pair.Value : -pair.Value;
                var priorUnitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, store, 0d);
                var qtyMap = product["warehouseQty"] as JObject;
                if (qtyMap == null || !qtyMap.HasValues) qtyMap = new JObject { ["WH-MAIN"] = N(product, "currentQty") };
                var currentWarehouseQty = N(qtyMap, warehouseId);
                var newWarehouseQty = currentWarehouseQty + qtyDelta;
                if (kind == "purchase" && newWarehouseQty < -Epsilon)
                    throw new InvalidOperationException("لا يمكن إرجاع مشتريات؛ الرصيد في المخزن المحدد لا يكفي.");
                if (!MoneyMath.B(store, "allowNegativeStock") && newWarehouseQty < -Epsilon)
                    throw new InvalidOperationException("عملية المرتجع ستجعل مخزون الصنف سالباً.");
                qtyMap[warehouseId] = (double)MoneyMath.Round(newWarehouseQty, 6);
                var newCurrentQty = qtyMap.Properties().Sum(x => MoneyMath.Safe(x.Value));
                double valueDelta;
                if (kind == "sale")
                {
                    double componentValue;
                    valueDelta = componentCosts.TryGetValue(pair.Key, out componentValue) ? componentValue : pair.Value * DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, store, 0d);
                }
                else
                {
                    double productValue;
                    var scaled = purchaseReturnCostByProduct.TryGetValue(pair.Key, out productValue) ? productValue * purchaseCostScale : 0d;
                    if (isLastReturnProduct)
                        valueDelta = Math.Max(0d, (double)MoneyMath.Round(returnedSaleCost - purchaseAllocatedTotal));
                    else
                    {
                        valueDelta = (double)MoneyMath.Round(scaled);
                        purchaseAllocatedTotal = (double)MoneyMath.Round(purchaseAllocatedTotal + valueDelta);
                    }
                }
                var inventoryValueDelta = kind == "sale" ? valueDelta : -valueDelta;
                var avg = WeightedAverageInventoryEngine.RecalculateAverageCost(
                    N(product, "currentQty"), N(product, "avgCost"), qtyDelta, inventoryValueDelta, MoneyMath.B(store, "allowNegativeStock"));
                if (!avg.HasValue) throw new InvalidOperationException("تعذر إعادة حساب متوسط تكلفة الصنف " + S(product, "name", pair.Key) + ".");
                product["warehouseQty"] = qtyMap;
                product["currentQty"] = (double)MoneyMath.Round(newCurrentQty, 6);
                product["avgCost"] = avg.Value;
                product["updatedAt"] = now;
                touchedProducts.Add(product);
                var movementId = "MOV-RET-" + invoiceId + "-" + pair.Key + "-" + now + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
                var movement = new JObject
                {
                    ["id"] = movementId, ["date"] = today, ["time"] = time, ["productId"] = pair.Key,
                    ["type"] = kind == "sale" ? "مرتجع بيع" : "مرتجع شراء", ["qtyChange"] = qtyDelta,
                    ["balanceAfter"] = newCurrentQty, ["unitCost"] = pair.Value > Epsilon ? valueDelta / pair.Value : priorUnitCost,
                    ["warehouseId"] = warehouseId, ["docRef"] = invoiceId,
                    ["returnTransactionId"] = returnTransactionId,
                    ["notes"] = "مرتجع " + (kind == "sale" ? "مبيعات" : "مشتريات") + " للفاتورة #" + S(invoice, "number", invoiceId),
                    ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now
                };
                mutations.Add(LocalMutation.Upsert("stockMovements", movementId, movement));
            }

            var cashId = S(invoice, "receiveAccountId", S(store, "defaultCashboxId", "ACC-CASH-MAIN"));
            var cashAccount = accounts.FirstOrDefault(a => S(a, "id", "") == cashId && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")) && new[] { "cashbox", "bank", "wallet" }.Contains(S(a, "category", "")));
            if (cashAccount == null)
            {
                cashId = S(store, "defaultCashboxId", "ACC-CASH-MAIN");
                cashAccount = accounts.FirstOrDefault(a => S(a, "id", "") == cashId && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")) && new[] { "cashbox", "bank", "wallet" }.Contains(S(a, "category", "")));
            }
            if (cashRefund > 0.005d && cashAccount == null)
                throw new InvalidOperationException("لا يوجد صندوق أو بنك أو محفظة نشطة يمكن رد المبلغ إليها.");
            var partyId = S(invoice, "partyId", "");
            if (!accounts.Any(a => S(a, "id", "") == partyId && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")))
                throw new InvalidOperationException("حساب العميل أو المورد المرتبط بالفاتورة غير موجود؛ لا يمكن ترحيل المرتجع بأمان.");
            Func<string, bool> activeAccount = id => accounts.Any(a => S(a, "id", "") == id && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"));
            if ((kind == "sale" && returnedNetExTax > 0.005d && !activeAccount("ACC-REV-RET")) ||
                (returnedTax > 0.005d && !activeAccount("ACC-LIAB-TAX")) ||
                (returnedSaleCost > 0.005d && !activeAccount("ACC-ASSET-INV")) ||
                (kind == "sale" && returnedSaleCost > 0.005d && !activeAccount("ACC-COST-COGS")))
                throw new InvalidOperationException("بعض الحسابات النظامية اللازمة لترحيل المرتجع غير موجودة أو محذوفة.");

            var lines = new JArray();
            Action<string, double, double, string> add = (accountId, debit, credit, memo) =>
            {
                debit = (double)MoneyMath.Round(Math.Max(0d, debit));
                credit = (double)MoneyMath.Round(Math.Max(0d, credit));
                if (debit > 0.005d) lines.Add(new JObject { ["accountId"] = accountId, ["debit"] = debit, ["credit"] = 0d, ["memo"] = memo });
                else if (credit > 0.005d) lines.Add(new JObject { ["accountId"] = accountId, ["debit"] = 0d, ["credit"] = credit, ["memo"] = memo });
            };
            if (kind == "purchase")
            {
                add(partyId, reduceRemaining, 0d, "تسوية آجل مرتجع مشتريات #" + S(invoice, "number", invoiceId));
                add(cashId, cashRefund, 0d, "استرداد نقدي مرتجع مشتريات #" + S(invoice, "number", invoiceId));
                add("ACC-ASSET-INV", 0d, returnedSaleCost, "إخراج مخزون مرتجع مشتريات #" + S(invoice, "number", invoiceId));
                add("ACC-LIAB-TAX", 0d, returnedTax, "عكس ضريبة مرتجع مشتريات #" + S(invoice, "number", invoiceId));
            }
            else
            {
                add("ACC-REV-RET", returnedNetExTax, 0d, "مرتجع مبيعات فاتورة #" + S(invoice, "number", invoiceId));
                add("ACC-LIAB-TAX", returnedTax, 0d, "عكس ضريبة مرتجع مبيعات #" + S(invoice, "number", invoiceId));
                add(partyId, 0d, reduceRemaining, "تسوية آجل مرتجع مبيعات #" + S(invoice, "number", invoiceId));
                add(cashId, 0d, cashRefund, "رد نقدي مرتجع مبيعات #" + S(invoice, "number", invoiceId));
                add("ACC-ASSET-INV", returnedSaleCost, 0d, "إرجاع مخزون بالتكلفة #" + S(invoice, "number", invoiceId));
                add("ACC-COST-COGS", 0d, returnedSaleCost, "عكس تكلفة البضاعة المباعة #" + S(invoice, "number", invoiceId));
            }
            if (lines.Count > 0 && !DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines))
                throw new InvalidOperationException("فشل توازن القيد المحاسبي للمرتجع؛ أُلغيت العملية ولم تُحفظ أي تغييرات.");

            if (lines.Count > 0)
            {
                var returnItems = new JArray();
                foreach (var pair in returnMap)
                {
                    var sourceLines = items.Where(x => S(x, "productId", "") == pair.Key).ToList();
                    var originalQty = sourceLines.Sum(x => N(x, "qty"));
                    if (originalQty <= Epsilon) continue;
                    var originalNetLine = sourceLines.Sum(x => N(x, "total"));
                    var netAmount = (double)MoneyMath.Round((originalNetLine * pair.Value / originalQty * discountRatio));
                    var unitCost = sourceLines.Sum(x => N(x, "cost") * N(x, "qty")) / originalQty;
                    var returnItem = new JObject
                    {
                        ["productId"] = pair.Key, ["name"] = S(sourceLines.First(), "name", pair.Key),
                        ["qty"] = pair.Value, ["netAmount"] = netAmount, ["unitCost"] = unitCost,
                        ["originalQty"] = originalQty, ["originalInvoiceId"] = invoiceId
                    };
                    var composite = sourceLines.FirstOrDefault(x => x["compositeComponents"] is JArray);
                    if (composite != null)
                    {
                        returnItem["compositeComponents"] = composite["compositeComponents"].DeepClone();
                        if (composite["compositeComponentCosts"] != null) returnItem["compositeComponentCosts"] = composite["compositeComponentCosts"].DeepClone();
                    }
                    returnItems.Add(returnItem);
                }
                var returnedMapJson = new JObject();
                foreach (var pair in returnMap) returnedMapJson[pair.Key] = pair.Value;
                var returnTransaction = new JObject
                {
                    ["id"] = returnTransactionId, ["date"] = today, ["time"] = time,
                    ["type"] = kind == "purchase" ? "purchase_return" : "sale_return",
                    ["typeLabel"] = kind == "purchase" ? "مرتجع مشتريات" : "مرتجع مبيعات",
                    ["fromAccountId"] = kind == "purchase" ? "ACC-ASSET-INV" : "ACC-REV-RET",
                    ["toAccountId"] = cashRefund > 0d && reduceRemaining <= 0.005d ? cashId : partyId,
                    ["partyId"] = partyId, ["amount"] = returnedTotal,
                    ["description"] = "مرتجع " + (kind == "purchase" ? "شراء" : "بيع") + " (" + (fullyReturned ? "كامل" : "جزئي") + ") للفاتورة #" + S(invoice, "number", invoiceId),
                    ["docRef"] = "RET-" + S(invoice, "number", invoiceId), ["invoiceId"] = invoiceId,
                    ["user"] = userName ?? "", ["syncStatus"] = "pending", ["lines"] = lines,
                    // Additional desktop reporting detail; Android ignores unknown transaction fields.
                    ["returnQuantities"] = returnedMapJson, ["returnItems"] = returnItems,
                    ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now
                };
                mutations.Add(LocalMutation.Upsert("transactions", returnTransactionId, returnTransaction));
            }

            var updatedInvoice = (JObject)invoice.DeepClone();
            updatedInvoice["returnedQuantities"] = newReturned;
            updatedInvoice["status"] = fullyReturned ? "returned" : "partially_returned";
            updatedInvoice["remainingAmount"] = Math.Max(0d, (double)MoneyMath.Round((N(invoice, "remainingAmount") - reduceRemaining)));
            updatedInvoice["paidAmount"] = Math.Max(0d, (double)MoneyMath.Round((N(invoice, "paidAmount") - cashRefund)));
            updatedInvoice["updatedAt"] = now;
            mutations.Add(LocalMutation.Upsert("invoices", invoiceId, updatedInvoice));
            foreach (var product in touchedProducts) mutations.Add(LocalMutation.Upsert("products", S(product, "id", ""), product));
            return mutations;
        }

        private static Dictionary<string, double> AggregateStockRequirements(IEnumerable<JObject> items, IDictionary<string, JObject> products)
        {
            var result = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var item in items ?? Enumerable.Empty<JObject>())
            {
                var qty = N(item, "qty");
                var components = item["compositeComponents"] as JArray;
                var productId = S(item, "productId", "");
                JObject product;
                if ((components == null || components.Count == 0) && products.TryGetValue(productId, out product) && MoneyMath.B(product, "isComposite"))
                    components = product["compositeComponents"] as JArray;
                if (components != null && components.Count > 0)
                {
                    foreach (var component in components.OfType<JObject>()) Add(result, S(component, "productId", ""), qty * N(component, "quantity"));
                }
                else Add(result, productId, qty);
            }
            return result;
        }

        private static Dictionary<string, double> ComponentCostContributions(IEnumerable<JObject> items, IDictionary<string, JObject> products, JObject store)
        {
            var result = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var item in items ?? Enumerable.Empty<JObject>())
            {
                var qty = N(item, "qty");
                var components = item["compositeComponents"] as JArray;
                var productId = S(item, "productId", "");
                JObject product;
                var costs = item["compositeComponentCosts"] as JObject;
                if ((components == null || components.Count == 0) && products.TryGetValue(productId, out product) && MoneyMath.B(product, "isComposite"))
                    components = product["compositeComponents"] as JArray;
                if (components != null && components.Count > 0)
                {
                    foreach (var component in components.OfType<JObject>())
                    {
                        var id = S(component, "productId", "");
                        JObject componentProduct;
                        if (!products.TryGetValue(id, out componentProduct)) continue;
                        var unitCost = costs != null && costs[id] != null ? N(costs, id) : DoubleEntryAndBalanceEngine.ResolveProductUnitCost(componentProduct, store, 0d);
                        Add(result, id, qty * N(component, "quantity") * unitCost);
                    }
                }
                else
                {
                    JObject directProduct;
                    var cost = N(item, "cost", products.TryGetValue(productId, out directProduct) ? DoubleEntryAndBalanceEngine.ResolveProductUnitCost(directProduct, store, 0d) : 0d);
                    Add(result, productId, qty * cost);
                }
            }
            return result;
        }

        private static void Add(IDictionary<string, double> target, string key, double value)
        {
            if (String.IsNullOrWhiteSpace(key)) return;
            double old; target.TryGetValue(key, out old); target[key] = old + value;
        }
        private static bool Finite(double value) { return !Double.IsNaN(value) && !Double.IsInfinity(value); }
        private static string S(JObject obj, string key, string fallback) { return obj == null || obj[key] == null || obj[key].Type == JTokenType.Null ? fallback : obj[key].ToString(); }
        private static double N(JObject obj, string key, double fallback = 0d) { return obj == null || obj[key] == null || obj[key].Type == JTokenType.Null ? fallback : MoneyMath.Safe(obj[key]); }
    }
}
