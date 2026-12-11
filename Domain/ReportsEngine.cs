using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Models;

namespace Rashidi.Accountant.Windows.Domain
{
    public sealed class ReportResult
    {
        public IList<CloudRow> Rows { get; set; }
        public string Explanation { get; set; }
        public string[] MetricLabels { get; set; }
        public string[] MetricValues { get; set; }
        public double GrandTotal { get; set; }
    }

    /// <summary>Local SQLite-backed report calculations for the 18 core Android report keys.</summary>
    public static class ReportsEngine
    {
        private sealed class DebtLot { public string Date; public double Amount; }
        private static string DateFromToken(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return String.Empty;
            long epoch;
            if (Int64.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out epoch))
            {
                try { return DateTimeOffset.FromUnixTimeMilliseconds(epoch).LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
                catch { return String.Empty; }
            }
            DateTime parsed;
            return DateTime.TryParse(token.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)
                ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : String.Empty;
        }
        private static string N(double v) { return v.ToString("N2", CultureInfo.InvariantCulture); }
        private static string S(JObject o, string key, string fallback = "") { return o == null || o[key] == null || o[key].Type == JTokenType.Null ? fallback : o[key].ToString(); }
        private static double D(JObject o, string key) { return MoneyMath.D(o, key); }
        private static bool Active(JObject o) { return o != null && !MoneyMath.B(o, "isDeleted") && !MoneyMath.B(o, "isArchived") && !String.Equals(S(o, "status"), "deleted", StringComparison.OrdinalIgnoreCase); }
        private static bool InRange(string date, string from, string to) { var d = ServiceDailyInvoiceEngine.NormalizeDate(date); return String.CompareOrdinal(d, from) >= 0 && String.CompareOrdinal(d, to) <= 0; }
        private static CloudRow Row(string id, string reference, string date, string name, string type, double total, string quantity = "", string status = "")
        { return new CloudRow { Id = id ?? "", Reference = reference ?? "", Date = date ?? "", Name = name ?? "", Type = type ?? "", Total = N(total), Quantity = quantity ?? "", Status = status ?? "" }; }
        private static ReportResult Result(List<CloudRow> rows, string explanation, params Tuple<string, double>[] metrics)
        {
            return new ReportResult { Rows = rows, Explanation = explanation, MetricLabels = metrics.Select(x => x.Item1).ToArray(), MetricValues = metrics.Select(x => N(x.Item2)).ToArray(), GrandTotal = metrics.Length == 0 ? rows.Sum(x => Parse(x.Total)) : metrics[0].Item2 };
        }
        private static double Parse(string text) { double value; return Double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out value) ? value : 0d; }

