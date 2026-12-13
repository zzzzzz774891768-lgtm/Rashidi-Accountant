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
            IEnumerable<JObject> printingSource, JObject store, IEnumerable<JObject> dailyClosingSource = null,
            IEnumerable<JObject> dailyJournalSource = null)
        {
            var from = ServiceDailyInvoiceEngine.NormalizeDate(fromDate);
            var to = ServiceDailyInvoiceEngine.NormalizeDate(toDate);
            if (String.CompareOrdinal(from, to) > 0) { var temp = from; from = to; to = temp; }
            var accounts = (accountSource ?? Enumerable.Empty<JObject>()).Where(x => Active(x) && (x["active"] == null || MoneyMath.B(x, "active"))).ToList();
            var allInvoiceRows = (invoiceSource ?? Enumerable.Empty<JObject>()).Where(x => x != null).ToList();
            var inactiveInvoiceIds = new HashSet<string>(allInvoiceRows.Where(x => !Active(x)).Select(x => S(x, "id")).Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var transactions = (transactionSource ?? Enumerable.Empty<JObject>()).Where(x => Active(x) &&
                String.IsNullOrWhiteSpace(S(x, "annualClosingId")) &&
                !MoneyMath.B(x, "openingBalanceAlreadyCarriedForward") &&
                (String.IsNullOrWhiteSpace(S(x, "invoiceId")) || !inactiveInvoiceIds.Contains(S(x, "invoiceId")))).ToList();
            var invoices = allInvoiceRows.Where(Active).ToList();
            var products = (productSource ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
            var movements = (stockMovementSource ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
            var serviceOrders = (serviceOrderSource ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
            var printing = (printingSource ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
            var dailyClosings = (dailyClosingSource ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
            var dailyJournalEntries = (dailyJournalSource ?? Enumerable.Empty<JObject>()).Where(Active).ToList();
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
                    // Port of Android DoubleEntryAndBalanceEngine.computeCapitalAndNetPositionData.
                    // This is a current financial-position view as-of the selected To date, not a
                    // sum of only capital-account rows. Keep assets and liabilities in separate
                    // columns so a positive balance on a customer account is not misreported as an asset.
                    var liquidity = accounts.Where(x => new[] { "cashbox", "bank", "wallet" }.Contains(S(x, "category")))
                        .Sum(x => allBalances.ContainsKey(S(x, "id")) ? allBalances[S(x, "id")] : D(x, "openingBalance"));
                    double inventoryCost = 0d, inventorySale = 0d;
                    foreach (var product in products.Where(x => !MoneyMath.B(x, "isComposite")))
                    {
                        var qty = D(product, "currentQty");
                        var unitCost = CompositeProductEngine.ResolveCost(product, products, store);
                        inventoryCost += qty * unitCost;
                        inventorySale += qty * D(product, "salePrice");
                    }

                    double customerReceivables = 0d, customerPayables = 0d;
                    int debtorCustomers = 0;
                    foreach (var account in accounts.Where(x => S(x, "category") == "customer"))
                    {
                        var balance = allBalances.ContainsKey(S(account, "id")) ? allBalances[S(account, "id")] : D(account, "openingBalance");
                        if (S(account, "id") == "ACC-CUST-CASH" && Math.Abs(balance) <= 0.005d) continue;
                        if (balance > 0.005d) customerPayables += balance;
                        else if (balance < -0.005d) { customerReceivables += Math.Abs(balance); debtorCustomers++; }
                    }

                    double supplierPayables = 0d, supplierReceivables = 0d;
                    int creditorSuppliers = 0;
                    foreach (var account in accounts.Where(x => S(x, "category") == "supplier"))
                    {
                        var balance = allBalances.ContainsKey(S(account, "id")) ? allBalances[S(account, "id")] : D(account, "openingBalance");
                        if (balance > 0.005d) { supplierPayables += balance; creditorSuppliers++; }
                        else if (balance < -0.005d) supplierReceivables += Math.Abs(balance);
                    }

                    double taxLiabilities = 0d, recoverableTaxAssets = 0d;
                    foreach (var account in accounts.Where(x => S(x, "category") == "liability"))
                    {
                        var balance = allBalances.ContainsKey(S(account, "id")) ? allBalances[S(account, "id")] : D(account, "openingBalance");
                        if (balance > 0.005d) taxLiabilities += balance;
                        else if (balance < -0.005d) recoverableTaxAssets += Math.Abs(balance);
                    }

                    var customCategoryIds = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var category in (store == null ? null : store["customAccountCategories"] as JArray) ?? new JArray())
                    {
                        var categoryObject = category as JObject;
                        var categoryId = categoryObject != null ? S(categoryObject, "id") : category.ToString();
                        if (!String.IsNullOrWhiteSpace(categoryId) && (categoryObject == null || (!MoneyMath.B(categoryObject, "isArchived") && !MoneyMath.B(categoryObject, "isDeleted"))))
                            customCategoryIds.Add(categoryId);
                    }
                    double customAssets = 0d, customLiabilities = 0d;
                    foreach (var account in accounts.Where(x => S(x, "category").StartsWith("custom_", StringComparison.Ordinal) || customCategoryIds.Contains(S(x, "category"))))
                    {
                        var balance = allBalances.ContainsKey(S(account, "id")) ? allBalances[S(account, "id")] : D(account, "openingBalance");
                        if (balance < -0.005d) customAssets += Math.Abs(balance);
                        else if (balance > 0.005d) customLiabilities += balance;
                    }

                    var assets = liquidity + inventoryCost + customerReceivables + supplierReceivables + recoverableTaxAssets + customAssets;
                    var liabilities = supplierPayables + customerPayables + taxLiabilities + customLiabilities;
                    var netPosition = assets - liabilities;
                    var rows = new List<CloudRow>();
                    Action<string, string, double, double, string> addPositionRow = (id, name, assetValue, liabilityValue, details) =>
                    {
                        var row = Row(id, "", to, name, assetValue > 0.005d ? "أصول" : liabilityValue > 0.005d ? "التزامات" : "معلومات", assetValue - liabilityValue, "", details);
                        row.Subtotal = assetValue > 0.005d ? N(assetValue) : "";
                        row.PaidAmount = liabilityValue > 0.005d ? N(liabilityValue) : "";
                        row.RemainingAmount = N(assetValue - liabilityValue);
                        rows.Add(row);
                    };
                    addPositionRow("position-liquidity", "إجمالي السيولة (الصناديق والبنوك والمحافظ)", liquidity, 0d, "أرصدة الحسابات النشطة حتى " + to);
                    addPositionRow("position-inventory-cost", "قيمة المخزون المتاح بالتكلفة", inventoryCost, 0d, "قيمة المخزون بسعر البيع: " + N(inventorySale));
                    addPositionRow("position-customer-debt", "مبالغ مستحقة لنا لدى العملاء", customerReceivables, 0d, "عدد العملاء الذين عليهم رصيد لنا: " + debtorCustomers);
                    addPositionRow("position-supplier-credit", "مبالغ لنا لدى الموردين", supplierReceivables, 0d, "أرصدة مستحقة لنا لدى الموردين");
                    addPositionRow("position-supplier-debt", "مبالغ مستحقة علينا للموردين", 0d, supplierPayables, "عدد الموردين الذين لهم رصيد مستحق: " + creditorSuppliers);
                    addPositionRow("position-customer-credit", "أرصدة مستحقة للعملاء علينا", 0d, customerPayables, "دفعات مقدمة / مبالغ لهم لدى المنشأة");
                    addPositionRow("position-tax", "الضرائب والالتزامات / ضريبة مدخلات مستردة", recoverableTaxAssets, taxLiabilities, "الأصول الضريبية المستردة والالتزامات الضريبية");
                    if (customAssets > 0.005d) addPositionRow("position-custom-assets", "مبالغ لنا ضمن الفئات المخصصة", customAssets, 0d, "أرصدة مستحقة لنا في الفئات المخصصة");
                    if (customLiabilities > 0.005d) addPositionRow("position-custom-liabilities", "مبالغ علينا ضمن الفئات المخصصة", 0d, customLiabilities, "أرصدة مستحقة للغير ضمن الفئات المخصصة");
                    addPositionRow("position-total", "إجمالي ما لنا / إجمالي ما علينا", assets, liabilities, "صافي المركز المالي = الأصول − الالتزامات");
                    addPositionRow("position-net", netPosition >= 0d ? "صافي المركز المالي (لنا)" : "صافي المركز المالي (علينا)", Math.Max(0d, netPosition), Math.Max(0d, -netPosition), "النتيجة الحالية وفق أرصدة القيود حتى " + to);
                    var periodProfit = EstimateNetProfit(periodInvoices, operatingTransactions, accountsById, dailyClosings.Where(x => InRange(S(x, "date"), from, to)));
                    rows.Add(Row("period-profit", "NET-PROFIT", from + " → " + to, "صافي ربح الفترة (إيضاح مستقل)", "نتيجة الفترة", periodProfit, "", "لا يضاف مرة ثانية إلى صافي المركز المالي الحالي."));
                    return Result(rows, "تقرير رأس المال والمركز المالي: السيولة + المخزون بالتكلفة + المبالغ المستحقة لنا لدى العملاء والموردين + الضرائب المستردة + الأرصدة التي لنا ضمن الفئات المخصصة، مطروحاً منها المبالغ المستحقة علينا للموردين والعملاء والضرائب والأرصدة المستحقة للغير. يظهر ربح الفترة في سطر مستقل منعاً للازدواج مع الأرصدة الحالية.",
                        Tuple.Create("إجمالي الأصول / ما لنا", assets), Tuple.Create("إجمالي الالتزامات / ما علينا", liabilities), Tuple.Create("صافي المركز المالي", netPosition), Tuple.Create("قيمة المخزون بسعر البيع", inventorySale));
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
                    var rows = selectedInvoices.OrderBy(x => S(x, "date")).Select(InvoiceReportRow).ToList();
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
                    foreach (var account in accounts.Where(x => (S(x, "category") == category || S(x, "category") == category + "s") &&
                        !(key == "customers" && S(x, "id") == "ACC-CUST-CASH")))
                    {
                        var id = S(account, "id");
                        var ending = allBalances.ContainsKey(id) ? allBalances[id] : D(account, "openingBalance");
                        var movement = PeriodAccountDelta(id, periodTransactions, accountsById);
                        var relatedInvoices = periodInvoices.Where(x => S(x, "partyId") == id || S(x, "accountId") == id).ToList();
                        var invoiced = relatedInvoices.Sum(x => Math.Max(0d, D(x, "total")));
                        var paid = relatedInvoices.Sum(x => Math.Max(0d, D(x, "paidAmount")));
                        var row = Row(id, S(account, "code"), "", S(account, "name"), category, ending, "",
                            "الفواتير " + N(invoiced) + " • المسدد " + N(paid) + " • صافي الحركة " + N(movement) + " • أول المدة " + N(ending - movement));
                        row.Subtotal = N(ending - movement);
                        row.ItemCount = relatedInvoices.Count.ToString(CultureInfo.InvariantCulture);
                        row.PaidAmount = N(paid);
                        row.RemainingAmount = N(ending);
                        rows.Add(row);
                    }
                    rows = rows.OrderByDescending(x => Math.Abs(Parse(x.Total))).ToList();
                    return Result(rows, key == "customers" ? "أرصدة العملاء في نهاية الفترة، مع رصيد أول المدة وصافي حركة الفترة." : "أرصدة الموردين في نهاية الفترة، مع رصيد أول المدة وصافي حركة الفترة.", Tuple.Create("صافي الأرصدة", rows.Sum(x => Parse(x.Total))));
                }
                case "warehouse_statement_rep":
                {
                    var warehouse = (string)store?["defaultWarehouseId"] ?? "WH-MAIN";
                    double totalCostValue = 0d;
                    double totalRetailValue = 0d;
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
                        var cost = CompositeProductEngine.ResolveCost(p, products, store);
                        var costValue = end * cost;
                        var retailValue = end * Math.Max(0d, D(p, "salePrice"));
                        totalCostValue += costValue;
                        totalRetailValue += retailValue;
                        return Row(id, S(p, "barcode"), "", S(p, "name"), "مخزن " + warehouse, end,
                            "وارد " + N(incoming) + " • منصرف " + N(outgoing),
                            "افتتاحي " + N(opening) + " • تكلفة " + N(costValue) + " • قيمة بيع " + N(retailValue));
                    }).ToList();
                    return Result(rows, "حركة أصناف المخزن الافتراضي: رصيد أول المدة + الوارد - المنصرف، مع تقييم الكمية الحالية بسعر التكلفة وسعر البيع.",
                        Tuple.Create("عدد الوحدات", rows.Sum(r => Parse(r.Total))), Tuple.Create("قيمة المخزون بالتكلفة", totalCostValue), Tuple.Create("قيمة المخزون بسعر البيع", totalRetailValue));
                }
                case "products_perf":
                case "sales_by_product_rep":
                case "purchases_by_product_rep":
                {
                    var purchaseMode = key == "purchases_by_product_rep";
                    var saleMode = !purchaseMode;
                    var includedKinds = purchaseMode ? new[] { "purchase" } : new[] { "sale" };
                    var map = new Dictionary<string, double[]>(StringComparer.Ordinal);
                    var linkedReturnIds = new HashSet<string>(transactions
                        .Where(x => (S(x, "type") == "sale_return" || S(x, "type") == "sales_return" || S(x, "type") == "purchase_return") &&
                            !String.IsNullOrWhiteSpace(S(x, "invoiceId")))
                        .Select(x => S(x, "invoiceId")), StringComparer.Ordinal);

                    foreach (var inv in periodInvoices.Where(x => includedKinds.Contains(S(x, "kind"))))
                    {
                        var items = (inv["items"] as JArray ?? new JArray()).OfType<JObject>()
                            .Where(x => !IsServiceReportItem(x)).ToList();
                        var qtyByProduct = items.GroupBy(x => S(x, "productId", S(x, "name")), StringComparer.Ordinal)
                            .ToDictionary(g => g.Key, g => g.Sum(x => Math.Max(0d, D(x, "qty"))), StringComparer.Ordinal);
                        var returned = inv["returnedQuantities"] as JObject;
                        var invoiceHasLinkedReturn = linkedReturnIds.Contains(S(inv, "id"));
                        var itemBase = items.Sum(EffectiveItemLineTotal);
                        var invoiceDiscount = Math.Max(0d, D(inv, "discount"));
                        var discountRatio = itemBase > 0.000001d ? Math.Max(0d, itemBase - invoiceDiscount) / itemBase : 1d;

                        foreach (var item in items)
                        {
                            var id = S(item, "productId", S(item, "name"));
                            if (String.IsNullOrWhiteSpace(id)) continue;
                            double[] values;
                            if (!map.TryGetValue(id, out values)) { values = new double[7]; map[id] = values; }
                            var qty = Math.Max(0d, D(item, "qty"));
                            var itemQtyTotal = qtyByProduct.ContainsKey(id) ? qtyByProduct[id] : qty;
                            var legacyReturnedQty = 0d;
                            if (!invoiceHasLinkedReturn && returned != null && returned[id] != null && itemQtyTotal > 0.000001d)
                                legacyReturnedQty = Math.Min(qty, Math.Max(0d, MoneyMath.Safe(returned[id]) * qty / itemQtyTotal));
                            var netQty = Math.Max(0d, qty - legacyReturnedQty);
                            var lineTotal = EffectiveItemLineTotal(item);
                            var unitNet = qty > 0.000001d ? lineTotal / qty * discountRatio : 0d;
                            var unitCost = Math.Max(0d, D(item, "cost"));
                            var sign = purchaseMode ? 1d : 1d;
                            values[0] += sign * netQty;
                            values[1] += sign * netQty * unitNet;
                            values[2] += sign * netQty * unitCost;
                            values[3] += legacyReturnedQty;
                            values[4] += legacyReturnedQty * unitNet;
                            values[5] += qty;
                            values[6] += qty * unitNet;
                        }
                    }

                    // Older desktop exports may contain standalone return invoice documents rather
                    // than a linked return journal. Keep those documents visible and reverse their
                    // item quantities, values and historical costs exactly once.
                    var standaloneReturnKind = purchaseMode ? "purchase_return" : "sale_return";
                    foreach (var returnInvoice in periodInvoices.Where(x => S(x, "kind") == standaloneReturnKind))
                    {
                        foreach (var item in (returnInvoice["items"] as JArray ?? new JArray()).OfType<JObject>().Where(x => !IsServiceReportItem(x)))
                        {
                            var id = S(item, "productId", S(item, "name"));
                            if (String.IsNullOrWhiteSpace(id)) continue;
                            double[] values; if (!map.TryGetValue(id, out values)) { values = new double[7]; map[id] = values; }
                            var qty = Math.Max(0d, D(item, "qty"));
                            var lineValue = EffectiveItemLineTotal(item);
                            var lineCost = Math.Max(0d, D(item, "cost"));
                            values[0] -= qty;
                            values[1] -= lineValue;
                            values[2] -= lineCost * qty;
                            values[3] += qty;
                            values[4] += lineValue;
                        }
                    }

                    // Android stores returnedQuantities on the original invoice, but a linked return
                    // transaction carries the actual return date. Use return records for the period
                    // whenever available, and only use the invoice snapshot for legacy invoices that
                    // have no linked return journal at all. This avoids counting the same return twice.
                    var selectedReturnTransactions = periodTransactions.Where(x => purchaseMode
                        ? S(x, "type") == "purchase_return"
                        : S(x, "type") == "sale_return" || S(x, "type") == "sales_return").ToList();
                    foreach (var returnTx in selectedReturnTransactions)
                    {
                        var originalId = S(returnTx, "invoiceId");
                        var originalInvoice = invoices.FirstOrDefault(x => S(x, "id") == originalId);
                        var returnItems = returnTx["returnItems"] as JArray;
                        if (returnItems != null && returnItems.Count > 0)
                        {
                            foreach (var item in returnItems.OfType<JObject>().Where(x => !IsServiceReportItem(x)))
                            {
                                var id = S(item, "productId", ""); if (String.IsNullOrWhiteSpace(id)) continue;
                                double[] values; if (!map.TryGetValue(id, out values)) { values = new double[7]; map[id] = values; }
                                var qty = Math.Max(0d, D(item, "qty"));
                                var lineValue = D(item, "netAmount");
                                if (lineValue <= 0.000001d && originalInvoice != null)
                                {
                                    var sourceLines = (originalInvoice["items"] as JArray ?? new JArray()).OfType<JObject>()
                                        .Where(x => S(x, "productId") == id && !IsServiceReportItem(x)).ToList();
                                    var originalQty = sourceLines.Sum(x => D(x, "qty"));
                                    var sourceValue = sourceLines.Sum(EffectiveItemLineTotal);
                                    var ratio = D(originalInvoice, "subtotal") > 0.000001d
                                        ? Math.Max(0d, D(originalInvoice, "subtotal") - D(originalInvoice, "discount")) / D(originalInvoice, "subtotal") : 1d;
                                    if (originalQty > 0.000001d) lineValue = sourceValue / originalQty * qty * ratio;
                                }
                                var unitCost = D(item, "unitCost");
                                if (unitCost <= 0.000001d && originalInvoice != null)
                                {
                                    var sources = (originalInvoice["items"] as JArray ?? new JArray()).OfType<JObject>().Where(x => S(x, "productId") == id).ToList();
                                    var sourceQty = sources.Sum(x => D(x, "qty"));
                                    if (sourceQty > 0.000001d) unitCost = sources.Sum(x => D(x, "cost") * D(x, "qty")) / sourceQty;
                                }
                                var linkedReturnValue = Math.Max(0d, lineValue);
                                values[0] -= qty;
                                values[1] -= linkedReturnValue;
                                values[2] -= Math.Max(0d, unitCost) * qty;
                                values[3] += qty;
                                values[4] += linkedReturnValue;
                            }
                        }
                        else
                        {
                            var returnType = purchaseMode ? "مرتجع شراء" : "مرتجع بيع";
                            foreach (var movement in movements.Where(m => S(m, "docRef") == originalId && S(m, "type") == returnType && InRange(S(m, "date"), from, to)))
                            {
                                var id = S(movement, "productId", ""); if (String.IsNullOrWhiteSpace(id)) continue;
                                double[] values; if (!map.TryGetValue(id, out values)) { values = new double[7]; map[id] = values; }
                                var qty = Math.Abs(D(movement, "qtyChange"));
                                values[0] -= qty;
                                var sourceLines = (originalInvoice?["items"] as JArray ?? new JArray()).OfType<JObject>()
                                    .Where(x => S(x, "productId") == id && !IsServiceReportItem(x)).ToList();
                                if (sourceLines.Count > 0)
                                {
                                    var sourceQty = sourceLines.Sum(x => D(x, "qty"));
                                    var sourceTotal = sourceLines.Sum(EffectiveItemLineTotal);
                                    var invoiceSubtotal = D(originalInvoice, "subtotal");
                                    var ratio = invoiceSubtotal > 0.000001d
                                        ? Math.Max(0d, invoiceSubtotal - D(originalInvoice, "discount")) / invoiceSubtotal : 1d;
                                    var movementReturnValue = sourceQty > 0.000001d ? sourceTotal / sourceQty * qty * ratio : 0d;
                                    values[1] -= movementReturnValue;
                                    values[4] += movementReturnValue;
                                    var historicalUnitCost = sourceLines.Sum(x => D(x, "cost") * D(x, "qty")) / Math.Max(sourceQty, 0.000001d);
                                    values[2] -= historicalUnitCost * qty;
                                }
                                values[3] += qty;
                            }
                        }
                    }

                    var rows = map.Select(kv =>
                    {
                        var product = products.FirstOrDefault(x => S(x, "id") == kv.Key);
                        var name = product == null ? kv.Key : S(product, "name", kv.Key);
                        var value = key == "products_perf" ? kv.Value[1] - kv.Value[2] : kv.Value[1];
                        var margin = kv.Value[1] > 0.000001d ? (value / kv.Value[1]) * 100d : 0d;
                        var reportRow = Row(kv.Key, kv.Key, "", name, purchaseMode ? "مشتريات" : "مبيعات", value,
                            N(kv.Value[0]) + " وحدة", "صافي القيمة " + N(kv.Value[1]) + " • التكلفة " + N(kv.Value[2]) + " • الهامش " + N(margin) + "%");
                        reportRow.UnitName = product == null ? "وحدة" : S(product, "unitName", S(product, "unit", "وحدة"));
                        reportRow.NetQuantity = N(kv.Value[0]);
                        reportRow.ReturnedQuantity = N(kv.Value[3]);
                        reportRow.GrossAmount = N(kv.Value[6]);
                        reportRow.ReturnedAmount = N(kv.Value[4]);
                        return reportRow;
                    }).OrderByDescending(x => Parse(x.Total)).ToList();
                    return Result(rows, key == "products_perf" ? "ربحية الأصناف بعد استبعاد خدمات البرمجة والطباعة واحتساب المرتجعات بتاريخها، مع عرض هامش الربح التقديري." : key == "sales_by_product_rep" ? "كميات وقيمة مبيعات الأصناف بعد المرتجعات، مع استبعاد بنود الخدمات غير المخزنية." : "كميات وقيمة مشتريات الأصناف بعد مرتجعات الشراء، مع استبعاد بنود الخدمات غير المخزنية.", Tuple.Create("إجمالي القيمة", rows.Sum(x => Parse(x.Total))));
                }
                case "low_stock":
                {
                    var defaultMin = Math.Max(0d, D(store, "defaultMinStock"));
                    // Android's low-stock report evaluates the product across all warehouses.
                    var warehouseId = "ALL";
                    var rows = products.Select(p => new
                    {
                        Product = p,
                        Available = CompositeProductEngine.AvailableQuantity(p, products, warehouseId),
                        Minimum = D(p, "minStock") > 0d ? D(p, "minStock") : defaultMin
                    }).Where(x => x.Available <= x.Minimum).Select(x =>
                    {
                        var cost = CompositeProductEngine.ResolveCost(x.Product, products, store);
                        var suggested = Math.Max(1d, (x.Minimum * 2d) - x.Available);
                        return Row(S(x.Product, "id"), S(x.Product, "barcode"), "", S(x.Product, "name"), "مخزون منخفض", x.Available,
                            "الحد " + N(x.Minimum), "مقترح شراء " + N(suggested) + " • تكلفة التزويد " + N(suggested * cost));
                    }).OrderBy(x => Parse(x.Total)).ToList();
                    var suggestedCost = rows.Sum(x => SuggestedRestockCost(x.Status));
                    return Result(rows, "الأصناف التي بلغت الحد الأدنى عبر إجمالي المخازن، مع احتساب الكمية المتاحة للصنف المركب. الكمية المقترحة ترفع الرصيد إلى ضعفي الحد الأدنى على الأقل.", Tuple.Create("عدد الأصناف", (double)rows.Count), Tuple.Create("تكلفة التزويد المقترحة", suggestedCost));
                }
                case "cashboxes_banks_rep":
                {
                    var rows = new List<CloudRow>();
                    double totalOpening = 0d, totalIn = 0d, totalOut = 0d, totalEnding = 0d;
                    foreach (var account in accounts.Where(x => new[] { "cashbox", "bank", "wallet" }.Contains(S(x, "category"))))
                    {
                        var id = S(account, "id");
                        var ending = allBalances.ContainsKey(id) ? allBalances[id] : D(account, "openingBalance");
                        var periodDelta = PeriodAccountDelta(id, periodTransactions, accountsById);
                        var opening = ending - periodDelta;
                        double incoming = 0d, outgoing = 0d;
                        var invertedParty = false;
                        foreach (var tx in periodTransactions)
                        {
                            invertedParty = DoubleEntryAndBalanceEngine.IsInvertedDebitPartyTransaction(tx, accountsById);
                            foreach (var line in (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(x => S(x, "accountId") == id))
                            {
                                var net = DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(account, tx, D(line, "debit"), D(line, "credit"), invertedParty);
                                if (net > 0.005d) incoming += net;
                                else if (net < -0.005d) outgoing += Math.Abs(net);
                            }
                        }
                        rows.Add(new CloudRow { Id = id, Reference = S(account, "code"), Name = S(account, "name"), Type = S(account, "category"),
                            Subtotal = N(opening), PaidAmount = N(incoming), RemainingAmount = N(outgoing), Total = N(ending),
                            Status = "أول المدة " + N(opening) + " • مقبوض " + N(incoming) + " • مدفوع " + N(outgoing) });
                        totalOpening += opening; totalIn += incoming; totalOut += outgoing; totalEnding += ending;
                    }
                    return Result(rows, "أرصدة الصناديق والبنوك والمحافظ في نهاية الفترة، مع رصيد أول المدة والمقبوضات والمدفوعات لكل حساب.",
                        Tuple.Create("رصيد أول المدة", totalOpening), Tuple.Create("المقبوضات", totalIn), Tuple.Create("المدفوعات", totalOut), Tuple.Create("رصيد نهاية الفترة", totalEnding));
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
                    var rows = new List<CloudRow>();
                    var journalEntries = dailyJournalEntries.Where(x => InRange(S(x, "date"), from, to)).ToList();
                    double journalTotal = 0d, journalPaid = 0d, journalUnpaid = 0d;
                    foreach (var entry in journalEntries.OrderBy(x => S(x, "date"), StringComparer.Ordinal).ThenBy(x => S(x, "time"), StringComparer.Ordinal))
                    {
                        var amount = Math.Max(0d, D(entry, "amount"));
                        var paidFlag = MoneyMath.B(entry, "isPaid") || S(entry, "status") == "paid" ||
                            (amount > 0d && D(entry, "paidAmount") >= amount - 0.005d);
                        var paid = paidFlag ? amount : Math.Min(amount, Math.Max(0d, D(entry, "paidAmount")));
                        var unpaid = paidFlag ? 0d : Math.Max(0d, amount - paid);
                        journalTotal += amount; journalPaid += paid; journalUnpaid += unpaid;
                        rows.Add(new CloudRow
                        {
                            Id = S(entry, "id"), Reference = S(entry, "txId", S(entry, "id")), Date = S(entry, "date"),
                            Time = S(entry, "time"), Name = S(entry, "name"), Type = "دفتر يومية",
                            Subtotal = N(amount), Total = N(amount), PaidAmount = N(paid), RemainingAmount = N(unpaid),
                            Status = (paidFlag ? "مسدد" : paid > 0d ? "مسدد جزئياً" : "غير مسدد") + " • " + S(entry, "details", S(entry, "notes")),
                            InvoiceReference = S(entry, "txId"), RawJson = entry.ToString(Newtonsoft.Json.Formatting.None)
                        });
                    }
                    var transactionRows = periodTransactions.OrderBy(x => S(x, "date"), StringComparer.Ordinal).Select(x => new CloudRow
                    {
                        Id = S(x, "id"), Reference = S(x, "docRef"), Date = S(x, "date"), Name = S(x, "description"),
                        Type = "قيد محاسبي: " + S(x, "typeLabel", S(x, "type")), Total = N(D(x, "amount")),
                        ItemCount = (x["lines"] as JArray ?? new JArray()).Count.ToString(CultureInfo.InvariantCulture),
                        Status = S(x, "user"), InvoiceReference = S(x, "invoiceId"), RawJson = x.ToString(Newtonsoft.Json.Formatting.None)
                    }).ToList();
                    rows.AddRange(transactionRows);
                    rows = rows.OrderBy(x => x.Date, StringComparer.Ordinal).ThenBy(x => x.Time, StringComparer.Ordinal).ToList();
                    return Result(rows, "يجمع التقرير سجلات دفتر اليومية المسددة وغير المسددة وفق نموذج Android، ويعرض القيود المحاسبية المزدوجة في صفوف مستقلة موسومة بوضوح. لا تخلط مؤشرات دفتر اليومية مع مبالغ القيود لتجنب جمع مصادر مختلفة.",
                        Tuple.Create("إجمالي دفتر اليومية", journalTotal), Tuple.Create("المسدد", journalPaid),
                        Tuple.Create("غير المسدد", journalUnpaid), Tuple.Create("عدد القيود المحاسبية", (double)transactionRows.Count));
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
                    var flowRow = Row("cashflow-net", "NET", from + " → " + to, "صافي التدفق النقدي", "التحقق", inflow - outflow,
                        "دخول " + N(inflow) + " • خروج " + N(outflow), "بداية " + N(opening) + " • نهاية " + N(closing));
                    flowRow.Subtotal = N(opening);
                    flowRow.PaidAmount = N(inflow);
                    flowRow.RemainingAmount = N(outflow);
                    flowRow.Total = N(closing);
                    rows.Add(flowRow);
                    return Result(rows, "حركة حسابات السيولة من القيود المزدوجة. تحقق: رصيد بداية الفترة + التدفقات الداخلة − التدفقات الخارجة = رصيد نهاية الفترة. صافي التدفق يساوي الداخل ناقص الخارج.",
                        Tuple.Create("رصيد البداية", opening), Tuple.Create("التدفقات الداخلة", inflow), Tuple.Create("التدفقات الخارجة", outflow), Tuple.Create("رصيد النهاية", closing));
                }
                case "debt_aging":
                {
                    DateTime asOf;
                    if (!DateTime.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out asOf)) asOf = DateTime.Today;
                    var validTransactions = transactionsToDate
                        .OrderBy(x => ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), StringComparer.Ordinal)
                        .ThenBy(x => S(x, "time"), StringComparer.Ordinal).ThenBy(x => D(x, "timestamp")).ToList();
                    var rows = new List<CloudRow>();
                    foreach (var party in accounts.Where(x =>
                        (S(x, "category") == "customer" || S(x, "category") == "customers" ||
                         S(x, "category") == "supplier" || S(x, "category") == "suppliers") &&
                        S(x, "id") != "ACC-CUST-CASH"))
                    {
                        var category = S(party, "category");
                        var isCustomer = category == "customer" || category == "customers";
                        var partyId = S(party, "id");
                        var signedBalance = allBalances.ContainsKey(partyId) ? allBalances[partyId] : D(party, "openingBalance");
                        var debt = isCustomer ? Math.Max(0d, -signedBalance) : Math.Max(0d, signedBalance);
                        if (debt <= 0.01d) continue;
                        var lots = new LinkedList<DebtLot>();
                        // Suppress the account's cached opening balance when an explicit opening
                        // journal already targets it. That journal itself will be included below.
                        var hasExplicitOpening = validTransactions.Any(tx =>
                            (S(tx, "type") == "opening" || S(tx, "type") == "opening_balance") &&
                            (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Any(line => S(line, "accountId") == partyId));
                        var openingBalance = hasExplicitOpening ? 0d : D(party, "openingBalance");
                        var openingDebt = isCustomer ? Math.Max(0d, -openingBalance) : Math.Max(0d, openingBalance);
                        var existingCredit = isCustomer ? Math.Max(0d, openingBalance) : Math.Max(0d, -openingBalance);
                        if (openingDebt > 0.005d)
                        {
                            var openingDate = DateFromToken(party["createdAt"]);
                            if (openingDate.Length == 0)
                            {
                                var expectedKind = isCustomer ? "sale" : "purchase";
                                var firstInvoice = invoicesToDate.Where(x => S(x, "kind") == expectedKind &&
                                    (S(x, "partyId") == partyId || S(x, "accountId") == partyId) && D(x, "remainingAmount") > 0.005d)
                                    .OrderBy(x => ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), StringComparer.Ordinal).FirstOrDefault();
                                openingDate = firstInvoice == null ? String.Empty : ServiceDailyInvoiceEngine.NormalizeDate(S(firstInvoice, "date"));
                            }
                            lots.AddLast(new DebtLot { Date = openingDate, Amount = openingDebt });
                        }
                        foreach (var tx in validTransactions)
                        {
                            var lines = tx["lines"] as JArray ?? new JArray();
                            var invertedParty = DoubleEntryAndBalanceEngine.IsInvertedDebitPartyTransaction(tx, accountsById);
                            var partyLines = lines.OfType<JObject>().Where(line => S(line, "accountId") == partyId).ToList();
                            if (partyLines.Count == 0) continue;
                            var signedDelta = partyLines.Sum(line => DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(party, tx,
                                D(line, "debit"), D(line, "credit"), invertedParty));
                            // Customer debt grows when the party credit-minus-debit balance falls;
                            // supplier payable grows when the normal credit balance rises.
                            var debtChange = isCustomer ? -signedDelta : signedDelta;
                            if (debtChange > 0.005d)
                            {
                                var newDebt = debtChange;
                                if (existingCredit > 0.005d)
                                {
                                    var offset = Math.Min(existingCredit, newDebt);
                                    existingCredit = Math.Max(0d, existingCredit - offset);
                                    newDebt = Math.Max(0d, newDebt - offset);
                                }
                                if (newDebt > 0.005d)
                                    lots.AddLast(new DebtLot { Date = ServiceDailyInvoiceEngine.NormalizeDate(S(tx, "date")), Amount = newDebt });
                            }
                            else if (debtChange < -0.005d)
                            {
                                var payment = -debtChange;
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
                            var expectedKind = isCustomer ? "sale" : "purchase";
                            var oldestInvoice = invoicesToDate.Where(x => S(x, "kind") == expectedKind &&
                                (S(x, "partyId") == partyId || S(x, "accountId") == partyId) && D(x, "remainingAmount") > 0.005d)
                                .OrderBy(x => ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), StringComparer.Ordinal).FirstOrDefault();
                            var residualDate = oldestInvoice == null ? (lots.Last == null ? String.Empty : lots.Last.Value.Date) : ServiceDailyInvoiceEngine.NormalizeDate(S(oldestInvoice, "date"));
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
                        var openLots = lots.Where(x => x.Amount > 0.005d).ToList();
                        var oldestDate = openLots.FirstOrDefault(x => x.Date.Length == 10)?.Date ?? String.Empty;
                        double age0To30 = 0d, age31To60 = 0d, age61To90 = 0d, ageOver90 = 0d, unknownAge = 0d;
                        foreach (var lot in openLots)
                        {
                            DateTime lotDate;
                            if (!DateTime.TryParseExact(lot.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out lotDate))
                            {
                                unknownAge += lot.Amount;
                                continue;
                            }
                            var lotAge = Math.Max(0, (asOf.Date - lotDate.Date).Days);
                            if (lotAge <= 30) age0To30 += lot.Amount;
                            else if (lotAge <= 60) age31To60 += lot.Amount;
                            else if (lotAge <= 90) age61To90 += lot.Amount;
                            else ageOver90 += lot.Amount;
                        }
                        DateTime firstDebtDate;
                        var ageDays = DateTime.TryParseExact(oldestDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out firstDebtDate)
                            ? Math.Max(0, (asOf.Date - firstDebtDate.Date).Days) : 0;
                        var agingBreakdown = "0–30: " + N(age0To30) + " • 31–60: " + N(age31To60) +
                            " • 61–90: " + N(age61To90) + " • أكثر من 90: " + N(ageOver90) +
                            (unknownAge > 0.005d ? " • تاريخ غير محدد: " + N(unknownAge) : String.Empty);
                        rows.Add(Row(partyId, S(party, "phone"), oldestDate, S(party, "name"), isCustomer ? "مبالغ لنا لدى العميل" : "مبالغ علينا للمورد", debt,
                            ageDays.ToString(CultureInfo.InvariantCulture) + " يوم", agingBreakdown + (isCustomer ? " • مستحق لنا على العميل" : " • مستحق للمورد لدينا")));
                    }
                    rows = rows.OrderByDescending(x => Parse(x.Total)).ToList();
                    var customerDebtTotal = rows.Where(x => x.Type == "مبالغ لنا لدى العميل").Sum(x => Parse(x.Total));
                    var supplierDebtTotal = rows.Where(x => x.Type == "مبالغ علينا للمورد").Sum(x => Parse(x.Total));
                    return Result(rows, "أعمار المبالغ المستحقة كما في " + to + ". يشمل التقرير المبالغ المستحقة لنا لدى العملاء والمبالغ المستحقة للموردين لدينا، ويوزع كل رصيد على الحركات والمدفوعات FIFO مع معالجة الرصيد الافتتاحي وعدم تكرار قيد الافتتاح.",
                        Tuple.Create("مبالغ لنا لدى العملاء", customerDebtTotal), Tuple.Create("مبالغ علينا للموردين", supplierDebtTotal), Tuple.Create("عدد الحسابات ذات المبالغ المستحقة", (double)rows.Count));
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
                    var rows = summaryTransactions.Select(x => new CloudRow
                    {
                        Id = S(x, "id"), Reference = S(x, "docRef"), Date = S(x, "date"),
                        Name = S(x, "description"), Type = S(x, "typeLabel", S(x, "type")), Total = N(D(x, "amount")),
                        ItemCount = (x["lines"] as JArray ?? new JArray()).Count.ToString(CultureInfo.InvariantCulture),
                        Status = S(x, "invoiceId").StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal) ? "فاتورة خدمات مجمعة" : S(x, "user"),
                        InvoiceReference = S(x, "invoiceId"), RawJson = x.ToString(Newtonsoft.Json.Formatting.None)
                    }).ToList();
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
                    var customCategoryIdsForBalance = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var category in (store == null ? null : store["customAccountCategories"] as JArray) ?? new JArray())
                    {
                        var categoryObject = category as JObject;
                        var categoryId = categoryObject != null ? S(categoryObject, "id") : category.ToString();
                        if (!String.IsNullOrWhiteSpace(categoryId) && (categoryObject == null || (!MoneyMath.B(categoryObject, "isArchived") && !MoneyMath.B(categoryObject, "isDeleted"))))
                            customCategoryIdsForBalance.Add(categoryId);
                    }
                    var customBalanceRows = rows.Where(x => x.Type.StartsWith("custom_", StringComparison.Ordinal) || customCategoryIdsForBalance.Contains(x.Type)).ToList();
                    var liabilityRows = rows.Where(x => x.Type == "liability").ToList();
                    var taxRecoverable = liabilityRows.Sum(x => Math.Max(0d, -Parse(x.Total)));
                    var customAssets = customBalanceRows.Sum(x => Math.Max(0d, -Parse(x.Total)));
                    var customLiabilities = customBalanceRows.Sum(x => Math.Max(0d, Parse(x.Total)));
                    var assets = rows.Where(x => new[] { "cashbox", "bank", "wallet", "inventory", "asset" }.Contains(x.Type)).Sum(x => Parse(x.Total)) +
                        rows.Where(x => x.Type == "customer" || x.Type == "customers").Sum(x => Math.Max(0d, -Parse(x.Total))) +
                        rows.Where(x => x.Type == "supplier" || x.Type == "suppliers").Sum(x => Math.Max(0d, -Parse(x.Total))) + taxRecoverable + customAssets;
                    var liabilities = rows.Where(x => x.Type == "supplier" || x.Type == "suppliers" || x.Type == "liability").Sum(x => Math.Max(0d, Parse(x.Total))) +
                        rows.Where(x => x.Type == "customer" || x.Type == "customers").Sum(x => Math.Max(0d, Parse(x.Total))) + customLiabilities;
                    var equityAccounts = rows.Where(x => x.Type == "capital" || x.Type == "drawings").Sum(x => Parse(x.Total));
                    var pnlInvoices = invoicesToDate;
                    var pnlTransactions = transactionsToDate;
                    var profitToDate = EstimateNetProfit(pnlInvoices, pnlTransactions.Where(x => S(x, "type") != "opening" && S(x, "type") != "opening_balance").ToList(), accountsById, dailyClosings.Where(x => String.CompareOrdinal(ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), to) <= 0));
                    var liabilitiesEquity = liabilities + equityAccounts + profitToDate;
                    var difference = assets - liabilitiesEquity;
                    if (taxRecoverable > 0.005d) rows.Add(Row("balance-tax-recoverable", "TAX-ASSET", to, "ضرائب / أرصدة ضريبية مستردة", "أصول", taxRecoverable));
                    if (customAssets > 0.005d) rows.Add(Row("balance-custom-assets", "CUSTOM-ASSET", to, "أصول الفئات المخصصة", "أصول", customAssets));
                    if (customLiabilities > 0.005d) rows.Add(Row("balance-custom-liabilities", "CUSTOM-LIAB", to, "التزامات الفئات المخصصة", "التزامات", customLiabilities));
                    rows.Add(Row("balance-assets-total", "TOTAL-ASSETS", to, "إجمالي الأصول", "إجمالي", assets));
                    rows.Add(Row("balance-liabilities-total", "TOTAL-LIABILITIES", to, "إجمالي الخصوم", "إجمالي", liabilities));
                    rows.Add(Row("balance-equity-total", "TOTAL-EQUITY", to, "حقوق الملكية وصافي الربح", "إجمالي", equityAccounts + profitToDate));
                    rows.Add(Row("balance-profit", "NET-PROFIT", to, "صافي ربح متراكم حتى نهاية الفترة", "حقوق الملكية", profitToDate));
                    rows.Add(Row("balance-opening-difference", "OPENING-DIFF", to, "فارق الأرصدة الافتتاحية / غير المصنفة", "فرق يحتاج مراجعة", difference));
                    return Result(rows, "الميزانية في " + to + ": الأصول تشمل السيولة والمخزون والمبالغ المستحقة لنا لدى العملاء والموردين؛ والخصوم تشمل المبالغ المستحقة علينا للموردين والالتزامات والدفعات المقدمة المستحقة للعملاء، وحقوق الملكية تشمل رأس المال والسحوبات وصافي نتيجة النشاط حتى تاريخ التقرير. أي فرق يظهر صراحةً للمراجعة.", Tuple.Create("الأصول", assets), Tuple.Create("الخصوم وحقوق الملكية", liabilitiesEquity), Tuple.Create("فارق التوازن", difference));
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

        private static CloudRow InvoiceReportRow(JObject invoice)
        {
            var items = invoice?["items"] as JArray ?? new JArray();
            var kind = S(invoice, "kind");
            var isReturn = kind.IndexOf("return", StringComparison.OrdinalIgnoreCase) >= 0;
            var sign = isReturn ? -1d : 1d;
            return new CloudRow
            {
                Id = S(invoice, "id"),
                Reference = S(invoice, "number", S(invoice, "id")),
                Date = S(invoice, "date"),
                Name = S(invoice, "partyName", S(invoice, "accountName", S(invoice, "accountId"))),
                Type = kind,
                PaymentMethod = S(invoice, "paymentMethod"),
                ItemCount = items.Count.ToString(CultureInfo.InvariantCulture),
                Quantity = N(items.OfType<JObject>().Sum(x => D(x, "qty"))),
                Subtotal = N(sign * D(invoice, "subtotal")),
                Discount = N(sign * D(invoice, "discount")),
                Tax = N(sign * D(invoice, "tax")),
                Total = N(sign * D(invoice, "total")),
                PaidAmount = N(sign * D(invoice, "paidAmount")),
                RemainingAmount = N(sign * D(invoice, "remainingAmount")),
                Status = S(invoice, "status"),
                InvoiceReference = S(invoice, "id"),
                RawJson = invoice.ToString(Newtonsoft.Json.Formatting.None)
            };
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
                result.Add(new CloudRow
                {
                    Id = S(tx, "id"), Reference = S(tx, "docRef", "RET-" + S(invoice, "number", invoiceId)), Date = S(tx, "date"),
                    Name = S(invoice, "partyName", S(invoice, "accountName", S(invoice, "partyId", S(tx, "partyId")))), Type = type,
                    ItemCount = (tx["returnItems"] as JArray ?? new JArray()).Count.ToString(CultureInfo.InvariantCulture),
                    Total = N(-Math.Abs(amount)), Status = "مرتجع من " + S(invoice, "number", invoiceId),
                    InvoiceReference = invoiceId, RawJson = tx.ToString(Newtonsoft.Json.Formatting.None)
                });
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
        private static bool IsServiceReportItem(JObject item)
        {
            var sourceType = S(item, "sourceType");
            var productId = S(item, "productId");
            return String.Equals(sourceType, "service_order", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(sourceType, "printing_copy", StringComparison.OrdinalIgnoreCase) ||
                productId.StartsWith("SRV-ITEM-", StringComparison.OrdinalIgnoreCase) ||
                productId.StartsWith("PRN-ITEM-", StringComparison.OrdinalIgnoreCase);
        }

        private static double EffectiveItemLineTotal(JObject item)
        {
            var total = D(item, "total");
            if (total > 0d) return total;
            return Math.Max(0d, D(item, "qty") * D(item, "price") - D(item, "discount"));
        }

        private static double SuggestedRestockCost(string status)
        {
            if (String.IsNullOrWhiteSpace(status)) return 0d;
            var marker = "تكلفة التزويد ";
            var index = status.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0) return 0d;
            var value = status.Substring(index + marker.Length).Trim();
            double parsed;
            return Double.TryParse(value.Replace(",", String.Empty), NumberStyles.Any, CultureInfo.InvariantCulture, out parsed) ? parsed : 0d;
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
