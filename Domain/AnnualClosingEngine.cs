using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Models;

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
            var closedTo = NormalizeDateStrict(S(store, "closedUpToDate"));
            var closedYearFromBoundary = Year(closedTo) ?? 0;
            var closedYear = Math.Max(closedYearFromBoundary, closeList.Select(x => SafeYearToken(x["year"])).Where(x => x.HasValue).Select(x => x.Value).DefaultIfEmpty(0).Max());
            var currentYearAlreadyClosed = closeList.Any(x => SafeYearToken(x["year"]) == today.Year) || closedTo.StartsWith(today.Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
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
            var boundary = NormalizeDateStrict(closedUpToDate);
            if (boundary.Length != 10) return false;
            var candidate = NormalizeDateStrict(date);
            // Fail closed: malformed or missing mutation dates must not bypass a closed period.
            if (candidate.Length != 10) return true;
            return String.CompareOrdinal(candidate, boundary) <= 0;
        }

        private static string NormalizeDateStrict(string date)
        {
            return ServiceDailyInvoiceEngine.NormalizeDateStrict(date);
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

        public static AnnualClosingEstimate Estimate(int year, JObject store, JArray annualClosings, JArray invoices, JArray transactions, JArray dailyClosings, JArray accounts, JArray products, JArray stockMovements, JArray stockAdjustments, DateTime today)
        {
            var result = new AnnualClosingEstimate { Year = year, OpeningBalances = new Dictionary<string, double>(StringComparer.Ordinal), ClosingBalances = new Dictionary<string, double>(StringComparer.Ordinal), CarryForwardRows = new JArray() };
            if (year < 2000 || year > today.Year || (year == today.Year && today.Month < 12))
            {
                result.BlockReason = "السنة المطلوبة غير متاحة للإغلاق أو خارج النطاق المدعوم.";
                result.CanClose = false;
                return result;
            }
            var reason = AvailabilityBlockReason(store, today);
            if (reason != null) result.BlockReason = reason;
            else if (Active(annualClosings).Any(x => SafeYearToken(x["year"]) == year)) result.BlockReason = "هذه السنة مغلقة مسبقاً.";
            else
            {
                var next = NextEligibleYear(store, annualClosings, invoices, transactions, dailyClosings, today);
                if (year != next) result.BlockReason = "يجب إغلاق السنوات بالتتابع. السنة التالية المتاحة: " + next;
                var closedTo = NormalizeDateStrict(S(store, "closedUpToDate"));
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
            // ReportsEngine performs its own period filtering. Pass the complete source collections
            // so it can identify return documents/journals linked across financial years.
            // The previous year-only DeepClone arrays hid those cross-period links and doubled returns.
            var allInvoiceRows = Active(invoices).ToList();
            var allTransactionRows = Active(transactions).ToList();
            var profitLoss = ReportsEngine.Build("profit_loss", dateFrom, dateTo,
                accountArray.OfType<JObject>(), allTransactionRows, allInvoiceRows,
                NonDeleted(products).Where(x => !MoneyMath.B(x, "isComposite")).ToList(), NonDeleted(stockMovements).ToList(), new JObject[0], new JObject[0], store ?? new JObject(), Active(dailyClosings).ToList());
            result.GrossSales = RowValue(profitLoss, "pl-sales");
            result.SalesReturns = Math.Abs(RowValue(profitLoss, "pl-return"));
            result.SalesDiscounts = Math.Abs(RowValue(profitLoss, "pl-discount"));
            result.NetSales = RowValue(profitLoss, "pl-net-sales");
            result.CostOfGoods = Math.Abs(RowValue(profitLoss, "pl-cogs"));
            var grossProfit = RowValue(profitLoss, "pl-gross");
            var programmingInvoices = activeInvoices.Where(x => S(x, "kind") == "sale" && (MoneyMath.B(x, "isProgrammingAndPrintingDailyInvoiceV31") || S(x, "id").StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal))).ToList();
            var programmingInvoiceIds = new HashSet<string>(allInvoiceRows.Where(x => x != null && !MoneyMath.B(x, "isDeleted") && S(x, "kind") == "sale" && (MoneyMath.B(x, "isProgrammingAndPrintingDailyInvoiceV31") || S(x, "id").StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal))).Select(x => S(x, "id")), StringComparer.Ordinal);
            var programmingIncome = programmingInvoices.Sum(x => Math.Max(0d, MoneyMath.D(x, "subtotal") - MoneyMath.D(x, "discount") - (MoneyMath.B(x, "taxIncluded") || MoneyMath.B(x, "isTaxInclusive") ? MoneyMath.D(x, "tax") : 0d)));
            var programmingCost = programmingInvoices.Sum(x => MoneyMath.D(x, "totalCost"));
            var serviceReturnTxs = activeTransactions.Where(x => (S(x, "type") == "sale_return" || S(x, "type") == "sales_return") && programmingInvoiceIds.Contains(S(x, "invoiceId"))).ToList();
            var programmingReturnIncome = serviceReturnTxs.Sum(ReturnSalesRevenue);
            var programmingReturnCost = serviceReturnTxs.Sum(ReturnSalesCost);
            var revenueAccountIds = new HashSet<string>(NonDeleted(accountArray).Where(x => S(x, "category").StartsWith("revenue", StringComparison.Ordinal) && S(x, "category") != "revenue_contra" && S(x, "id") != "ACC-REV-SALES").Select(x => S(x, "id")), StringComparer.Ordinal);
            var programmingOther = activeTransactions.Where(x => HasProgrammingRevenue(x, revenueAccountIds)).Sum(x => ProgrammingOtherRevenue(x, revenueAccountIds));
            result.ProgrammingProfit = programmingIncome - programmingReturnIncome - programmingCost + programmingReturnCost + programmingOther;
            result.SalesProfit = grossProfit - (programmingIncome - programmingReturnIncome - programmingCost + programmingReturnCost);
            Func<CloudRow, bool> isOtherRev = x => !String.IsNullOrEmpty(x.Id) && (x.Id.StartsWith("pl-rev-", StringComparison.Ordinal) || x.Id == "pl-closing-surplus");
            var hasExplicitOther = HasRow(profitLoss, isOtherRev);
            var explicitOther = ParseRowTotal(profitLoss, isOtherRev);
            result.AdditionalBalanceProfit = (hasExplicitOther ? explicitOther : RowValue(profitLoss, "pl-other")) - programmingOther;
            result.TotalRevenue = result.SalesProfit + result.ProgrammingProfit + result.AdditionalBalanceProfit;
            Func<CloudRow, bool> isExpenseRow = x => !String.IsNullOrEmpty(x.Id) && x.Id.StartsWith("pl-exp-", StringComparison.Ordinal);
            var hasExplicitExpenses = HasRow(profitLoss, isExpenseRow);
            result.TotalExpenses = Math.Abs(hasExplicitExpenses ? ParseRowTotal(profitLoss, isExpenseRow) : RowValue(profitLoss, "pl-expenses"));
            result.EstimatedNetProfit = RowValue(profitLoss, "pl-net");
            result.DailyExpenses = SumExpenseCategory(activeTransactions, accountArray, "daily_expense");
            result.InventoryAdjustments = activeTransactions.Sum(x => AccountLineDelta(x, "ACC-EXP-INVADJ"));
            result.OperatingExpenses = Math.Max(0d, result.TotalExpenses - result.DailyExpenses - Math.Max(0d, result.InventoryAdjustments));

            // Match Android 1.3.80 asOfSnapshot: only accounts created by each
            // cutoff are considered, and only active, non-archived accounts are
            // eligible for annual liquidity/carry-forward rows.
            var openingCutoff = DateTime.ParseExact(dateFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var openingAccounts = AccountsAtCutoff(accounts, openingCutoff);
            var closingAccounts = AccountsAtCutoff(accounts, dateTo);
            var txToDate = Active(transactions).Where(x => { var d = NormalizeDate(S(x, "date")); return IsUnclosed(x) && d.Length == 10 && String.CompareOrdinal(d, dateTo) <= 0; }).ToList();
            var txBefore = txToDate.Where(x => { var d = NormalizeDate(S(x, "date")); return d.Length == 10 && String.CompareOrdinal(d, dateFrom) < 0; }).ToList();
            result.OpeningBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(openingAccounts, txBefore, false, invoices?.OfType<JObject>(), store, annualClosings?.OfType<JObject>());
            result.ClosingBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(closingAccounts, txToDate, false, invoices?.OfType<JObject>(), store, annualClosings?.OfType<JObject>());
            var carryAccounts = closingAccounts.ToList();
            result.CashboxBalance = SumCategory(carryAccounts, result.ClosingBalances, "cashbox");
            result.BankBalance = SumCategory(carryAccounts, result.ClosingBalances, "bank");
            result.WalletBalance = SumCategory(carryAccounts, result.ClosingBalances, "wallet");
            result.TotalLiquidity = result.CashboxBalance + result.BankBalance + result.WalletBalance;
            result.CustomerReceivables = carryAccounts.Where(x => S(x, "category") == "customer" || S(x, "category") == "customers").Sum(x => NegativeAbs(Balance(result.ClosingBalances, S(x, "id"))));
            result.SupplierPayables = carryAccounts.Where(IsSupplierAccount).Sum(x => Positive(Balance(result.ClosingBalances, S(x, "id"))));
            result.SupplierAdvances = carryAccounts.Where(IsSupplierAccount).Sum(x => NegativeAbs(Balance(result.ClosingBalances, S(x, "id"))));

            var productList = NonDeleted(products).Where(x => !MoneyMath.B(x, "isComposite")).ToList();
            // Archived movements remain part of the quantity history. Archiving hides a row
            // from ordinary screens; it must not rewrite the historical stock ledger.
            var movementList = NonDeleted(stockMovements).ToList();
            var adjustmentList = NonDeleted(stockAdjustments).ToList();
            var invoiceHistory = NonDeleted(invoices).ToList();
            bool inventoryCostApproximateAtCutoff;
            result.InventoryValue = InventoryValueAt(productList, movementList, dateTo, store, invoiceHistory, adjustmentList, out inventoryCostApproximateAtCutoff);
            result.NetCapital = result.TotalLiquidity + result.InventoryValue + result.CustomerReceivables + result.SupplierAdvances - result.SupplierPayables;
            bool inventoryOpeningCostApproximate;
            var openingInventory = InventoryValueAt(productList, movementList, DateTime.ParseExact(dateFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), store, invoiceHistory, adjustmentList, out inventoryOpeningCostApproximate);
            BuildCarryForwardRows(result, carryAccounts, result.InventoryValue, openingInventory);

            var activityDates = activeTransactions.Select(x => NormalizeDate(S(x, "date"))).Concat(activeInvoices.Select(x => NormalizeDate(S(x, "date")))).Where(x => x.Length > 0).Distinct().ToList();
            var closedDays = Active(dailyClosings).Where(x => IsUnclosed(x) && InRange(S(x, "date"), dateFrom, dateTo)).Select(x => NormalizeDate(S(x, "date"))).ToList();
            var missingDays = activityDates.Except(closedDays).Count();

            // Android parity: show earlier unclosed fiscal years and negative inventory before
            // confirmation. These are warnings, not silent edits or automatic blocking rules.
            var closedBoundary = NormalizeDateStrict(S(store, "closedUpToDate"));
            var priorUnclosedYears = Active(invoices).Where(IsUnclosed)
                .Concat(Active(transactions).Where(x => IsUnclosed(x) && S(x, "type") != "opening" && S(x, "type") != "opening_balance"))
                .Select(x => NormalizeDate(S(x, "date")))
                .Where(date => date.Length == 10 && String.CompareOrdinal(date, dateFrom) < 0 &&
                    (closedBoundary.Length == 0 || String.CompareOrdinal(date, closedBoundary) > 0))
                .Select(date => date.Substring(0, 4)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var negativeProducts = NonDeleted(products).Count(x => MoneyMath.D(x, "currentQty") < -0.0001d);
            var warningParts = new List<string>();
            if (priorUnclosedYears.Count > 0)
                warningParts.Add("توجد بيانات غير موسومة بإغلاق سنوي في السنوات السابقة: " + String.Join("، ", priorUnclosedYears) + ". راجعها قبل الاعتماد؛ إغلاق السنة الحالية سيقفل التعديل على الفترات السابقة أيضاً.");
            if (missingDays > 0)
                warningParts.Add("يوجد نشاط في " + missingDays + " يوم/أيام دون إغلاق يومي مسجل؛ راجعها قبل الاعتماد.");
            if (negativeProducts > 0)
                warningParts.Add("يوجد " + negativeProducts + " صنفاً برصيد مخزني سالب.");
            if (warningParts.Count == 0)
                warningParts.Add("تم احتساب القيود والمرتجعات وفصل فاتورة الخدمات المجمعة مرة واحدة.");
            result.Warning = String.Join(" ", warningParts);
            if (inventoryCostApproximateAtCutoff || inventoryOpeningCostApproximate)
                result.Warning += " تنبيه: بعض حركات المخزون التاريخية القديمة لا تحتوي تكلفة وحدة محفوظة؛ قُدّرت تكلفة تلك الحركات بمتوسط التكلفة المتاح. الحركات الجديدة تحفظ تكلفة تاريخية صريحة.";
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
            var categories = new HashSet<string>(new[] { "cashbox", "bank", "wallet", "customer", "customers", "supplier", "suppliers" }, StringComparer.Ordinal);
            foreach (var account in accounts.Where(x => categories.Contains(S(x, "category"))))
            {
                var id = S(account, "id");
                var opening = Balance(estimate.OpeningBalances, id);
                var closing = Balance(estimate.ClosingBalances, id);
                estimate.CarryForwardRows.Add(new JObject { ["accountId"] = id, ["category"] = S(account, "category"), ["accountName"] = S(account, "name"), ["openingBalance"] = opening, ["netMovement"] = closing - opening, ["closingBalance"] = closing });
            }
            estimate.CarryForwardRows.Add(new JObject { ["accountId"] = "INVENTORY", ["category"] = "inventory", ["accountName"] = "المخزون", ["openingBalance"] = openingInventory, ["netMovement"] = inventoryValue - openingInventory, ["closingBalance"] = inventoryValue });
        }
        private static IEnumerable<JObject> NonDeleted(JArray array)
        {
            return (array ?? new JArray()).OfType<JObject>().Where(x => !MoneyMath.B(x, "isDeleted"));
        }

        private static bool HasRow(ReportResult report, Func<CloudRow, bool> predicate)
        {
            return report != null && report.Rows != null && report.Rows.Any(x => x != null && predicate(x));
        }

        private static double ParseRowTotal(ReportResult report, Func<CloudRow, bool> predicate)
        {
            if (report == null || report.Rows == null) return 0d;
            double sum = 0d;
            foreach (var row in report.Rows)
            {
                if (row == null || !predicate(row)) continue;
                double value;
                if (MoneyMath.TryParseDoubleInput(row.Total, out value)) sum += value;
            }
            return sum;
        }

        private static double RowValue(ReportResult report, string id) { var row = report == null || report.Rows == null ? null : report.Rows.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.Ordinal)); double value; return row != null && MoneyMath.TryParseDoubleInput(row.Total, out value) ? value : 0d; }
        private static double SumCategory(IEnumerable<JObject> accounts, IDictionary<string, double> balances, string category) { return accounts.Where(x => S(x, "category") == category).Sum(x => Balance(balances, S(x, "id"))); }
        private static double AccountLineDelta(JObject tx, string accountId) { return (tx?["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(x => S(x, "accountId") == accountId).Sum(x => MoneyMath.D(x, "debit") - MoneyMath.D(x, "credit")); }
        private static double ReturnSalesRevenue(JObject tx) { var amount = (tx?["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(x => S(x, "accountId") == "ACC-REV-RET" || S(x, "accountId") == "ACC-REV-SALES").Sum(x => MoneyMath.D(x, "debit") - MoneyMath.D(x, "credit")); return amount > 0.005d ? amount : MoneyMath.D(tx, "amount"); }
        private static double ReturnSalesCost(JObject tx) { return (tx?["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(x => S(x, "accountId") == "ACC-COST-COGS").Sum(x => MoneyMath.D(x, "credit") - MoneyMath.D(x, "debit")); }
        private static double SumExpenseCategory(IEnumerable<JObject> txs, JArray accounts, string category)
        {
            var ids = new HashSet<string>(NonDeleted(accounts).Where(x => S(x, "category") == category).Select(x => S(x, "id")), StringComparer.Ordinal);
            return txs.Sum(tx => (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(x => ids.Contains(S(x, "accountId"))).Sum(x => MoneyMath.D(x, "debit") - MoneyMath.D(x, "credit")));
        }
        private static bool HasProgrammingRevenue(JObject tx, HashSet<string> ids)
        {
            var lines = (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(x => ids.Contains(S(x, "accountId"))).ToList();
            if (!lines.Any(x => MoneyMath.D(x, "credit") - MoneyMath.D(x, "debit") > 0.005d)) return false;
            var memos = String.Join(" ", lines.Select(x => S(x, "memo")));
            var lookup = (S(tx, "description") + " " + S(tx, "typeLabel") + " " + memos).ToLowerInvariant();
            return new[] { "برمج", "صيان", "طباعة", "تصوير", "software", "program", "print", "repair" }.Any(lookup.Contains);
        }
        private static double ProgrammingOtherRevenue(JObject tx, HashSet<string> ids)
        {
            return (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(x => ids.Contains(S(x, "accountId"))).Sum(x => MoneyMath.D(x, "credit") - MoneyMath.D(x, "debit"));
        }
        private static double InventoryValueAt(IList<JObject> products, IList<JObject> movements, string cutoff, JObject store,
            IList<JObject> invoices, IList<JObject> stockAdjustments, out bool costWasEstimated)
        {
            costWasEstimated = false;
            if (String.IsNullOrWhiteSpace(cutoff) || cutoff.Length != 10) throw new InvalidOperationException("تاريخ تقييم المخزون التاريخي غير صالح.");
            var invoiceByRef = new Dictionary<string, JObject>(StringComparer.Ordinal);
            foreach (var invoice in invoices ?? new List<JObject>())
            {
                var invoiceId = S(invoice, "id"); var invoiceNumber = S(invoice, "number");
                if (!String.IsNullOrWhiteSpace(invoiceId) && !invoiceByRef.ContainsKey(invoiceId)) invoiceByRef.Add(invoiceId, invoice);
                if (!String.IsNullOrWhiteSpace(invoiceNumber) && !invoiceByRef.ContainsKey(invoiceNumber)) invoiceByRef.Add(invoiceNumber, invoice);
            }
            var adjustmentById = (stockAdjustments ?? new List<JObject>()).Where(x => !String.IsNullOrWhiteSpace(S(x, "id")))
                .GroupBy(x => S(x, "id"), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var movesByProduct = (movements ?? new List<JObject>()).Where(x => x != null && !MoneyMath.B(x, "isDeleted"))
                .GroupBy(x => S(x, "productId"), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Where(x =>
                {
                    var d = NormalizeDateStrict(S(x, "date"));
                    return d.Length == 10 && String.CompareOrdinal(d, cutoff) > 0;
                }).OrderByDescending(x => NormalizeDateStrict(S(x, "date")), StringComparer.Ordinal)
                  .ThenByDescending(x => S(x, "time"), StringComparer.Ordinal).ThenByDescending(x => MoneyMath.D(x, "timestamp"))
                  .ThenByDescending(x => MoneyMath.D(x, "updatedAt")).ToList(), StringComparer.Ordinal);

            var value = 0d;
            foreach (var product in products.Where(x => x != null && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isComposite")))
            {
                var id = S(product, "id");
                if (String.IsNullOrWhiteSpace(id)) continue;
                var addedDate = NormalizeDateStrict(S(product, "addedDate"));
                if (addedDate.Length == 10 && String.CompareOrdinal(addedDate, cutoff) > 0) continue;
                var runningQty = MoneyMath.D(product, "currentQty");
                var runningUnitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, store, 0d);
                if (Double.IsNaN(runningQty) || Double.IsInfinity(runningQty) || Double.IsNaN(runningUnitCost) || Double.IsInfinity(runningUnitCost))
                    throw new InvalidOperationException("رصيد أو تكلفة صنف غير صالحة عند تقييم المخزون التاريخي: " + S(product, "name", id));
                runningUnitCost = Math.Max(0d, runningUnitCost);
                var runningValue = Math.Max(0d, runningQty) * runningUnitCost;
                List<JObject> productMoves;
                if (movesByProduct.TryGetValue(id, out productMoves))
                {
                    foreach (var movement in productMoves)
                    {
                        var delta = MoneyMath.D(movement, "qtyChange");
                        if (Double.IsNaN(delta) || Double.IsInfinity(delta)) throw new InvalidOperationException("حركة مخزون غير صالحة للصنف " + id + "؛ تعذر حساب القيمة التاريخية.");
                        if (Math.Abs(delta) <= 0.0000001d) continue;
                        var unitCost = ResolveHistoricalMovementUnitCost(movement, id, runningUnitCost, invoiceByRef, adjustmentById, out var knownCost);
                        if (!knownCost && !IsCostNeutralTransfer(movement)) costWasEstimated = true;
                        if (delta > 0d)
                        {
                            // Reverse an inflow: remove the historical purchase/adjustment value.
                            var previousQty = runningQty - delta;
                            var previousValue = runningValue - delta * unitCost;
                            if (previousQty > 0.000001d) runningUnitCost = Math.Max(0d, previousValue / previousQty);
                            else runningUnitCost = unitCost;
                            runningQty = previousQty;
                            runningValue = Math.Max(0d, previousQty) * runningUnitCost;
                        }
                        else
                        {
                            // Reverse an outflow: restore the value removed at its original unit cost.
                            var restoredQty = runningQty - delta;
                            var restoredValue = runningValue + (-delta) * unitCost;
                            if (restoredQty > 0.000001d) runningUnitCost = Math.Max(0d, restoredValue / restoredQty);
                            else runningUnitCost = unitCost;
                            runningQty = restoredQty;
                            runningValue = Math.Max(0d, restoredQty) * runningUnitCost;
                        }
                    }
                }
                var quantityAtCutoff = Math.Max(0d, runningQty);
                if (MoneyMath.B(product, "isArchived") && quantityAtCutoff <= 0.000001d) continue;
                var productValue = quantityAtCutoff * Math.Max(0d, runningUnitCost);
                if (Double.IsNaN(productValue) || Double.IsInfinity(productValue) || productValue > 1000000000000d)
                    throw new InvalidOperationException("قيمة مخزون تاريخية تتجاوز الحد الآمن للصنف " + S(product, "name", id));
                value += productValue;
            }
            return value;
        }

        private static double ResolveHistoricalMovementUnitCost(JObject movement, string productId, double fallback,
            IDictionary<string, JObject> invoiceByRef, IDictionary<string, JObject> adjustmentById, out bool known)
        {
            known = false;
            var raw = movement == null ? null : movement["unitCost"];
            double parsed;
            if (raw != null && raw.Type != JTokenType.Null && Double.TryParse(MoneyMath.NormalizeNumericText(raw.ToString()), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) &&
                !Double.IsNaN(parsed) && !Double.IsInfinity(parsed) && parsed >= 0d)
            { known = true; return parsed; }
            var docRef = S(movement, "docRef");
            JObject adjustment;
            if (!String.IsNullOrWhiteSpace(docRef) && adjustmentById.TryGetValue(docRef, out adjustment) && S(adjustment, "productId") == productId)
            {
                var cost = MoneyMath.D(adjustment, "unitCost");
                if (cost >= 0d && !Double.IsNaN(cost) && !Double.IsInfinity(cost)) { known = adjustment["unitCost"] != null; if (known) return cost; }
            }
            JObject invoice;
            if (!String.IsNullOrWhiteSpace(docRef) && invoiceByRef.TryGetValue(docRef, out invoice))
            {
                double totalCost = 0d; double totalQty = 0d;
                foreach (var item in (invoice["items"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    var lineQty = MoneyMath.D(item, "qty");
                    if (lineQty <= 0d) continue;
                    if (String.Equals(S(item, "productId"), productId, StringComparison.Ordinal) && item["cost"] != null)
                    {
                        totalCost += lineQty * Math.Max(0d, MoneyMath.D(item, "cost")); totalQty += lineQty;
                    }
                    var components = item["compositeComponents"] as JArray;
                    var componentCosts = item["compositeComponentCosts"] as JObject;
                    foreach (var component in (components ?? new JArray()).OfType<JObject>())
                    {
                        if (!String.Equals(S(component, "productId"), productId, StringComparison.Ordinal)) continue;
                        var componentQty = lineQty * Math.Max(0d, MoneyMath.D(component, "quantity"));
                        if (componentQty <= 0d || componentCosts == null || componentCosts[productId] == null) continue;
                        totalCost += componentQty * Math.Max(0d, MoneyMath.D(componentCosts, productId)); totalQty += componentQty;
                    }
                }
                if (totalQty > 0.000001d && totalCost >= 0d && !Double.IsNaN(totalCost) && !Double.IsInfinity(totalCost))
                { known = true; return totalCost / totalQty; }
            }
            return Math.Max(0d, fallback);
        }

        private static bool IsCostNeutralTransfer(JObject movement)
        {
            var type = S(movement, "type");
            return type == "transfer_in" || type == "transfer_out";
        }
        private static double Balance(IDictionary<string, double> balances, string id) { double value; return balances != null && balances.TryGetValue(id ?? String.Empty, out value) ? value : 0d; }
        private static double Positive(double value) { return value > 0d ? value : 0d; }
        private static double NegativeAbs(double value) { return value < 0d ? Math.Abs(value) : 0d; }
        private static bool AccountActive(JObject x) { return x != null && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && (x["active"] == null || MoneyMath.B(x, "active")); }
        private static bool IsSupplierAccount(JObject x) { var c = S(x, "category"); return c == "supplier" || c == "suppliers"; }
        private static List<JObject> AccountsAtCutoff(JArray accounts, string cutoff)
        {
            return (accounts ?? new JArray()).OfType<JObject>().Where(AccountActive).Where(account =>
            {
                var createdRaw = S(account, "createdAt");
                if (String.IsNullOrWhiteSpace(createdRaw)) return true;
                var created = NormalizeDate(createdRaw);
                if (created.Length != 10)
                {
                    double epochVal;
                    if (Double.TryParse(MoneyMath.NormalizeNumericText(createdRaw).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out epochVal) && !Double.IsNaN(epochVal) && !Double.IsInfinity(epochVal) && epochVal > 0d)
                    {
                        var ms = epochVal < 100000000000d ? epochVal * 1000d : epochVal;
                        try { created = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Floor(ms)).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
                        catch (ArgumentOutOfRangeException) { created = String.Empty; }
                    }
                }
                // Android asOfSnapshot treats an unparseable/blank createdAt as unknown,
                // so retain legacy accounts without a usable creation date.
                return created.Length != 10 || String.CompareOrdinal(created, cutoff) <= 0;
            }).ToList();
        }
        private static IEnumerable<JObject> Active(JArray array) { return (array ?? new JArray()).OfType<JObject>().Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived")); }
        private static bool IsUnclosed(JObject x) { return String.IsNullOrWhiteSpace(S(x, "annualClosingId")); }
        private static string S(JObject o, string key, string fallback = "") { return o == null || o[key] == null || o[key].Type == JTokenType.Null ? fallback : o[key].ToString(); }
        private static int? Year(string date) { var normalized = NormalizeDateStrict(date); int y; return normalized.Length == 10 && Int32.TryParse(normalized.Substring(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out y) && y >= 1 && y <= 9999 ? (int?)y : null; }
        private static int? SafeYearToken(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            int year;
            var text = MoneyMath.NormalizeNumericText(token.ToString()).Trim();
            if (Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out year) && year >= 2000 && year <= 9999) return year;
            double dbl;
            if (Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out dbl) && !Double.IsNaN(dbl) && !Double.IsInfinity(dbl) && Math.Abs(dbl - Math.Truncate(dbl)) < 1e-9 && dbl >= 2000d && dbl <= 9999d)
                return (int)Math.Truncate(dbl);
            return null;
        }
        private static string NormalizeDate(string date) { return NormalizeDateStrict(date); }
        private static bool InRange(string date, int year) { return InRange(date, year.ToString("0000", CultureInfo.InvariantCulture) + "-01-01", year.ToString("0000", CultureInfo.InvariantCulture) + "-12-31"); }
        private static bool InRange(string date, string from, string to) { var d = NormalizeDate(date); return d.Length > 0 && String.CompareOrdinal(d, from) >= 0 && String.CompareOrdinal(d, to) <= 0; }
    }
}