        public static ReportResult Build(string key, string fromDate, string toDate, IEnumerable<JObject> accountSource,
            IEnumerable<JObject> transactionSource, IEnumerable<JObject> invoiceSource, IEnumerable<JObject> productSource,
            IEnumerable<JObject> stockMovementSource, IEnumerable<JObject> serviceOrderSource,
            IEnumerable<JObject> printingSource, JObject store, IEnumerable<JObject> dailyClosingSource = null)
        {
            var from = ServiceDailyInvoiceEngine.NormalizeDate(fromDate);
            var to = ServiceDailyInvoiceEngine.NormalizeDate(toDate);
            if (String.CompareOrdinal(from, to) > 0) { var temp = from; from = to; to = temp; }
            var accounts = (accountSource ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
            var allInvoiceRows = (invoiceSource ?? Enumerable.Empty<JObject>()).Where(x => x != null).ToList();
            var inactiveInvoiceIds = new HashSet<string>(allInvoiceRows.Where(x => !Active(x)).Select(x => S(x, "id")).Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var transactions = (transactionSource ?? Enumerable.Empty<JObject>()).Where(x => Active(x) &&
                (String.IsNullOrWhiteSpace(S(x, "invoiceId")) || !inactiveInvoiceIds.Contains(S(x, "invoiceId")))).ToList();
            var invoices = allInvoiceRows.Where(Active).ToList();
            var products = (productSource ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
            var movements = (stockMovementSource ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
            var serviceOrders = (serviceOrderSource ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
            var printing = (printingSource ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
            var dailyClosings = (dailyClosingSource ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
            var accountsById = accounts.GroupBy(x => S(x, "id")).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            // Reports are historical: balances must stop at the selected To date rather than
            // accidentally including transactions entered after the report period.
            var transactionsToDate = transactions.Where(x => String.CompareOrdinal(ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), to) <= 0).ToList();
            var invoicesToDate = invoices.Where(x => String.CompareOrdinal(ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), to) <= 0).ToList();
            var allBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, transactionsToDate);
            var periodTransactions = transactions.Where(x => InRange(S(x, "date"), from, to)).ToList();
            var operatingTransactions = periodTransactions.Where(x => S(x, "type") != "opening" && S(x, "type") != "opening_balance").ToList();
            var periodInvoices = invoices.Where(x => InRange(S(x, "date"), from, to)).ToList();
            var sales = periodInvoices.Where(x => S(x, "kind") == "sale").ToList();
            // Android returns are transactions linked to the original invoice, not separate invoice nodes.
            // Legacy standalone return documents remain readable for older Windows exports.
            var saleReturns = periodInvoices.Where(x => S(x, "kind") == "sale_return" || S(x, "kind") == "sales_return").ToList();
            var purchases = periodInvoices.Where(x => S(x, "kind") == "purchase").ToList();
            var purchaseReturns = periodInvoices.Where(x => S(x, "kind") == "purchase_return").ToList();
            var saleReturnTransactions = periodTransactions.Where(x => S(x, "type") == "sale_return" || S(x, "type") == "sales_return").ToList();
            var purchaseReturnTransactions = periodTransactions.Where(x => S(x, "type") == "purchase_return").ToList();
            // Android invoices store item totals after line discounts, then apply the invoice-level
            // discount and tax. `total` is already net of the invoice discount, so subtracting the
            // discount from it again would understate revenue. Tax is not operating revenue.
            // Mirror Android KPI accounting: gross sales retain VAT included in the sticker price;
            // the included VAT is then shown as its own deduction to calculate ex-tax net sales.
            var salesGross = sales.Sum(EffectiveInvoiceSubtotal);
            var discount = sales.Sum(x => D(x, "discount"));
            var includedSalesTax = sales.Where(x => MoneyMath.B(x, "taxIncluded")).Sum(x => Math.Max(0d, D(x, "tax")));
            var saleReturnInvoiceIds = new HashSet<string>(transactions
                .Where(x => S(x, "type") == "sale_return" || S(x, "type") == "sales_return")
                .Select(x => S(x, "invoiceId")).Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var legacyReturnedRevenue = sales.Where(x => !saleReturnInvoiceIds.Contains(S(x, "id"))).Sum(LegacyReturnedRevenue);
            var returnValue = saleReturns.Sum(InvoiceNetRevenueExTax) + saleReturnTransactions.Sum(ReturnSalesRevenue) + legacyReturnedRevenue;
            var netSales = salesGross - discount - includedSalesTax - returnValue;
            // Android uses invoice returnedQuantities only when there is no linked return journal.
            // Return journals are recognized on their own transaction date, including COGS reversal.
            var grossCogs = sales.Sum(x => saleReturnInvoiceIds.Contains(S(x, "id"))
                ? Math.Max(0d, D(x, "totalCost"))
                : String.Equals(S(x, "status"), "returned", StringComparison.OrdinalIgnoreCase)
                    ? 0d
                    : Math.Max(0d, D(x, "totalCost") - LegacyReturnedCost(x)));
            var cogs = grossCogs - saleReturns.Sum(x => Math.Max(0d, D(x, "totalCost"))) - saleReturnTransactions.Sum(ReturnSalesCost);
            // Daily programming/printing invoices are already part of sales above. This is a
            // disclosure-only metric; never add it a second time to P&L or sales summaries.
            var serviceIncome = sales.Where(x => MoneyMath.B(x, "isProgrammingAndPrintingDailyInvoiceV31") || S(x, "id").StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal)).Sum(InvoiceNetRevenueExTax);

            switch (key)
            {
                case "capital_net_rep":
                {
                    var selected = accounts.Where(x => new[] { "capital", "drawings" }.Contains(S(x, "category")) || new[] { "ACC-CAP-MAIN", "ACC-CAP-ADD", "ACC-CAP-DRAW", "ACC-CAP-RETAINED", "ACC-CAP-DAILY-CLOSING" }.Contains(S(x, "id"))).ToList();
                    var rows = selected.Select(x => Row(S(x, "id"), S(x, "code"), "", S(x, "name"), S(x, "category"), allBalances.ContainsKey(S(x, "id")) ? allBalances[S(x, "id")] : D(x, "openingBalance"))).ToList();
                    rows.Add(Row("period-profit", "NET-PROFIT", from + " → " + to, "صافي ربح الفترة", "نتيجة الفترة", EstimateNetProfit(periodInvoices, operatingTransactions, accountsById, dailyClosings.Where(x => InRange(S(x, "date"), from, to)))));
                    return Result(rows, "يعرض مكونات حقوق الملكية وحركات رأس المال وصافي نتيجة الفترة. الرصيد مستمد من القيود المزدوجة.", Tuple.Create("صافي حقوق الملكية", rows.Sum(x => Parse(x.Total))));
                }
                case "profit_loss":
                {
                    var expenses = ExpenseTotal(operatingTransactions, accountsById);
                    var otherIncome = OtherRevenueTotal(operatingTransactions, accountsById) + DailyClosingSurplus(dailyClosings, from, to);
                    var grossProfit = netSales - cogs;
                    var profit = grossProfit + otherIncome - expenses;
                    var rows = new List<CloudRow>
                    {
                        Row("pl-sales", "4101", from + " → " + to, "إجمالي المبيعات قبل خصم الفاتورة والضريبة", "إيرادات", salesGross),
                        Row("pl-return", "4102", from + " → " + to, "مرتجعات المبيعات بعد استبعاد الضريبة", "مردودات", -returnValue),
                        Row("pl-discount", "4103", from + " → " + to, "خصم الفاتورة المسموح به", "خصم", -discount),
                        Row("pl-tax", "2201", from + " → " + to, "الضريبة المشمولة في السعر", "ضريبة مستحقة", -includedSalesTax),
                        Row("pl-net-sales", "NET-SALES", from + " → " + to, "صافي المبيعات دون الضريبة", "مجموع فرعي", netSales),
                        Row("pl-cogs", "5101", from + " → " + to, "تكلفة البضاعة المباعة بعد عكس تكلفة المرتجعات", "تكلفة", -cogs),
                        Row("pl-gross", "GROSS", from + " → " + to, "مجمل الربح", "مجموع فرعي", grossProfit),
                        Row("pl-services", "SERVICES", from + " → " + to, "خدمات البرمجة والطباعة ضمن فواتير اليوم", "إيضاح دون إضافة مزدوجة", serviceIncome),
                        Row("pl-other", "4104", from + " → " + to, "الإيرادات الأخرى", "إيرادات أخرى", otherIncome),
                        Row("pl-expenses", "EXPENSES", from + " → " + to, "المصروفات التشغيلية واليومية", "مصروفات", -expenses),
                        Row("pl-net", "NET-PROFIT", from + " → " + to, "صافي الربح / الخسارة", "النتيجة النهائية", profit)
                    };
                    return Result(rows, "قائمة الدخل: صافي مبيعات البضائع بعد الخصم والمرتجعات وقبل الضريبة، ناقص تكلفة البضاعة بعد عكس تكلفة المرتجعات، مضافاً إليها الإيرادات الأخرى ثم المصروفات. فاتورة خدمات اليوم تُحتسب مرة واحدة من سجل الفواتير.", Tuple.Create("صافي الربح", profit), Tuple.Create("صافي المبيعات", netSales), Tuple.Create("المصروفات", expenses));
                }
                case "sales_rep":
                case "purchases_rep":
                {
                    var selectedInvoices = key == "sales_rep" ? sales.Concat(saleReturns).ToList() : purchases.Concat(purchaseReturns).ToList();
                    var rows = selectedInvoices.OrderBy(x => S(x, "date")).Select(x => Row(S(x, "id"), S(x, "number", S(x, "id")), S(x, "date"), S(x, "partyName", S(x, "accountName", S(x, "accountId"))), S(x, "kind"),
                        S(x, "kind").Contains("return") ? -D(x, "total") : D(x, "total"), (x["items"] as JArray ?? new JArray()).Count.ToString(CultureInfo.InvariantCulture), S(x, "status"))).ToList();
                    var returnTxs = key == "sales_rep" ? saleReturnTransactions : purchaseReturnTransactions;
                    rows.AddRange(BuildReturnRows(returnTxs, invoices, key == "sales_rep"));
                    rows = rows.OrderBy(x => x.Date).ToList();
                    return Result(rows, key == "sales_rep" ? "سجل فواتير البيع ومعاملات المرتجعات المرتبطة بالفاتورة الأصلية. تظهر فاتورة خدمات اليوم مرة واحدة." : "سجل فواتير الشراء ومعاملات مرتجع المشتريات المرتبطة بالفواتير الأصلية.", Tuple.Create("صافي المبالغ", rows.Sum(x => Parse(x.Total))), Tuple.Create("عدد المستندات", (double)rows.Count));
                }
                case "customers":
                case "suppliers":
                {
                    var category = key == "customers" ? "customer" : "supplier";
                    var rows = new List<CloudRow>();
                    foreach (var account in accounts.Where(x => S(x, "category") == category || S(x, "category") == category + "s"))
                    {
                        var id = S(account, "id"); var ending = allBalances.ContainsKey(id) ? allBalances[id] : D(account, "openingBalance");
                        var movement = PeriodAccountDelta(id, periodTransactions, accountsById);
                        rows.Add(Row(id, S(account, "code"), "", S(account, "name"), category, ending, "", "رصيد الفترة: " + N(movement) + " • أول المدة: " + N(ending - movement)));
                    }
                    rows = rows.OrderByDescending(x => Math.Abs(Parse(x.Total))).ToList();
                    return Result(rows, key == "customers" ? "أرصدة العملاء في نهاية الفترة، مع رصيد أول المدة وصافي حركة الفترة." : "أرصدة الموردين في نهاية الفترة، مع رصيد أول المدة وصافي حركة الفترة.", Tuple.Create("صافي الأرصدة", rows.Sum(x => Parse(x.Total))));
                }
                case "warehouse_statement_rep":
                {
                    var warehouse = (string)store?["defaultWarehouseId"] ?? "WH-MAIN";
                    var rows = products.Select(p =>
                    {
                        var id = S(p, "id");
                        var mv = movements.Where(m => S(m, "productId") == id && S(m, "warehouseId", "WH-MAIN") == warehouse).ToList();
                        // Product.currentQty / warehouseQty is the latest known stock. Rewind
                        // movements posted after the report end to reconstruct the historical end.
                        // This also preserves openingQty for products created before movement logging.
                        var warehouseMap = p["warehouseQty"] as JObject;
                        var latest = warehouseMap != null && warehouseMap[warehouse] != null
                            ? MoneyMath.Safe(warehouseMap[warehouse])
                            : (warehouse == "WH-MAIN" ? D(p, "currentQty") : 0d);
                        var afterPeriod = mv.Where(m => String.CompareOrdinal(ServiceDailyInvoiceEngine.NormalizeDate(S(m, "date")), to) > 0).Sum(m => D(m, "qtyChange"));
                        var end = latest - afterPeriod;
                        var periodDelta = mv.Where(m => InRange(S(m, "date"), from, to)).Sum(m => D(m, "qtyChange"));
                        var opening = end - periodDelta;
                        var incoming = mv.Where(m => InRange(S(m, "date"), from, to) && D(m, "qtyChange") > 0).Sum(m => D(m, "qtyChange"));
                        var outgoing = -mv.Where(m => InRange(S(m, "date"), from, to) && D(m, "qtyChange") < 0).Sum(m => D(m, "qtyChange"));
                        var cost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(p, store, 0d);
                        return Row(id, S(p, "barcode"), "", S(p, "name"), "مخزن " + warehouse, end, "وارد " + N(incoming) + " • منصرف " + N(outgoing), "افتتاحي " + N(opening) + " • تكلفة حالية " + N(end * cost));
                    }).ToList();
                    return Result(rows, "حركة الأصناف بالمخزن الافتراضي: رصيد أول المدة + الوارد - المنصرف. تُحسب القيمة بسعر التكلفة الحالي المتاح.", Tuple.Create("قيمة الكمية", rows.Sum(r => Parse(r.Total))));
                }
                case "products_perf":
                case "sales_by_product_rep":
                case "purchases_by_product_rep":
                {
                    var purchaseMode = key == "purchases_by_product_rep";
                    var kinds = purchaseMode ? new[] { "purchase", "purchase_return" } : new[] { "sale", "sale_return" };
                    var map = new Dictionary<string, double[]>(StringComparer.Ordinal);
                    foreach (var inv in periodInvoices.Where(x => kinds.Contains(S(x, "kind"))))
                    {
                        var sign = S(inv, "kind").EndsWith("return", StringComparison.Ordinal) ? -1d : 1d;
                        foreach (var item in (inv["items"] as JArray ?? new JArray()).OfType<JObject>())
                        {
                            var id = S(item, "productId", S(item, "name")); if (!map.ContainsKey(id)) map[id] = new double[3];
                            var qty = D(item, "qty");
                            map[id][0] += sign * qty;
                            map[id][1] += sign * D(item, "total");
                            map[id][2] += sign * D(item, "cost") * qty;
                        }
                    }
                    var selectedReturnTransactions = purchaseMode ? purchaseReturnTransactions : saleReturnTransactions;
                    foreach (var returnTx in selectedReturnTransactions)
                    {
                        var returnItems = returnTx["returnItems"] as JArray;
                        if (returnItems != null && returnItems.Count > 0)
                        {
                            foreach (var item in returnItems.OfType<JObject>())
                            {
                                var id = S(item, "productId", ""); if (id.Length == 0) continue;
                                if (!map.ContainsKey(id)) map[id] = new double[3];
                                var qty = D(item, "qty");
                                map[id][0] -= qty;
                                map[id][1] -= D(item, "netAmount");
                                map[id][2] -= D(item, "unitCost") * qty;
                            }
                        }
                        else
                        {
                            // Android versions before this desktop extension did not attach returnItems.
                            // Their stock movements still carry return date, product and original invoice id.
                            var returnType = purchaseMode ? "مرتجع شراء" : "مرتجع بيع";
                            foreach (var movement in movements.Where(m => S(m, "docRef") == S(returnTx, "invoiceId") && S(m, "type") == returnType && InRange(S(m, "date"), from, to)))
                            {
                                var id = S(movement, "productId", ""); if (id.Length == 0) continue;
                                if (!map.ContainsKey(id)) map[id] = new double[3];
                                var qty = Math.Abs(D(movement, "qtyChange"));
                                map[id][0] -= qty;
                                var originalInvoice = invoices.FirstOrDefault(x => S(x, "id") == S(returnTx, "invoiceId"));
                                var sourceLines = (originalInvoice?["items"] as JArray ?? new JArray()).OfType<JObject>()
                                    .Where(x => S(x, "productId") == id).ToList();
                                if (sourceLines.Count > 0)
                                {
                                    var originalQty = sourceLines.Sum(x => D(x, "qty"));
                                    var sourceSubtotal = D(originalInvoice, "subtotal");
                                    var discountRatio = sourceSubtotal > 0.000001d
                                        ? Math.Max(0d, sourceSubtotal - D(originalInvoice, "discount")) / sourceSubtotal : 1d;
                                    var sourceValue = sourceLines.Sum(x => D(x, "total"));
                                    if (originalQty > 0.000001d) map[id][1] -= sourceValue / originalQty * qty * discountRatio;
                                    var historicalUnitCost = sourceLines.Sum(x => D(x, "cost") * D(x, "qty")) / Math.Max(originalQty, 0.000001d);
                                    map[id][2] -= historicalUnitCost * qty;
                                }
                                else
                                {
                                    // Composite-item legacy returns can identify component stock
                                    // but not always allocate sales value to the parent line.
                                    // Keep component cost adjustment explicit and avoid current-price guesses.
                                    var product = products.FirstOrDefault(x => S(x, "id") == id);
                                    var unitCost = product == null ? 0d : DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, store, 0d);
                                    map[id][2] -= unitCost * qty;
                                }
                            }
                        }
                    }
                    var rows = map.Select(kv =>
                    {
                        var product = products.FirstOrDefault(x => S(x, "id") == kv.Key);
                        var name = product == null ? kv.Key : S(product, "name", kv.Key);
                        var value = key == "products_perf" ? kv.Value[1] - kv.Value[2] : kv.Value[1];
                        return Row(kv.Key, kv.Key, "", name, key == "purchases_by_product_rep" ? "مشتريات" : "مبيعات", value, N(kv.Value[0]) + " وحدة", "إجمالي البيع/الشراء " + N(kv.Value[1]) + " • التكلفة " + N(kv.Value[2]));
                    }).OrderByDescending(x => Parse(x.Total)).ToList();
                    return Result(rows, key == "products_perf" ? "ترتيب المنتجات حسب الربح التقديري بعد احتساب مردودات البيع والشراء في فترة حدوثها." : key == "sales_by_product_rep" ? "الكميات وقيمة المبيعات الصافية لكل صنف بعد مرتجعات المبيعات." : "الكميات وقيمة المشتريات الصافية لكل صنف بعد مرتجعات المشتريات.", Tuple.Create("الإجمالي", rows.Sum(x => Parse(x.Total))));
                }
                case "low_stock":
                {
                    var defaultMin = Math.Max(0d, D(store, "defaultMinStock"));
                    var rows = products.Where(p => D(p, "currentQty") <= (D(p, "minStock") > 0d ? D(p, "minStock") : defaultMin)).Select(p =>
                    {
                        var qty = D(p, "currentQty"); var min = D(p, "minStock") > 0d ? D(p, "minStock") : defaultMin; var cost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(p, store, 0d);
                        return Row(S(p, "id"), S(p, "barcode"), "", S(p, "name"), "مخزون منخفض", qty, "الحد " + N(min), "مقترح شراء " + N(Math.Max(0, min - qty)) + " • تكلفة التزويد " + N(Math.Max(0, min - qty) * cost));
                    }).OrderBy(x => Parse(x.Total)).ToList();
                    return Result(rows, "الأصناف التي بلغت حد التنبيه أو نزلت عنه. الكمية المقترحة تساوي الحد الأدنى ناقص الرصيد المتاح.", Tuple.Create("عدد الأصناف", (double)rows.Count));
                }
                case "cashboxes_banks_rep":
                {
                    var rows = accounts.Where(x => new[] { "cashbox", "bank", "wallet" }.Contains(S(x, "category"))).Select(x => Row(S(x, "id"), S(x, "code"), "", S(x, "name"), S(x, "category"), allBalances.ContainsKey(S(x, "id")) ? allBalances[S(x, "id")] : D(x, "openingBalance"))).ToList();
                    return Result(rows, "أرصدة الصناديق والبنوك والمحافظ النشطة محسوبة من القيود المزدوجة.", Tuple.Create("إجمالي السيولة", rows.Sum(x => Parse(x.Total))));
                }
                case "expenses_rep":
                {
                    var rows = new List<CloudRow>();
                    foreach (var tx in periodTransactions)
                    foreach (var line in (tx["lines"] as JArray ?? new JArray()).OfType<JObject>())
                    {
                        JObject a; var id = S(line, "accountId");
                        if (!accountsById.TryGetValue(id, out a)) continue;
                        if (S(a, "category") != "expense" && S(a, "category") != "daily_expense") continue;
                        var val = D(line, "debit") - D(line, "credit");
                        if (Math.Abs(val) > 0.0001) rows.Add(Row(S(tx, "id"), S(tx, "docRef"), S(tx, "date"), S(a, "name"), S(tx, "typeLabel", S(tx, "type")), val, "", S(tx, "description")));
                    }
                    return Result(rows, "تفصيل المصروفات حسب حساب المصروف والقيد والبيان خلال الفترة المحددة.", Tuple.Create("إجمالي المصروفات", rows.Sum(x => Parse(x.Total))));
                }
                case "daily_journal_rep":
                {
                    var rows = periodTransactions.OrderBy(x => S(x, "date")).Select(x => Row(S(x, "id"), S(x, "docRef"), S(x, "date"), S(x, "description"), S(x, "typeLabel", S(x, "type")), D(x, "amount"), (x["lines"] as JArray ?? new JArray()).Count.ToString(CultureInfo.InvariantCulture), S(x, "user"))).ToList();
                    return Result(rows, "جميع قيود اليومية المزدوجة في الفترة، مع رقم المرجع والبيان والمستخدم.", Tuple.Create("إجمالي المبالغ", rows.Sum(x => Parse(x.Total))));
                }
                case "cashflow_rep":
                {
                    var liquidIds = new HashSet<string>(accounts.Where(x => new[] { "cashbox", "bank", "wallet" }.Contains(S(x, "category"))).Select(x => S(x, "id")), StringComparer.Ordinal);
                    var rows = new List<CloudRow>(); double opening = 0, closing = 0, inflow = 0, outflow = 0;
                    foreach (var account in accounts.Where(x => liquidIds.Contains(S(x, "id"))))
                    {
                        var id = S(account, "id"); var current = allBalances.ContainsKey(id) ? allBalances[id] : D(account, "openingBalance");
                        var period = PeriodAccountDelta(id, periodTransactions, accountsById); closing += current; opening += current - period;
                        foreach (var tx in periodTransactions)
                        {
                            var lines = tx["lines"] as JArray ?? new JArray();
                            var invertedParty = DoubleEntryAndBalanceEngine.IsInvertedDebitPartyTransaction(tx, accountsById);
                            foreach (var line in lines.OfType<JObject>().Where(x => S(x, "accountId") == id))
                            {
                                var net = DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(account, tx, D(line, "debit"), D(line, "credit"), invertedParty);
                                if (net > 0.005d) inflow += net;
                                else if (net < -0.005d) outflow += Math.Abs(net);
                            }
                        }
                        rows.Add(Row(id, S(account, "code"), "", S(account, "name"), "سيولة", current, "حركة " + N(period)));
                    }
                    rows.Add(Row("cashflow-net", "NET", from + " → " + to, "صافي التدفق النقدي", "التحقق", inflow - outflow, "بداية " + N(opening), "نهاية " + N(closing)));
                    return Result(rows, "حركة حسابات السيولة من القيود المزدوجة. تحقق: رصيد بداية الفترة + صافي التدفق = رصيد نهاية الفترة.", Tuple.Create("رصيد البداية", opening), Tuple.Create("صافي التدفق", inflow - outflow), Tuple.Create("رصيد النهاية", closing));
                }
                case "debt_aging":
                {
                    DateTime asOf;
                    if (!DateTime.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out asOf)) asOf = DateTime.Today;
                    var inactiveInvoiceIds = new HashSet<string>(invoiceSource == null ? new string[0] : invoiceSource.Where(x => x != null && !Active(x)).Select(x => S(x, "id")), StringComparer.Ordinal);
                    var validTransactions = transactionsToDate.Where(x => String.IsNullOrWhiteSpace(S(x, "annualClosingId")) && (String.IsNullOrWhiteSpace(S(x, "invoiceId")) || !inactiveInvoiceIds.Contains(S(x, "invoiceId"))))
                        .OrderBy(x => ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), StringComparer.Ordinal)
                        .ThenBy(x => S(x, "time"), StringComparer.Ordinal).ThenBy(x => D(x, "timestamp")).ToList();
                    var rows = new List<CloudRow>();
                    foreach (var customer in accounts.Where(x => (S(x, "category") == "customer" || S(x, "category") == "customers") && S(x, "id") != "ACC-CUST-CASH"))
                    {
                        var customerId = S(customer, "id");
                        var signedBalance = allBalances.ContainsKey(customerId) ? allBalances[customerId] : D(customer, "openingBalance");
                        var debt = Math.Max(0d, -signedBalance);
                        if (debt <= 0.01d) continue;
                        var lots = new LinkedList<DebtLot>();
                        // Android getAccountLedger suppresses Account.openingBalance when an explicit
                        // opening/opening_balance journal targets this account. Mirror that rule here
                        // so an imported opening journal is never counted twice in FIFO debt aging.
                        var hasExplicitOpening = validTransactions.Any(tx =>
                            (S(tx, "type") == "opening" || S(tx, "type") == "opening_balance") &&
                            (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Any(line => S(line, "accountId") == customerId));
                        var openingBalance = hasExplicitOpening ? 0d : D(customer, "openingBalance");
                        var existingCredit = Math.Max(0d, openingBalance);
                        if (openingBalance < -0.005d)
                        {
                            var openingDate = DateFromToken(customer["createdAt"]);
                            if (openingDate.Length == 0)
                            {
                                var firstInvoice = invoicesToDate.Where(x => S(x, "kind") == "sale" && (S(x, "partyId") == customerId || S(x, "accountId") == customerId) && D(x, "remainingAmount") > 0.005d)
                                    .OrderBy(x => ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), StringComparer.Ordinal).FirstOrDefault();
                                openingDate = firstInvoice == null ? String.Empty : ServiceDailyInvoiceEngine.NormalizeDate(S(firstInvoice, "date"));
                            }
                            lots.AddLast(new DebtLot { Date = openingDate, Amount = Math.Abs(openingBalance) });
                        }
                        foreach (var tx in validTransactions)
                        {
                            var lines = tx["lines"] as JArray ?? new JArray();
                            var invertedParty = DoubleEntryAndBalanceEngine.IsInvertedDebitPartyTransaction(tx, accountsById);
                            var customerLines = lines.OfType<JObject>().Where(line => S(line, "accountId") == customerId).ToList();
                            if (customerLines.Count == 0) continue;
                            var delta = customerLines.Sum(line => DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(customer, tx, D(line, "debit"), D(line, "credit"), invertedParty));
                            if (delta < -0.005d)
                            {
                                var newDebt = -delta;
                                if (existingCredit > 0.005d)
                                {
                                    var offset = Math.Min(existingCredit, newDebt);
                                    existingCredit = Math.Max(0d, existingCredit - offset);
                                    newDebt = Math.Max(0d, newDebt - offset);
                                }
                                if (newDebt > 0.005d) lots.AddLast(new DebtLot { Date = ServiceDailyInvoiceEngine.NormalizeDate(S(tx, "date")), Amount = newDebt });
                            }
                            else if (delta > 0.005d)
                            {
                                var payment = delta;
                                while (payment > 0.005d && lots.Count > 0)
                                {
                                    var first = lots.First.Value;
                                    var consumed = Math.Min(first.Amount, payment);
                                    first.Amount -= consumed; payment -= consumed;
                                    if (first.Amount <= 0.005d) lots.RemoveFirst();
                                }
                                if (payment > 0.005d) existingCredit += payment;
                            }
                        }
                        var lotTotal = lots.Sum(x => x.Amount);
                        if (lotTotal + 0.005d < debt)
                        {
                            var oldestUnpaid = invoicesToDate.Where(x => S(x, "kind") == "sale" && (S(x, "partyId") == customerId || S(x, "accountId") == customerId) && D(x, "remainingAmount") > 0.005d)
                                .OrderBy(x => ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), StringComparer.Ordinal).FirstOrDefault();
                            var residualDate = oldestUnpaid == null ? (lots.Last == null ? String.Empty : lots.Last.Value.Date) : ServiceDailyInvoiceEngine.NormalizeDate(S(oldestUnpaid, "date"));
                            lots.AddLast(new DebtLot { Date = residualDate, Amount = debt - lotTotal });
                        }
                        else if (lotTotal > debt + 0.005d)
                        {
                            var excess = lotTotal - debt;
                            while (excess > 0.005d && lots.Count > 0)
                            {
                                var last = lots.Last.Value;
                                var reduce = Math.Min(last.Amount, excess);
                                last.Amount -= reduce; excess -= reduce;
                                if (last.Amount <= 0.005d) lots.RemoveLast();
                            }
                        }
                        var oldestDate = lots.FirstOrDefault(x => x.Amount > 0.005d && x.Date.Length == 10)?.Date ?? String.Empty;
                        DateTime firstDebtDate;
                        var ageDays = DateTime.TryParseExact(oldestDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out firstDebtDate) ? Math.Max(0, (asOf.Date - firstDebtDate.Date).Days) : 0;
                        var agingBand = oldestDate.Length == 0 ? "تاريخ غير محدد" : ageDays <= 0 ? "حالي" : ageDays <= 30 ? "1–30 يوم" : ageDays <= 60 ? "31–60 يوم" : ageDays <= 90 ? "61–90 يوم" : "أكثر من 90 يوم";
                        rows.Add(Row(customerId, S(customer, "phone"), oldestDate, S(customer, "name"), agingBand, debt, ageDays.ToString(CultureInfo.InvariantCulture) + " يوم", "مدين"));
                    }
                    rows = rows.OrderByDescending(x => Parse(x.Total)).ToList();
                    return Result(rows, "أعمار ديون العملاء كما في " + to + ". يحسب الرصيد من قيود دفتر الأستاذ ثم يوزع الديون والمدفوعات FIFO بالترتيب الزمني، مع ترحيل الرصيد الافتتاحي وأرصدة العملاء الدائنة السابقة.", Tuple.Create("عدد العملاء المدينين", (double)rows.Count), Tuple.Create("إجمالي الديون", rows.Sum(x => Parse(x.Total))));
                }
                case "daily_summary_rep":
                {
                    // The Android daily-summary report is transaction-ledger based. A consolidated
                    // programming/printing invoice therefore contributes through its single journal
                    // transaction, not once as an invoice and again as individual source records.
                    var summaryTransactions = periodTransactions.Where(x =>
                        S(x, "type") != "opening" && S(x, "type") != "opening_balance" &&
                        String.IsNullOrWhiteSpace(S(x, "annualClosingId")))
                        .OrderBy(x => ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), StringComparer.Ordinal)
                        .ThenBy(x => S(x, "time"), StringComparer.Ordinal).ToList();
                    var rows = summaryTransactions.Select(x => Row(S(x, "id"), S(x, "docRef"), S(x, "date"),
                        S(x, "description"), S(x, "typeLabel", S(x, "type")), D(x, "amount"),
                        (x["lines"] as JArray ?? new JArray()).Count.ToString(CultureInfo.InvariantCulture),
                        S(x, "invoiceId").StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal) ? "فاتورة خدمات مجمعة" : S(x, "user"))).ToList();
                    var serviceRecordIds = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var inv in periodInvoices.Where(x => MoneyMath.B(x, "isProgrammingAndPrintingDailyInvoiceV31") || S(x, "id").StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal)))
                        foreach (var item in (inv["items"] as JArray ?? new JArray()).OfType<JObject>())
                            if (!String.IsNullOrWhiteSpace(S(item, "sourceRecordId"))) serviceRecordIds.Add(S(item, "sourceRecordId"));
                    var printPaperCount = printing.Where(x => InRange(S(x, "date"), from, to)).Sum(x => D(x, "paperCount"));
                    return Result(rows, "ملخص الفترة من قيود اليومية الفعلية؛ كل فاتورة (بما فيها فاتورة البرمجة والطباعة المجمعة) تظهر من قيدها مرة واحدة، ولا تُضاف سجلات المصدر بقيم مالية مكررة. عدد أوراق الطباعة: " + printPaperCount.ToString("N0", CultureInfo.InvariantCulture) + ".", Tuple.Create("إجمالي مبالغ القيود", rows.Sum(x => Parse(x.Total))), Tuple.Create("عدد القيود", (double)rows.Count), Tuple.Create("عدد سجلات الخدمة المضمّنة", (double)serviceRecordIds.Count));
                }
                case "balance_sheet":
                {
                    var rows = new List<CloudRow>();
                    foreach (var a in accounts)
                    {
                        var id = S(a, "id"); var value = allBalances.ContainsKey(id) ? allBalances[id] : D(a, "openingBalance");
                        rows.Add(Row(id, S(a, "code"), "", S(a, "name"), S(a, "category"), value));
                    }
                    // Customer receivables are represented as negative balances by the Android
                    // party-balance convention (credit - debit); present their absolute value as
                    // an asset. Drawings remain negative equity and therefore reduce capital.
                    var assets = rows.Where(x => new[] { "cashbox", "bank", "wallet", "inventory", "asset" }.Contains(x.Type)).Sum(x => Parse(x.Total)) +
                        rows.Where(x => x.Type == "customer" || x.Type == "customers").Sum(x => Math.Max(0d, -Parse(x.Total))) +
                        rows.Where(x => x.Type == "supplier" || x.Type == "suppliers").Sum(x => Math.Max(0d, -Parse(x.Total)));
                    var liabilities = rows.Where(x => x.Type == "supplier" || x.Type == "suppliers" || x.Type == "liability").Sum(x => Math.Max(0d, Parse(x.Total)));
                    var equityAccounts = rows.Where(x => x.Type == "capital" || x.Type == "drawings").Sum(x => Parse(x.Total));
                    var pnlInvoices = invoicesToDate;
                    var pnlTransactions = transactionsToDate;
                    var profitToDate = EstimateNetProfit(pnlInvoices, pnlTransactions.Where(x => S(x, "type") != "opening" && S(x, "type") != "opening_balance").ToList(), accountsById, dailyClosings.Where(x => String.CompareOrdinal(ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), to) <= 0));
                    var liabilitiesEquity = liabilities + equityAccounts + profitToDate;
                    var difference = assets - liabilitiesEquity;
                    rows.Add(Row("balance-profit", "NET-PROFIT", to, "صافي ربح متراكم حتى نهاية الفترة", "حقوق الملكية", profitToDate));
                    rows.Add(Row("balance-opening-difference", "OPENING-DIFF", to, "فارق الأرصدة الافتتاحية / غير المصنفة", "فرق يحتاج مراجعة", difference));
                    return Result(rows, "الميزانية في " + to + ": الأصول تشمل السيولة والمخزون وذمم العملاء المدينة، والخصوم تشمل الموردين والالتزامات، وحقوق الملكية تشمل رأس المال والسحوبات وصافي نتيجة النشاط حتى تاريخ التقرير. أي فرق يظهر كسطر صريح للمراجعة، ولا يُخفى.", Tuple.Create("الأصول", assets), Tuple.Create("الخصوم وحقوق الملكية", liabilitiesEquity), Tuple.Create("فارق التوازن", difference));
                }
                default:
                    return Result(new List<CloudRow>(), "مفتاح التقرير غير معروف.", Tuple.Create("عدد السجلات", 0d));
            }
        }

        private static double ReturnSalesRevenue(JObject transaction)
        {
            var lines = transaction?["lines"] as JArray ?? new JArray();
            var amount = lines.OfType<JObject>()
                .Where(x => S(x, "accountId") == "ACC-REV-RET" || S(x, "accountId") == "ACC-REV-SALES")
                .Sum(x => D(x, "debit") - D(x, "credit"));
            return amount > 0d ? amount : Math.Max(0d, D(transaction, "amount"));
        }

        private static double ReturnSalesCost(JObject transaction)
        {
            var lines = transaction?["lines"] as JArray ?? new JArray();
            return lines.OfType<JObject>().Where(x => S(x, "accountId") == "ACC-COST-COGS").Sum(x => D(x, "credit") - D(x, "debit"));
        }

        private static List<CloudRow> BuildReturnRows(IEnumerable<JObject> transactions, IList<JObject> invoices, bool salesMode)
        {
            var result = new List<CloudRow>();
            var invoiceById = (invoices ?? new List<JObject>()).GroupBy(x => S(x, "id")).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            foreach (var tx in transactions ?? Enumerable.Empty<JObject>())
            {
                var invoiceId = S(tx, "invoiceId", "");
                JObject invoice; invoiceById.TryGetValue(invoiceId, out invoice);
                var type = salesMode ? "sale_return" : "purchase_return";
                var amount = D(tx, "amount");
                if (amount <= 0.005d && salesMode) amount = ReturnSalesRevenue(tx);
                result.Add(Row(S(tx, "id"), S(tx, "docRef", "RET-" + S(invoice, "number", invoiceId)), S(tx, "date"),
                    S(invoice, "partyName", S(invoice, "accountName", S(invoice, "partyId", S(tx, "partyId")))), type, -Math.Abs(amount),
                    (tx["returnItems"] as JArray ?? new JArray()).Count.ToString(CultureInfo.InvariantCulture), "مرتجع من " + S(invoice, "number", invoiceId)));
            }
            return result;
        }

        private static double EstimateNetProfit(IList<JObject> invoices, IList<JObject> transactions, IDictionary<string, JObject> accounts, IEnumerable<JObject> dailyClosings = null)
        {
            var saleInvoices = invoices.Where(x => S(x, "kind") == "sale").ToList();
            var sales = saleInvoices.Sum(EffectiveInvoiceSubtotal);
            var discounts = saleInvoices.Sum(x => D(x, "discount"));
            var includedTax = saleInvoices.Where(x => MoneyMath.B(x, "taxIncluded")).Sum(x => Math.Max(0d, D(x, "tax")));
            var returnDocs = invoices.Where(x => S(x, "kind") == "sale_return").ToList();
            var returnTxs = transactions.Where(x => S(x, "type") == "sale_return" || S(x, "type") == "sales_return").ToList();
            var returnIds = new HashSet<string>(returnTxs.Select(x => S(x, "invoiceId")).Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var legacyReturns = saleInvoices.Where(x => !returnIds.Contains(S(x, "id"))).Sum(LegacyReturnedRevenue);
            var returns = returnDocs.Sum(InvoiceNetRevenueExTax) + returnTxs.Sum(ReturnSalesRevenue) + legacyReturns;
            var grossCogs = saleInvoices.Sum(x => returnIds.Contains(S(x, "id")) ? Math.Max(0d, D(x, "totalCost")) :
                String.Equals(S(x, "status"), "returned", StringComparison.OrdinalIgnoreCase) ? 0d : Math.Max(0d, D(x, "totalCost") - LegacyReturnedCost(x)));
            var cogs = grossCogs - returnDocs.Sum(x => Math.Max(0d, D(x, "totalCost"))) - returnTxs.Sum(ReturnSalesCost);
            var other = OtherRevenueTotal(transactions, accounts) + DailyClosingSurplus(dailyClosings, "0001-01-01", "9999-12-31");
            return sales - discounts - includedTax - returns - cogs + other - ExpenseTotal(transactions, accounts);
        }
        private static double ExpenseTotal(IEnumerable<JObject> transactions, IDictionary<string, JObject> accounts)
        {
            var list = (transactions ?? Enumerable.Empty<JObject>()).ToList();
            var hasExpenseLedger = accounts.Values.Any(x => S(x, "category") == "expense" || S(x, "category") == "daily_expense");
            if (!hasExpenseLedger)
                return list.Where(x => S(x, "type") == "expense" || S(x, "type") == "daily_expense").Sum(x => Math.Max(0d, D(x, "amount")));
            double total = 0;
            foreach (var tx in list)
            foreach (var line in (tx["lines"] as JArray ?? new JArray()).OfType<JObject>())
            { JObject a; if (!accounts.TryGetValue(S(line, "accountId"), out a)) continue; if (S(a, "category") == "expense" || S(a, "category") == "daily_expense") total += D(line, "debit") - D(line, "credit"); }
            return total;
        }
        private static double EffectiveInvoiceSubtotal(JObject invoice)
        {
            var subtotal = D(invoice, "subtotal");
            if (subtotal > 0d) return subtotal;
            var items = invoice?["items"] as JArray ?? new JArray();
            var itemTotal = items.OfType<JObject>().Sum(x => Math.Max(0d, D(x, "qty") * D(x, "price") - D(x, "discount")));
            return itemTotal > 0d ? itemTotal : Math.Max(0d, D(invoice, "total"));
        }
        private static double InvoiceRevenueBeforeHeaderDiscount(JObject invoice)
        {
            return EffectiveInvoiceSubtotal(invoice);
        }
        private static double InvoiceNetRevenueExTax(JObject invoice)
        {
            var tax = MoneyMath.B(invoice, "taxIncluded") ? Math.Max(0d, D(invoice, "tax")) : 0d;
            return Math.Max(0d, EffectiveInvoiceSubtotal(invoice) - tax - D(invoice, "discount"));
        }
        private static double LegacyReturnedRevenue(JObject invoice)
        {
            var netSubtotal = InvoiceNetRevenueExTax(invoice);
            if (String.Equals(S(invoice, "status"), "returned", StringComparison.OrdinalIgnoreCase)) return netSubtotal;
            var returned = invoice?["returnedQuantities"] as JObject;
            if (returned == null || returned.Properties().Count() == 0) return 0d;
            var subtotal = EffectiveInvoiceSubtotal(invoice);
            if (subtotal <= 0.000001d) return 0d;
            var netRatio = netSubtotal / subtotal;
            var itemArray = invoice?["items"] as JArray ?? new JArray();
            var qtyByProduct = itemArray.OfType<JObject>().GroupBy(x => S(x, "productId", S(x, "name")), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Sum(x => D(x, "qty")), StringComparer.Ordinal);
            double amount = 0d;
            foreach (var item in itemArray.OfType<JObject>())
            {
                var id = S(item, "productId", S(item, "name"));
                var totalQty = qtyByProduct.ContainsKey(id) ? qtyByProduct[id] : D(item, "qty");
                var returnedQty = returned[id] == null ? 0d : MoneyMath.Safe(returned[id]);
                var lineQty = D(item, "qty");
                var allocatedReturnQty = totalQty > 0.000001d ? returnedQty * lineQty / totalQty : 0d;
                var lineNet = D(item, "total");
                if (lineNet <= 0d) lineNet = Math.Max(0d, lineQty * D(item, "price") - D(item, "discount"));
                var unitNet = lineQty > 0.000001d ? lineNet / lineQty : D(item, "price");
                amount += allocatedReturnQty * unitNet * netRatio;
            }
            return Math.Min(netSubtotal, Math.Max(0d, amount));
        }
        private static double LegacyReturnedCost(JObject invoice)
        {
            if (String.Equals(S(invoice, "status"), "returned", StringComparison.OrdinalIgnoreCase)) return Math.Max(0d, D(invoice, "totalCost"));
            var returned = invoice?["returnedQuantities"] as JObject;
            if (returned == null || returned.Properties().Count() == 0) return 0d;
            var items = invoice?["items"] as JArray ?? new JArray();
            var qtyByProduct = items.OfType<JObject>().GroupBy(x => S(x, "productId", S(x, "name")), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Sum(x => D(x, "qty")), StringComparer.Ordinal);
            double cost = 0d;
            foreach (var item in items.OfType<JObject>())
            {
                var id = S(item, "productId", S(item, "name"));
                var totalQty = qtyByProduct.ContainsKey(id) ? qtyByProduct[id] : D(item, "qty");
                var returnedQty = returned[id] == null ? 0d : MoneyMath.Safe(returned[id]);
                var allocatedQty = totalQty > 0.000001d ? returnedQty * D(item, "qty") / totalQty : 0d;
                cost += allocatedQty * D(item, "cost");
            }
            return Math.Min(Math.Max(0d, D(invoice, "totalCost")), Math.Max(0d, cost));
        }
        private static double DailyClosingSurplus(IEnumerable<JObject> dailyClosings, string from, string to)
        {
            // Android includes positive extra cash and positive closing differences as additional revenue.
            return (dailyClosings ?? Enumerable.Empty<JObject>())
                .Where(x => Active(x) && String.IsNullOrWhiteSpace(S(x, "annualClosingId")) && InRange(S(x, "date"), from, to))
                .Sum(x => Math.Max(0d, D(x, "extraBalance")) + Math.Max(0d, D(x, "differenceAmount")));
        }
        private static double OtherRevenueTotal(IEnumerable<JObject> transactions, IDictionary<string, JObject> accounts)
        {
            var list = (transactions ?? Enumerable.Empty<JObject>()).ToList();
            var hasRevenueLedger = accounts.Values.Any(x => S(x, "category").StartsWith("revenue", StringComparison.Ordinal) && S(x, "category") != "revenue_contra" && S(x, "id") != "ACC-REV-SALES");
            if (!hasRevenueLedger)
                return list.Where(x => S(x, "toAccountId") == "ACC-REV-OTHER").Sum(x => Math.Max(0d, D(x, "amount")));
            double total = 0d;
            foreach (var tx in list)
            foreach (var line in (tx["lines"] as JArray ?? new JArray()).OfType<JObject>())
            {
                JObject account;
                if (!accounts.TryGetValue(S(line, "accountId"), out account)) continue;
                var category = S(account, "category");
                if (!category.StartsWith("revenue", StringComparison.Ordinal) || category == "revenue_contra" || S(account, "id") == "ACC-REV-SALES") continue;
                total += D(line, "credit") - D(line, "debit");
            }
            return total;
        }
        private static double AccountMovement(IEnumerable<JObject> transactions, IDictionary<string, JObject> accounts, string accountId, bool debitPositive)
        {
            double result = 0;
            foreach (var tx in transactions ?? Enumerable.Empty<JObject>())
            foreach (var line in (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(x => S(x, "accountId") == accountId)) result += debitPositive ? D(line, "debit") - D(line, "credit") : D(line, "credit") - D(line, "debit");
            return result;
        }
        private static double PeriodAccountDelta(string accountId, IEnumerable<JObject> transactions, IDictionary<string, JObject> accounts)
        {
            JObject account; if (!accounts.TryGetValue(accountId, out account)) return 0d;
            double result = 0;
            foreach (var tx in transactions ?? Enumerable.Empty<JObject>())
            {
                var lines = tx["lines"] as JArray ?? new JArray();
                var invertedParty = DoubleEntryAndBalanceEngine.IsInvertedDebitPartyTransaction(tx, accounts);
                foreach (var line in lines.OfType<JObject>().Where(x => S(x, "accountId") == accountId))
                    result += DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(account, tx, D(line, "debit"), D(line, "credit"), invertedParty);
            }
            return result;
        }
    }
}
