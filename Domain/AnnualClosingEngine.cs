using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Domain
{
    public sealed class AnnualClosingEstimate
    {
        public int Year { get; set; }
        public double GrossSales { get; set; }
        public double SalesReturns { get; set; }
        public double SalesDiscounts { get; set; }
        public double NetSales { get; set; }
        public double CostOfGoods { get; set; }
        public double SalesProfit { get; set; }
        public double ProgrammingProfit { get; set; }
        public double AdditionalBalanceProfit { get; set; }
        public double TotalRevenue { get; set; }
        public double OperatingExpenses { get; set; }
        public double DailyExpenses { get; set; }
        public double InventoryAdjustments { get; set; }
        public double TotalExpenses { get; set; }
        public double EstimatedNetProfit { get; set; }
        public double InventoryValue { get; set; }
        public double CustomerReceivables { get; set; }
        public double SupplierPayables { get; set; }
        public double SupplierAdvances { get; set; }
        public double CashboxBalance { get; set; }
        public double BankBalance { get; set; }
        public double WalletBalance { get; set; }
        public double TotalLiquidity { get; set; }
        public double NetCapital { get; set; }
        public int InvoiceCount { get; set; }
        public int TransactionCount { get; set; }
        public int ArchivedSalesCount { get; set; }
        public int ArchivedPurchasesCount { get; set; }
        public int ArchivedCreditCount { get; set; }
        public int ArchivedExpensesCount { get; set; }
        public Dictionary<string, double> OpeningBalances { get; set; }
        public Dictionary<string, double> ClosingBalances { get; set; }
        public JArray CarryForwardRows { get; set; }
        public bool CanClose { get; set; }
        public string BlockReason { get; set; }
        public string Warning { get; set; }
    }

    /// <summary>معاينة وحساب إغلاق السنة اعتماداً على محرك تقارير ويندوز وبيانات JSON المحلية.</summary>
    public static class AnnualClosingEngine
    {
        public static int NextEligibleYear(JObject store, JArray annualClosings, JArray invoices, JArray transactions, JArray dailyClosings, DateTime today)
        {
            var closeList = Active(annualClosings).ToList();
            var closedTo = S(store, "closedUpToDate");
            var closedYearFromBoundary = Year(closedTo) ?? 0;
            var closedYear = Math.Max(closedYearFromBoundary, closeList.Select(x => (int?)x["year"]).Where(x => x.HasValue).Select(x => x.Value).DefaultIfEmpty(0).Max());
            var currentYearAlreadyClosed = closeList.Any(x => (int?)x["year"] == today.Year) || closedTo.StartsWith(today.Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            var hasCurrentYearActivity = Active(invoices).Any(x => IsUnclosed(x) && InRange(S(x, "date"), today.Year) ) ||
                Active(transactions).Any(x => IsUnclosed(x) && S(x, "type") != "opening" && S(x, "type") != "opening_balance" && InRange(S(x, "date"), today.Year)) ||
                Active(dailyClosings).Any(x => IsUnclosed(x) && InRange(S(x, "date"), today.Year));
            if (today.Month == 12 && hasCurrentYearActivity && !currentYearAlreadyClosed) return today.Year;
            if (closedYear > 0) return closedYear + 1;
            var years = Active(invoices).Where(IsUnclosed).Select(x => Year(S(x, "date")))
                .Concat(Active(transactions).Where(x => IsUnclosed(x) && S(x, "type") != "opening" && S(x, "type") != "opening_balance").Select(x => Year(S(x, "date"))))
                .Concat(Active(dailyClosings).Where(IsUnclosed).Select(x => Year(S(x, "date"))))
                .Where(x => x.HasValue && x.Value >= 2000 && x.Value <= today.Year - 1).Select(x => x.Value).ToList();
            return today.Month == 12 && hasCurrentYearActivity ? today.Year : (years.Count > 0 ? years.Max() : today.Year - 1);
        }

        public static bool IsMutationDateLocked(string date, string closedUpToDate)
        {
            var boundary = NormalizeDate(closedUpToDate);
            var candidate = NormalizeDate(date);
            return !String.IsNullOrWhiteSpace(boundary) && !String.IsNullOrWhiteSpace(candidate) && String.CompareOrdinal(candidate, boundary) <= 0;
        }

        public static string AvailabilityBlockReason(JObject store, DateTime today)
        {
            if (store != null && store["annualClosingAvailabilityEnabled"] != null && !MoneyMath.B(store, "annualClosingAvailabilityEnabled")) return "تم إيقاف إتاحة الإغلاق السنوي من إعدادات المحل.";
            var mode = S(store, "annualClosingAvailabilityMode", "all_year");
            if (mode == "december_onward" && today.Month < 12) return "الإغلاق السنوي متاح ابتداءً من 1 ديسمبر.";
            if (mode == "specific_date")
            {
                DateTime configured;
                if (!DateTime.TryParseExact(S(store, "annualClosingAvailabilityDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out configured)) return "حدد تاريخ إتاحة صحيحاً للإغلاق السنوي.";
                if (today.Date < configured.Date) return "سيصبح الإغلاق السنوي متاحاً بتاريخ " + configured.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".";
            }
            return null;
        }

        public static AnnualClosingEstimate Estimate(int year, JObject store, JArray annualClosings, JArray invoices, JArray transactions, JArray dailyClosings, JArray accounts, JArray products, JArray stockMovements, DateTime today)
        {
            var result = new AnnualClosingEstimate { Year = year, OpeningBalances = new Dictionary<string, double>(StringComparer.Ordinal), ClosingBalances = new Dictionary<string, double>(StringComparer.Ordinal), CarryForwardRows = new JArray() };
            var reason = AvailabilityBlockReason(store, today);
            if (reason != null) result.BlockReason = reason;
            else if (year < 2000 || year > today.Year || (year == today.Year && today.Month < 12)) result.BlockReason = "السنة المطلوبة غير متاحة للإغلاق بعد.";
            else if (Active(annualClosings).Any(x => (int?)x["year"] == year)) result.BlockReason = "هذه السنة مغلقة مسبقاً.";
            else
            {
                var next = NextEligibleYear(store, annualClosings, invoices, transactions, dailyClosings, today);
                if (year != next) result.BlockReason = "يجب إغلاق السنوات بالتتابع. السنة التالية المتاحة: " + next;
                var closedTo = S(store, "closedUpToDate");
                var from = year.ToString("0000", CultureInfo.InvariantCulture) + "-01-01";
                if (!String.IsNullOrWhiteSpace(closedTo) && String.CompareOrdinal(closedTo, from) >= 0)
                    result.BlockReason = "توجد فترة مالية مغلقة تتداخل مع بداية السنة المطلوبة.";
            }

            var dateFrom = year.ToString("0000", CultureInfo.InvariantCulture) + "-01-01";
            var dateTo = year.ToString("0000", CultureInfo.InvariantCulture) + "-12-31";
            var activeInvoices = Active(invoices).Where(x => IsUnclosed(x) && InRange(S(x, "date"), dateFrom, dateTo)).ToList();
            var activeTransactions = Active(transactions).Where(x => IsUnclosed(x) && InRange(S(x, "date"), dateFrom, dateTo)).ToList();
            result.InvoiceCount = activeInvoices.Count;
            result.TransactionCount = activeTransactions.Count;
            result.ArchivedSalesCount = activeInvoices.Count(x => S(x, "kind") == "sale" || S(x, "kind") == "sale_return");
            result.ArchivedPurchasesCount = activeInvoices.Count(x => S(x, "kind") == "purchase" || S(x, "kind") == "purchase_return");
            result.ArchivedCreditCount = activeInvoices.Count(x => S(x, "paymentMethod") != "cash" || MoneyMath.D(x, "remainingAmount") > 0.005d);
            result.ArchivedExpensesCount = activeTransactions.Count(x => S(x, "type") == "expense" || S(x, "type") == "daily_expense");

            // The same P&L calculation is used by the Reports screen, including linked return
            // transactions and the single consolidated service invoice (never its source rows).
            var accountArray = accounts ?? new JArray();
            var yearInvoices = new JArray(activeInvoices.Select(x => x.DeepClone()));
            var yearTransactions = new JArray(activeTransactions.Select(x => x.DeepClone()));
            var profitLoss = ReportsEngine.Build("profit_loss", dateFrom, dateTo,
                accountArray.OfType<JObject>(), yearTransactions.OfType<JObject>(), yearInvoices.OfType<JObject>(),
                Active(products).ToList(), Active(stockMovements).ToList(), new JObject[0], new JObject[0], store ?? new JObject(), Active(dailyClosings).ToList());
            result.GrossSales = RowValue(profitLoss, "pl-sales");
            result.SalesReturns = Math.Abs(RowValue(profitLoss, "pl-return"));
            result.SalesDiscounts = Math.Abs(RowValue(profitLoss, "pl-discount"));
            result.NetSales = RowValue(profitLoss, "pl-net-sales");
            result.CostOfGoods = Math.Abs(RowValue(profitLoss, "pl-cogs"));
            var grossProfit = RowValue(profitLoss, "pl-gross");
            var programmingInvoices = activeInvoices.Where(x => S(x, "kind") == "sale" && (MoneyMath.B(x, "isProgrammingAndPrintingDailyInvoiceV31") || S(x, "id").StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal))).ToList();
            var programmingInvoiceIds = new HashSet<string>(programmingInvoices.Select(x => S(x, "id")), StringComparer.Ordinal);
            var programmingIncome = programmingInvoices.Sum(x => Math.Max(0d, MoneyMath.D(x, "subtotal") - MoneyMath.D(x, "discount") - (MoneyMath.B(x, "taxIncluded") || MoneyMath.B(x, "isTaxInclusive") ? MoneyMath.D(x, "tax") : 0d)));
            var programmingCost = programmingInvoices.Sum(x => MoneyMath.D(x, "totalCost"));
            var serviceReturnTxs = activeTransactions.Where(x => (S(x, "type") == "sale_return" || S(x, "type") == "sales_return") && programmingInvoiceIds.Contains(S(x, "invoiceId"))).ToList();
            var programmingReturnIncome = serviceReturnTxs.Sum(ReturnSalesRevenue);
            var programmingReturnCost = serviceReturnTxs.Sum(ReturnSalesCost);
            var programmingOther = activeTransactions.Where(x => HasProgrammingRevenue(x, accountArray)).Sum(x => ProgrammingOtherRevenue(x, accountArray));
            result.ProgrammingProfit = programmingIncome - programmingReturnIncome - programmingCost + programmingReturnCost + programmingOther;
            result.SalesProfit = grossProfit - (programmingIncome - programmingReturnIncome - programmingCost + programmingReturnCost);
            result.AdditionalBalanceProfit = RowValue(profitLoss, "pl-other") - programmingOther;
            result.TotalRevenue = result.SalesProfit + result.ProgrammingProfit + result.AdditionalBalanceProfit;
            result.TotalExpenses = Math.Abs(RowValue(profitLoss, "pl-expenses"));
            result.EstimatedNetProfit = RowValue(profitLoss, "pl-net");
            result.DailyExpenses = SumExpenseCategory(activeTransactions, accountArray, "daily_expense");
            result.InventoryAdjustments = activeTransactions.Sum(x => AccountLineDelta(x, "ACC-EXP-INVADJ"));
            result.OperatingExpenses = Math.Max(0d, result.TotalExpenses - result.DailyExpenses - Math.Max(0d, result.InventoryAdjustments));

            // Balances are calculated through the closing date, excluding already-closed years
            // because their ending balances have been carried into account.openingBalance.
            var allActiveAccounts = Active(accounts).Where(AccountActive).ToList();
            var txToDate = Active(transactions).Where(x => IsUnclosed(x) && String.CompareOrdinal(NormalizeDate(S(x, "date")), dateTo) <= 0).ToList();
            var txBefore = txToDate.Where(x => String.CompareOrdinal(NormalizeDate(S(x, "date")), dateFrom) < 0).ToList();
            result.OpeningBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(allActiveAccounts, txBefore);
            result.ClosingBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(allActiveAccounts, txToDate);
            result.CashboxBalance = SumCategory(allActiveAccounts, result.ClosingBalances, "cashbox");
            result.BankBalance = SumCategory(allActiveAccounts, result.ClosingBalances, "bank");
            result.WalletBalance = SumCategory(allActiveAccounts, result.ClosingBalances, "wallet");
            result.TotalLiquidity = result.CashboxBalance + result.BankBalance + result.WalletBalance;
            result.CustomerReceivables = allActiveAccounts.Where(x => S(x, "category") == "customer").Sum(x => NegativeAbs(Balance(result.ClosingBalances, S(x, "id"))));
            result.SupplierPayables = allActiveAccounts.Where(x => S(x, "category") == "supplier").Sum(x => Positive(Balance(result.ClosingBalances, S(x, "id"))));
            result.SupplierAdvances = allActiveAccounts.Where(x => S(x, "category") == "supplier").Sum(x => NegativeAbs(Balance(result.ClosingBalances, S(x, "id"))));

            var productList = Active(products).ToList();
            var movementList = Active(stockMovements).ToList();
            result.InventoryValue = InventoryValueAt(productList, movementList, dateTo, store);
            result.NetCapital = result.TotalLiquidity + result.InventoryValue + result.CustomerReceivables + result.SupplierAdvances - result.SupplierPayables;
            var openingInventory = InventoryValueAt(productList, movementList, DateTime.ParseExact(dateFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), store);
            BuildCarryForwardRows(result, allActiveAccounts, result.InventoryValue, openingInventory);

            var activityDates = activeTransactions.Select(x => NormalizeDate(S(x, "date"))).Concat(activeInvoices.Select(x => NormalizeDate(S(x, "date")))).Where(x => x.Length > 0).Distinct().ToList();
            var closedDays = Active(dailyClosings).Where(x => IsUnclosed(x) && InRange(S(x, "date"), dateFrom, dateTo)).Select(x => NormalizeDate(S(x, "date"))).ToList();
            var missingDays = activityDates.Except(closedDays).Count();
            result.Warning = missingDays > 0 ? "يوجد نشاط في " + missingDays + " يوم/أيام دون إغلاق يومي مسجل؛ راجعها قبل الاعتماد." : "تم احتساب القيود والمرتجعات وفصل فاتورة الخدمات المجمعة مرة واحدة.";
            result.CanClose = String.IsNullOrWhiteSpace(result.BlockReason);
            return result;
        }

        public static JObject BuildRecord(AnnualClosingEstimate estimate, string id, string closedBy, long closedAt)
        {
            if (estimate == null || !estimate.CanClose) throw new InvalidOperationException(estimate == null ? "لا توجد معاينة للإغلاق السنوي." : estimate.BlockReason);
            return new JObject
            {
                ["id"] = id, ["year"] = estimate.Year,
                ["dateFrom"] = estimate.Year.ToString("0000", CultureInfo.InvariantCulture) + "-01-01",
                ["dateTo"] = estimate.Year.ToString("0000", CultureInfo.InvariantCulture) + "-12-31",
                ["closedAt"] = closedAt, ["closedBy"] = closedBy ?? String.Empty,
                ["netProfitOrLoss"] = estimate.EstimatedNetProfit, ["grossSales"] = estimate.GrossSales,
                ["salesReturns"] = estimate.SalesReturns, ["salesDiscounts"] = estimate.SalesDiscounts,
                ["netSales"] = estimate.NetSales, ["cogs"] = estimate.CostOfGoods,
                ["salesProfit"] = estimate.SalesProfit, ["programmingProfit"] = estimate.ProgrammingProfit,
                ["additionalBalanceProfit"] = estimate.AdditionalBalanceProfit, ["totalRevenue"] = estimate.TotalRevenue,
                ["operatingExpenses"] = estimate.OperatingExpenses, ["dailyExpenses"] = estimate.DailyExpenses,
                ["inventoryAdjustments"] = estimate.InventoryAdjustments, ["totalExpenses"] = estimate.TotalExpenses,
                ["inventoryValue"] = estimate.InventoryValue, ["customerReceivables"] = estimate.CustomerReceivables,
                ["supplierPayables"] = estimate.SupplierPayables, ["supplierAdvances"] = estimate.SupplierAdvances,
                ["cashboxBalance"] = estimate.CashboxBalance, ["bankBalance"] = estimate.BankBalance,
                ["walletBalance"] = estimate.WalletBalance, ["totalLiquidity"] = estimate.TotalLiquidity,
                ["netCapital"] = estimate.NetCapital, ["invoiceCount"] = estimate.InvoiceCount, ["transactionCount"] = estimate.TransactionCount,
                ["carryForwardRows"] = estimate.CarryForwardRows ?? new JArray(),
                ["archivedAt"] = closedAt, ["archivedBy"] = closedBy ?? String.Empty,
                ["archivedSalesCount"] = estimate.ArchivedSalesCount, ["archivedPurchasesCount"] = estimate.ArchivedPurchasesCount,
                ["archivedCreditCount"] = estimate.ArchivedCreditCount, ["archivedExpensesCount"] = estimate.ArchivedExpensesCount
            };
        }

        private static void BuildCarryForwardRows(AnnualClosingEstimate estimate, IList<JObject> accounts, double inventoryValue, double openingInventory)
        {
            var categories = new HashSet<string>(new[] { "cashbox", "bank", "wallet", "customer", "supplier" }, StringComparer.Ordinal);
            foreach (var account in accounts.Where(x => categories.Contains(S(x, "category"))))
            {
                var id = S(account, "id");
                var opening = Balance(estimate.OpeningBalances, id);
                var closing = Balance(estimate.ClosingBalances, id);
                estimate.CarryForwardRows.Add(new JObject { ["accountId"] = id, ["category"] = S(account, "category"), ["accountName"] = S(account, "name"), ["openingBalance"] = opening, ["netMovement"] = closing - opening, ["closingBalance"] = closing });
            }
            estimate.CarryForwardRows.Add(new JObject { ["accountId"] = "INVENTORY", ["category"] = "inventory", ["accountName"] = "المخزون", ["openingBalance"] = openingInventory, ["netMovement"] = inventoryValue - openingInventory, ["closingBalance"] = inventoryValue });
        }
        private static double RowValue(ReportResult report, string id) { var row = report == null || report.Rows == null ? null : report.Rows.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.Ordinal)); double value; return row != null && Double.TryParse(row.Total, NumberStyles.Any, CultureInfo.InvariantCulture, out value) ? value : 0d; }
        private static double SumCategory(IEnumerable<JObject> accounts, IDictionary<string, double> balances, string category) { return accounts.Where(x => S(x, "category") == category).Sum(x => Balance(balances, S(x, "id"))); }
        private static double AccountLineDelta(JObject tx, string accountId) { return (tx?["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(x => S(x, "accountId") == accountId).Sum(x => MoneyMath.D(x, "debit") - MoneyMath.D(x, "credit")); }
        private static double ReturnSalesRevenue(JObject tx) { var amount = (tx?["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(x => S(x, "accountId") == "ACC-REV-RET" || S(x, "accountId") == "ACC-REV-SALES").Sum(x => MoneyMath.D(x, "debit") - MoneyMath.D(x, "credit")); return amount > 0.005d ? amount : MoneyMath.D(tx, "amount"); }
        private static double ReturnSalesCost(JObject tx) { return (tx?["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(x => S(x, "accountId") == "ACC-COST-COGS").Sum(x => MoneyMath.D(x, "credit") - MoneyMath.D(x, "debit")); }
        private static double SumExpenseCategory(IEnumerable<JObject> txs, JArray accounts, string category)
        {
            var ids = new HashSet<string>(Active(accounts).Where(x => S(x, "category") == category).Select(x => S(x, "id")), StringComparer.Ordinal);
            return txs.Sum(tx => (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(x => ids.Contains(S(x, "accountId"))).Sum(x => MoneyMath.D(x, "debit") - MoneyMath.D(x, "credit")));
        }
        private static bool HasProgrammingRevenue(JObject tx, JArray accounts)
        {
            var ids = new HashSet<string>(Active(accounts).Where(x => S(x, "category").StartsWith("revenue", StringComparison.Ordinal) && S(x, "category") != "revenue_contra" && S(x, "id") != "ACC-REV-SALES").Select(x => S(x, "id")), StringComparer.Ordinal);
            if (!(tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Any(x => ids.Contains(S(x, "accountId")) && MoneyMath.D(x, "credit") > 0.005d)) return false;
            var lookup = (S(tx, "description") + " " + S(tx, "typeLabel")).ToLowerInvariant();
            return new[] { "برمج", "صيان", "طباعة", "تصوير", "software", "program", "print", "repair" }.Any(lookup.Contains);
        }
        private static double ProgrammingOtherRevenue(JObject tx, JArray accounts)
        {
            var ids = new HashSet<string>(Active(accounts).Where(x => S(x, "category").StartsWith("revenue", StringComparison.Ordinal) && S(x, "category") != "revenue_contra" && S(x, "id") != "ACC-REV-SALES").Select(x => S(x, "id")), StringComparer.Ordinal);
            return (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(x => ids.Contains(S(x, "accountId"))).Sum(x => MoneyMath.D(x, "credit") - MoneyMath.D(x, "debit"));
        }
        private static double InventoryValueAt(IList<JObject> products, IList<JObject> movements, string cutoff, JObject store)
        {
            var value = 0d;
            foreach (var product in products.Where(x => !MoneyMath.B(x, "isComposite")))
            {
                var id = S(product, "id");
                var laterDelta = movements.Where(x => S(x, "productId") == id && String.CompareOrdinal(NormalizeDate(S(x, "date")), cutoff) > 0).Sum(x => MoneyMath.D(x, "qtyChange"));
                var quantityAtCutoff = Math.Max(0d, MoneyMath.D(product, "currentQty") - laterDelta);
                value += quantityAtCutoff * DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, store, 0d);
            }
            return value;
        }
        private static double Balance(IDictionary<string, double> balances, string id) { double value; return balances != null && balances.TryGetValue(id ?? String.Empty, out value) ? value : 0d; }
        private static double Positive(double value) { return value > 0d ? value : 0d; }
        private static double NegativeAbs(double value) { return value < 0d ? Math.Abs(value) : 0d; }
        private static bool AccountActive(JObject x) { return x != null && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && (x["active"] == null || MoneyMath.B(x, "active")); }
        private static IEnumerable<JObject> Active(JArray array) { return (array ?? new JArray()).OfType<JObject>().Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived")); }
        private static bool IsUnclosed(JObject x) { return String.IsNullOrWhiteSpace(S(x, "annualClosingId")); }
        private static string S(JObject o, string key, string fallback = "") { return o == null || o[key] == null || o[key].Type == JTokenType.Null ? fallback : o[key].ToString(); }
        private static int? Year(string date) { var normalized = NormalizeDate(date); int y; return normalized.Length >= 4 && Int32.TryParse(normalized.Substring(0, 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out y) ? (int?)y : null; }
        private static string NormalizeDate(string date) { DateTime parsed; return DateTime.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed) ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : (date ?? String.Empty).Trim(); }
        private static bool InRange(string date, int year) { return InRange(date, year.ToString("0000", CultureInfo.InvariantCulture) + "-01-01", year.ToString("0000", CultureInfo.InvariantCulture) + "-12-31"); }
        private static bool InRange(string date, string from, string to) { var d = NormalizeDate(date); return d.Length > 0 && String.CompareOrdinal(d, from) >= 0 && String.CompareOrdinal(d, to) <= 0; }
    }
}
