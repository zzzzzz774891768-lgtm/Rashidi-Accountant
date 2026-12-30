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
            return ServiceDailyInvoiceEngine.NormalizeDateStrict(token.ToString());
        }
        private static string N(double v) { return v.ToString("N2", CultureInfo.InvariantCulture); }
        private static string S(JObject o, string key, string fallback = "") { return o == null || o[key] == null || o[key].Type == JTokenType.Null ? fallback : o[key].ToString(); }
        private static double D(JObject o, string key) { return MoneyMath.D(o, key); }
        private static bool Active(JObject o) { return o != null && !MoneyMath.B(o, "isDeleted") && !MoneyMath.B(o, "isArchived") && !String.Equals(S(o, "status"), "deleted", StringComparison.OrdinalIgnoreCase); }
        private static bool InRange(string date, string from, string to)
        {
            var d = ServiceDailyInvoiceEngine.NormalizeDateStrict(date);
            return d.Length == 10 && String.CompareOrdinal(d, from) >= 0 && String.CompareOrdinal(d, to) <= 0;
        }
        private static CloudRow Row(string id, string reference, string date, string name, string type, double total, string quantity = "", string status = "")
        { return new CloudRow { Id = id ?? "", Reference = reference ?? "", Date = date ?? "", Name = name ?? "", Type = type ?? "", Total = N(total), Quantity = quantity ?? "", Status = status ?? "" }; }
        private static ReportResult Result(List<CloudRow> rows, string explanation, params Tuple<string, double>[] metrics)
        {
            return new ReportResult { Rows = rows, Explanation = explanation, MetricLabels = metrics.Select(x => x.Item1).ToArray(), MetricValues = metrics.Select(x => N(x.Item2)).ToArray(), GrandTotal = metrics.Length == 0 ? rows.Sum(x => Parse(x.Total)) : metrics[0].Item2 };
        }
        private static double Parse(string text)
        {
            var valueText = (text ?? String.Empty).Trim();
            var suffix = valueText.IndexOf('(');
            if (suffix >= 0) valueText = valueText.Substring(0, suffix).Trim();
            double value;
            return MoneyMath.TryParseDoubleInput(valueText, out value) ? value : 0d;
        }
        private static string ResolveOpeningTargetAccountId(JObject tx)
        {
            var partyId = S(tx, "partyId");
            if (!String.IsNullOrWhiteSpace(partyId)) return partyId;
            var counterId = S(tx, "counterAccountId");
            return (tx["lines"] as JArray ?? new JArray()).OfType<JObject>()
                .Select(x => S(x, "accountId"))
                .FirstOrDefault(id => !String.IsNullOrWhiteSpace(id) && !String.Equals(id, counterId, StringComparison.Ordinal)) ?? String.Empty;
        }

        private static bool IsOpeningCarriedForward(JObject tx, JObject store)
        {
            if (S(tx, "type") != "opening" && S(tx, "type") != "opening_balance") return false;
            var boundary = ServiceDailyInvoiceEngine.NormalizeDateStrict(S(store, "closedUpToDate"));
            if (String.IsNullOrWhiteSpace(boundary)) return false;
            var openingRaw = S(tx, "date");
            var openingDate = ServiceDailyInvoiceEngine.NormalizeDateStrict(openingRaw);
            if (!String.IsNullOrWhiteSpace(openingRaw)) return openingDate.Length == 10 && String.CompareOrdinal(openingDate, boundary) <= 0;
            var closeRecords = (store?["annualClosings"] as JArray ?? new JArray()).OfType<JObject>()
                .Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived"))
                .Where(x => { var closedTo = ServiceDailyInvoiceEngine.NormalizeDateStrict(S(x, "dateTo")); return closedTo.Length == 10 && String.CompareOrdinal(closedTo, boundary) <= 0; })
                .OrderByDescending(x => MoneyMath.D(x, "closedAt")).ToList();
            if (closeRecords.Count == 0) return false;
            var txTimestamp = D(tx, "timestamp");
            var closeTimestamp = D(closeRecords[0], "closedAt");
            return closeTimestamp > 0d && txTimestamp > 0d && txTimestamp <= closeTimestamp;
        }

        private static bool IsTrialDebitPartyAccount(JObject account, JObject store)
        {
            if (account == null) return false;
            var category = S(account, "category");
            if (category == "customer" || category == "customers" || category == "drawings") return true;
            var nature = String.IsNullOrWhiteSpace(S(account, "nature")) ? "debit" : S(account, "nature");
            if (!String.Equals(nature, "debit", StringComparison.OrdinalIgnoreCase)) return false;
            if (category.StartsWith("custom_", StringComparison.OrdinalIgnoreCase)) return true;
            return (store?["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>()
                .Any(x => S(x, "id") == category && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived"));
        }

        private static bool IsTrialInvertedPartyTransaction(JObject tx, IDictionary<string, JObject> accountsById, JObject store)
        {
            if (tx == null) return false;
            var docRef = S(tx, "docRef");
            if (String.Equals(docRef, "DCUST_ENTRY", StringComparison.Ordinal) || docRef.StartsWith("DCUST_PAY:", StringComparison.Ordinal)) return false;
            var lines = tx["lines"] as JArray ?? new JArray();
            if (MoneyMath.B(tx, "supplierCashLahuAlayhV39"))
            {
                JObject party;
                if (accountsById.TryGetValue(S(tx, "partyId"), out party) && IsCustomerAccount(party) && S(party, "id") != "ACC-CUST-CASH") return true;
                if (lines.OfType<JObject>().Any(line =>
                {
                    JObject account;
                    return accountsById.TryGetValue(S(line, "accountId"), out account) && IsCustomerAccount(account) && S(account, "id") != "ACC-CUST-CASH";
                })) return true;
            }
            if (String.IsNullOrWhiteSpace(S(tx, "lahuAlayhMode"))) return false;
            JObject explicitParty;
            if (accountsById.TryGetValue(S(tx, "partyId"), out explicitParty)) return IsTrialDebitPartyAccount(explicitParty, store);
            return lines.OfType<JObject>().Any(line =>
            {
                JObject account;
                return accountsById.TryGetValue(S(line, "accountId"), out account) && IsTrialDebitPartyAccount(account, store);
            });
        }

        private static bool IsCustomerAccount(JObject account)
        {
            var category = S(account, "category");
            return category == "customer" || category == "customers";
        }

        private static void ResolveOpeningSides(double opening, string nature, bool isPartyAccount, out double debit, out double credit)
        {
            debit = 0d; credit = 0d;
            if (isPartyAccount)
            {
                if (opening < 0d) debit = Math.Abs(opening);
                else if (opening > 0d) credit = opening;
            }
            else if (String.Equals(nature, "debit", StringComparison.OrdinalIgnoreCase))
            {
                if (opening > 0d) debit = opening;
                else if (opening < 0d) credit = Math.Abs(opening);
            }
            else if (String.Equals(nature, "credit", StringComparison.OrdinalIgnoreCase))
            {
                if (opening > 0d) credit = opening;
                else if (opening < 0d) debit = Math.Abs(opening);
            }
        }

        private static string TrialBalanceStatus(JObject account, double balance)
        {
            if (Math.Abs(balance) < 0.005d) return "متزن";
            if (account != null && (S(account, "category") == "bank" || S(account, "category") == "wallet"))
                return balance > 0d ? "رصيد متاح" : "رصيد سالب";
            return balance > 0d ? "له" : "عليه";
        }

        public static ReportResult Build(string key, string fromDate, string toDate, IEnumerable<JObject> accountSource,
            IEnumerable<JObject> transactionSource, IEnumerable<JObject> invoiceSource, IEnumerable<JObject> productSource,
            IEnumerable<JObject> stockMovementSource, IEnumerable<JObject> serviceOrderSource,
            IEnumerable<JObject> printingSource, JObject store, IEnumerable<JObject> dailyClosingSource = null,
            IEnumerable<JObject> dailyJournalSource = null, string movementProductId = null)
        {
            var from = ServiceDailyInvoiceEngine.NormalizeDateStrict(fromDate);
            var to = ServiceDailyInvoiceEngine.NormalizeDateStrict(toDate);
            if (from.Length != 10 || to.Length != 10)
                throw new InvalidOperationException("تاريخ بداية التقرير أو نهايته غير صالح؛ اختر تاريخين بصيغة سنة-شهر-يوم.");
            if (String.CompareOrdinal(from, to) > 0) { var temp = from; from = to; to = temp; }
            var allAccountRows = (accountSource ?? Enumerable.Empty<JObject>()).Where(x => x != null).ToList();
            var accounts = allAccountRows.Where(x => Active(x) && (x["active"] == null || MoneyMath.B(x, "active"))).ToList();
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
            var qtyAsOf = StockAsOf(movements, to);
            var accountsById = accounts.GroupBy(x => S(x, "id")).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            var allNonDeletedAccountsById = allAccountRows
                .Where(x => !MoneyMath.B(x, "isDeleted") && !String.Equals(S(x, "status"), "deleted", StringComparison.OrdinalIgnoreCase) && !String.IsNullOrWhiteSpace(S(x, "id")))
                .GroupBy(x => S(x, "id"), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            // Reports are historical: balances must stop at the selected To date rather than
            // accidentally including transactions entered after the report period.
            var transactionsToDate = transactions.Where(x =>
            {
                var d = ServiceDailyInvoiceEngine.NormalizeDateStrict(S(x, "date"));
                return d.Length == 10 && String.CompareOrdinal(d, to) <= 0;
            }).ToList();
            var invoicesToDate = invoices.Where(x =>
            {
                var d = ServiceDailyInvoiceEngine.NormalizeDateStrict(S(x, "date"));
                return d.Length == 10 && String.CompareOrdinal(d, to) <= 0;
            }).ToList();
            var allBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, transactionsToDate, false, invoicesToDate, store, (store == null ? null : store["annualClosings"] as JArray)?.OfType<JObject>());
            var periodTransactions = transactions.Where(x => InRange(S(x, "date"), from, to)).ToList();
            var operatingTransactions = periodTransactions.Where(x => S(x, "type") != "opening" && S(x, "type") != "opening_balance").ToList();
            var periodInvoices = invoices.Where(x => InRange(S(x, "date"), from, to)).ToList();
            var sales = periodInvoices.Where(x => S(x, "kind") == "sale").ToList();
            // Android returns are transactions linked to the original invoice, not separate invoice nodes.
            // Legacy standalone return documents remain readable for older Windows exports.
            var saleReturns = periodInvoices.Where(x => S(x, "kind") == "sale_return" || S(x, "kind") == "sales_return").ToList();
            var purchases = periodInvoices.Where(x => S(x, "kind") == "purchase").ToList();
            var purchaseReturns = periodInvoices.Where(x => S(x, "kind") == "purchase_return").ToList();
            // Newer Android saves a sale_return/purchase_return invoice AND its balanced
            // transaction. The transaction's invoiceId points to that return invoice itself.
            // Count the invoice once; only transactions linked to the original sale/purchase
            // (the separate partial-return workflow) are incremental report movements.
            var saleReturnDocumentIds = new HashSet<string>(invoices
                .Where(x => S(x, "kind") == "sale_return" || S(x, "kind") == "sales_return")
                .Select(x => S(x, "id")).Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var purchaseReturnDocumentIds = new HashSet<string>(invoices
                .Where(x => S(x, "kind") == "purchase_return")
                .Select(x => S(x, "id")).Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var saleReturnTransactions = periodTransactions.Where(x =>
                (S(x, "type") == "sale_return" || S(x, "type") == "sales_return") &&
                !saleReturnDocumentIds.Contains(S(x, "invoiceId"))).ToList();
            var purchaseReturnTransactions = periodTransactions.Where(x => S(x, "type") == "purchase_return" &&
                !purchaseReturnDocumentIds.Contains(S(x, "invoiceId"))).ToList();
            // Android invoices store item totals after line discounts, then apply the invoice-level
            // discount and tax. `total` is already net of the invoice discount, so subtracting the
            // discount from it again would understate revenue. Tax is not operating revenue.
            // Mirror Android KPI accounting: gross sales retain VAT included in the sticker price;
            // the included VAT is then shown as its own deduction to calculate ex-tax net sales.
            var salesGross = sales.Sum(EffectiveInvoiceSubtotal);
            var discount = sales.Sum(x => D(x, "discount"));
            var includedSalesTax = sales.Where(x => MoneyMath.B(x, "taxIncluded")).Sum(x => Math.Max(0d, D(x, "tax")));
            var saleReturnInvoiceIds = new HashSet<string>(transactions
                .Where(x => (S(x, "type") == "sale_return" || S(x, "type") == "sales_return") && !saleReturnDocumentIds.Contains(S(x, "invoiceId")))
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
            var cogs = Math.Max(0d, grossCogs - saleReturns.Sum(x => Math.Max(0d, D(x, "totalCost"))) - saleReturnTransactions.Sum(ReturnSalesCost));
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
                        var qty = qtyAsOf(product);
                        var unitCost = CompositeProductEngine.ResolveCost(product, products, store);
                        inventoryCost += qty * unitCost;
                        inventorySale += qty * D(product, "salePrice");
                    }

                    double customerReceivables = 0d, customerPayables = 0d;
                    int debtorCustomers = 0;
                    foreach (var account in accounts.Where(x => { var c = S(x, "category"); return c == "customer" || c == "customers"; }))
                    {
                        var balance = allBalances.ContainsKey(S(account, "id")) ? allBalances[S(account, "id")] : D(account, "openingBalance");
                        if (S(account, "id") == "ACC-CUST-CASH" && Math.Abs(balance) <= 0.005d) continue;
                        if (balance > 0.005d) customerPayables += balance;
                        else if (balance < -0.005d) { customerReceivables += Math.Abs(balance); debtorCustomers++; }
                    }

                    double supplierPayables = 0d, supplierReceivables = 0d;
                    int creditorSuppliers = 0;
                    foreach (var account in accounts.Where(x => { var c = S(x, "category"); return c == "supplier" || c == "suppliers"; }))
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
                    // Disclosure only: period profit is not a balance-sheet asset or liability.
                    // The underlying account balances may already include the posted result, so
                    // adding it to netPosition here would count it twice.
                    var periodProfit = EstimateNetProfit(periodInvoices, operatingTransactions, accountsById,
                        dailyClosings.Where(x => InRange(S(x, "date"), from, to)), invoices, transactions);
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
                    addPositionRow("position-tax", "الضرائب والالتزامات المستحقة / ضريبة مدخلات مستردة", recoverableTaxAssets, taxLiabilities, "الأصول الضريبية المستردة والالتزامات الضريبية");
                    if (customAssets > 0.005d) addPositionRow("position-custom-assets", "مبالغ لنا ضمن الفئات المخصصة", customAssets, 0d, "أرصدة مستحقة لنا في الفئات المخصصة");
                    if (customLiabilities > 0.005d) addPositionRow("position-custom-liabilities", "مبالغ علينا ضمن الفئات المخصصة", 0d, customLiabilities, "أرصدة مستحقة للغير ضمن الفئات المخصصة");
                    addPositionRow("position-total", "إجمالي ما لنا / إجمالي ما علينا", assets, liabilities, "صافي المركز المالي = الأصول − الالتزامات");
                    addPositionRow("position-net", netPosition >= 0d ? "صافي المركز المالي (لنا)" : "صافي المركز المالي (علينا)", Math.Max(0d, netPosition), Math.Max(0d, -netPosition), "النتيجة الحالية وفق أرصدة القيود حتى " + to);
                    rows.Add(Row("position-period-profit", "INFO", from + " → " + to,
                        "صافي ربح الفترة (إيضاح مستقل)", "إيضاح مستقل", periodProfit, "", "لا يضاف مرة ثانية إلى إجمالي الأصول أو صافي المركز المالي."));
                    return Result(rows, "تقرير رأس المال والمركز المالي: السيولة + المخزون بالتكلفة + المبالغ المستحقة لنا لدى العملاء والموردين + الضرائب المستردة + الأرصدة التي لنا ضمن الفئات المخصصة، مطروحاً منها المبالغ المستحقة علينا للموردين والعملاء والضرائب والأرصدة المستحقة للغير.",
                        Tuple.Create("إجمالي الأصول / ما لنا", assets), Tuple.Create("إجمالي الالتزامات / ما علينا", liabilities), Tuple.Create("صافي المركز المالي", netPosition), Tuple.Create("قيمة المخزون بسعر البيع", inventorySale));
                }
                case "profit_loss":
                {
                    var expenses = ExpenseTotal(operatingTransactions, allNonDeletedAccountsById);
                    var otherIncome = OtherRevenueTotal(operatingTransactions, allNonDeletedAccountsById) + DailyClosingSurplus(dailyClosings, from, to);
                    var grossProfit = netSales - cogs;
                    var profit = grossProfit + otherIncome - expenses;
                    var rows = new List<CloudRow>
                    {
                        Row("pl-sales", "4101", from + " → " + to, "إجمالي المبيعات", "إيرادات", salesGross),
                        Row("pl-return", "4102", from + " → " + to, "(-) مرتجعات المبيعات", "مرتجعات", -returnValue),
                        Row("pl-discount", "4103", from + " → " + to, "(-) الخصومات الممنوحة", "خصومات", -discount)
                    };
                    if (includedSalesTax > 0.005d)
                        rows.Add(Row("pl-tax", "2201", from + " → " + to, "(-) الضريبة المشمولة", "ضريبة", -includedSalesTax));
                    rows.Add(Row("pl-net-sales", "NET-SALES", from + " → " + to, "(=) صافي المبيعات", "صافي الإيراد", netSales));
                    rows.Add(Row("pl-cogs", "5101", from + " → " + to, "(-) تكلفة البضاعة المباعة", "تكلفة", -cogs));
                    rows.Add(Row("pl-gross", "GROSS", from + " → " + to, "(=) مجمل الربح", "ربح إجمالي", grossProfit));
                    var expenseDetailRows = new List<CloudRow>();
                    foreach (var account in allAccountRows.Where(x => !MoneyMath.B(x, "isDeleted") && (S(x, "category") == "expense" || S(x, "category") == "daily_expense")))
                    {
                        var id = S(account, "id");
                        var amount = operatingTransactions.SelectMany(tx => (tx["lines"] as JArray ?? new JArray()).OfType<JObject>()
                            .Where(line => S(line, "accountId") == id).Select(line => D(line, "debit") - D(line, "credit"))).Sum();
                        if (Math.Abs(amount) > 0.005d)
                            expenseDetailRows.Add(Row("pl-exp-" + id, S(account, "code"), "", "• مصروف: " + S(account, "name"), "مصروفات", amount));
                    }
                    var revenueDetailRows = new List<CloudRow>();
                    foreach (var account in allAccountRows.Where(x => !MoneyMath.B(x, "isDeleted") && S(x, "category").StartsWith("revenue", StringComparison.OrdinalIgnoreCase) && S(x, "category") != "revenue_contra" && S(x, "id") != "ACC-REV-SALES"))
                    {
                        var id = S(account, "id");
                        var amount = operatingTransactions.SelectMany(tx => (tx["lines"] as JArray ?? new JArray()).OfType<JObject>()
                            .Where(line => S(line, "accountId") == id).Select(line => D(line, "credit") - D(line, "debit"))).Sum();
                        if (Math.Abs(amount) > 0.005d)
                            revenueDetailRows.Add(Row("pl-rev-" + id, S(account, "code"), "", "• إيراد: " + S(account, "name"), "إيرادات أخرى", amount));
                    }
                    var closingSurplus = DailyClosingSurplus(dailyClosings, from, to);
                    if (closingSurplus > 0.005d)
                        revenueDetailRows.Add(Row("pl-closing-surplus", "CLOSING", "", "• الرصيد الإضافي وفوائض الإغلاق اليومي", "إيرادات أخرى", closingSurplus));
                    rows.AddRange(revenueDetailRows);
                    if (revenueDetailRows.Count == 0 && otherIncome > 0.005d)
                        rows.Add(Row("pl-other", "4104", "", "(+) الإيرادات الأخرى والخدمات", "إيرادات أخرى", otherIncome));
                    rows.AddRange(expenseDetailRows);
                    if (expenseDetailRows.Count == 0 && expenses > 0.005d)
                        rows.Add(Row("pl-expenses", "EXPENSES", "", "(-) إجمالي المصروفات التشغيلية واليومية", "مصروفات", expenses));
                    rows.Add(Row("pl-net", "NET-PROFIT", from + " → " + to, "(=) صافي الربح الشامل", profit >= 0d ? "صافي ربح" : "صافي خسارة", profit));
                    return Result(rows, "قائمة الدخل وفق ترتيب أندرويد: المبيعات والمرتجعات والخصومات والضريبة وصافي المبيعات وتكلفة البضاعة ومجمل الربح، ثم تفاصيل الإيرادات الأخرى والمصروفات حسب الحساب، وصافي الربح النهائي.", Tuple.Create("صافي الربح", profit), Tuple.Create("صافي المبيعات", netSales), Tuple.Create("المصروفات", expenses));
                }
                case "sales_rep":
                case "purchases_rep":
                {
                    // Match Android's invoice-ledger presentation: linked return quantities reduce
                    // the original invoice row; they are not emitted again as separate transaction rows.
                    // Legacy standalone sale-return documents remain visible as individual negative rows.
                    var isSalesReport = key == "sales_rep";
                    var selectedInvoices = isSalesReport ? sales.Concat(saleReturns).ToList() : purchases.Concat(purchaseReturns).ToList();
                    double grossTotal = 0d, returnedTotal = 0d, netTotal = 0d, paidTotal = 0d, remainingTotal = 0d;
                    var rows = new List<CloudRow>();
                    foreach (var inv in selectedInvoices.OrderBy(x => ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), StringComparer.Ordinal))
                    {
                        double g, ret, net, paid, rem;
                        rows.Add(InvoiceReportRow(inv, out g, out ret, out net, out paid, out rem));
                        grossTotal += g;
                        returnedTotal += ret;
                        netTotal += net;
                        paidTotal += paid;
                        remainingTotal += rem;
                    }
                    var invoiceCount = selectedInvoices.Count;
                    rows.Add(new CloudRow
                    {
                        Id = "report-total", RowNumber = "★", Reference = "الإجمالي",
                        Date = invoiceCount.ToString(CultureInfo.InvariantCulture) + " فاتورة",
                        Name = "الإجمالي", PaymentMethod = "-", Type = "summary", Status = "ملخص التقرير",
                        GrossAmount = N(grossTotal), ReturnedAmount = N(returnedTotal), Total = N(netTotal),
                        PaidAmount = N(paidTotal), RemainingAmount = N(remainingTotal),
                        Subtotal = N(grossTotal)
                    });
                    return Result(rows, isSalesReport
                        ? "سجل فواتير البيع. المرتجعات المرتبطة تخصم داخل الفاتورة الأصلية ولا تعرض مرة ثانية كسجلات مستقلة."
                        : "سجل فواتير الشراء. يعرض الإجمالي والمرتجع والصافي والمدفوع والمتبقي لكل فاتورة.",
                        Tuple.Create("الإجمالي", grossTotal), Tuple.Create("المرتجع", returnedTotal),
                        Tuple.Create(isSalesReport ? "صافي المبيعات" : "صافي المشتريات", netTotal),
                        Tuple.Create("المدفوع", paidTotal), Tuple.Create("المتبقي", remainingTotal),
                        Tuple.Create("عدد الفواتير", (double)invoiceCount));
                }
                case "customers":
                case "suppliers":
                {
                    var category = key == "customers" ? "customer" : "supplier";
                    var rows = new List<CloudRow>();
                    double netBalancesTotal = 0d, totalForUs = 0d, totalOnUs = 0d;
                    foreach (var account in accounts.Where(x => (S(x, "category") == category || S(x, "category") == category + "s") &&
                        !(key == "customers" && S(x, "id") == "ACC-CUST-CASH")))
                    {
                        var id = S(account, "id");
                        var ending = allBalances.ContainsKey(id) ? allBalances[id] : D(account, "openingBalance");
                        netBalancesTotal += ending;
                        var movement = PeriodAccountDelta(id, periodTransactions, accountsById);
                        // مطابقة الأندرويد: صافي الفواتير بعد المرتجعات، والمسدد يشمل السندات المستقلة.
                        var expectedKind = category == "customer" ? "sale" : "purchase";
                        var relatedInvoices = periodInvoices.Where(x => Active(x) && S(x, "partyId") == id && S(x, "kind") == expectedKind).ToList();
                        var standaloneReturns = category == "customer"
                            ? periodInvoices.Where(x => Active(x) && S(x, "partyId") == id && S(x, "kind") == "sale_return").ToList()
                            : new List<JObject>();
                        var invoiced = (double)MoneyMath.Round(relatedInvoices.Sum(x => InvoiceNetAfterReturns(x)) - standaloneReturns.Sum(x => Math.Max(0d, D(x, "total"))));
                        var directPaid = periodTransactions.Where(tx => Active(tx) && S(tx, "annualClosingId").Length == 0 && S(tx, "invoiceId").Length == 0 &&
                                !IsOpeningCarriedForward(tx, store) &&
                                !new[] { "opening", "opening_balance", "sale_return", "purchase_return", "reversal" }.Contains(S(tx, "type")))
                            .Sum(tx => (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(line => S(line, "accountId") == id)
                                .Sum(line => category == "customer" && S(tx, "lahuAlayhMode").Length == 0 ? D(line, "credit") : D(line, "debit")));
                        var paid = (double)MoneyMath.Round(relatedInvoices.Where(x => S(x, "status") != "returned").Sum(x => D(x, "paidAmount")) + directPaid
                            - standaloneReturns.Sum(x => Math.Max(0d, D(x, "paidAmount"))));
                        if (ending < -0.005d) totalForUs += -ending; else if (ending > 0.005d) totalOnUs += ending;
                        var row = Row(id, S(account, "code"), "", S(account, "name"), category, ending, "",
                            "الفواتير " + N(invoiced) + " • المسدد " + N(paid) + " • صافي الحركة " + N(movement) + " • أول المدة " + N(ending - movement));
                        row.Subtotal = N(ending - movement);
                        row.Phone = S(account, "phone");
                        row.GrossAmount = N(invoiced);
                        row.ItemCount = relatedInvoices.Count.ToString(CultureInfo.InvariantCulture);
                        row.PaidAmount = N(paid);
                        row.RemainingAmount = N(ending);
                        rows.Add(row);
                    }
                    rows = rows.OrderByDescending(x => Math.Abs(Parse(x.Total))).ToList();
                    return Result(rows, key == "customers" ? "أرصدة العملاء في نهاية الفترة، مع رصيد أول المدة وصافي حركة الفترة." : "أرصدة الموردين في نهاية الفترة، مع رصيد أول المدة وصافي حركة الفترة.", Tuple.Create("عدد الحسابات", (double)rows.Count), Tuple.Create("ما لنا (عليه)", totalForUs),
                        Tuple.Create("ما علينا (له)", totalOnUs), Tuple.Create("الصافي", Math.Abs(totalForUs - totalOnUs)));
                }
                case "warehouse_statement_rep":
                {
                    // Stock as of the report end date, as Android shows it.
                    double totalCostValue = 0d;
                    double totalRetailValue = 0d;
                    var rows = products.Where(p => Active(p)).Select((product, index) =>
                    {
                        var quantity = qtyAsOf(product);
                        var unitCost = CompositeProductEngine.ResolveCost(product, products, store);
                        var unitSale = Math.Max(0d, D(product, "salePrice"));
                        var costValue = quantity * unitCost;
                        var retailValue = quantity * unitSale;
                        totalCostValue += costValue;
                        totalRetailValue += retailValue;
                        var unit = S(product, "unitName", S(product, "unit", "وحدة"));
                        return new CloudRow
                        {
                            Id = S(product, "id"), RowNumber = (index + 1).ToString(CultureInfo.InvariantCulture),
                            Reference = S(product, "code", S(product, "barcode")), Code = S(product, "code", S(product, "barcode")),
                            Name = S(product, "name"), Type = "صنف", Quantity = N(quantity) + " " + unit,
                            QuantityValue = quantity, Cost = N(unitCost), CostValue = unitCost,
                            Subtotal = N(costValue), PaidAmount = N(retailValue), Total = N(quantity), UnitName = unit,
                            InventoryValue = N(costValue)
                        };
                    }).ToList();
                    return Result(rows, "كشف جرد المخزون الحالي كما في قاعدة البيانات، مع قيمة الشراء بالتكلفة وقيمة البيع، وفق تقرير أندرويد.",
                        Tuple.Create("عدد الأصناف", (double)rows.Count), Tuple.Create("إجمالي قيمة الشراء", totalCostValue), Tuple.Create("إجمالي قيمة البيع", totalRetailValue));
                }
                case "products_perf":
                case "stock_movement_rep":
                {
                    var itemMoves = (stockMovementSource ?? Enumerable.Empty<JObject>()).Where(x => x != null && Active(x)).ToLookup(x => S(x, "productId"));
                    double sumOpen = 0d, sumIn = 0d, sumOut = 0d, sumBalance = 0d;
                    var list = new List<CloudRow>();
                    foreach (var product in (productSource ?? Enumerable.Empty<JObject>()).Where(x => x != null && Active(x) &&
                        (String.IsNullOrEmpty(movementProductId) || S(x, "id") == movementProductId)).OrderBy(x => S(x, "name")))
                    {
                        double open = MoneyMath.D(product, "openingQty"), incoming = 0d, outgoing = 0d, later = 0d;
                        foreach (var movement in itemMoves[S(product, "id")])
                        {
                            var date = ServiceDailyInvoiceEngine.NormalizeDate(S(movement, "date"));
                            var quantity = MoneyMath.D(movement, "qtyChange");
                            if (String.CompareOrdinal(date, from) < 0) open += quantity;
                            else if (String.CompareOrdinal(date, to) > 0) later += quantity;
                            else if (quantity > 0d) incoming += quantity;
                            else outgoing -= quantity;
                        }
                        // كما في أندرويد: حتى اليوم يعتمد الرصيد الحالي، ولتاريخ سابق تُعكس الحركات اللاحقة.
                        var balance = MoneyMath.D(product, "currentQty") - later;
                        sumOpen += open; sumIn += incoming; sumOut += outgoing; sumBalance += balance;
                        var row = Row(S(product, "id"), S(product, "code"), to, S(product, "name"), "حركة صنف", balance, balance.ToString("0.##", CultureInfo.InvariantCulture));
                        row.MinStock = open.ToString("0.##", CultureInfo.InvariantCulture);
                        row.NetQuantity = incoming.ToString("0.##", CultureInfo.InvariantCulture);
                        row.ReturnedQuantity = outgoing.ToString("0.##", CultureInfo.InvariantCulture);
                        list.Add(row);
                    }
                    return Result(list, "الرصيد الافتتاحي والوارد والمنصرف والرصيد لكل صنف خلال الفترة.",
                        Tuple.Create("الرصيد", sumBalance), Tuple.Create("الافتتاحي", sumOpen), Tuple.Create("الوارد", sumIn), Tuple.Create("المنصرف", sumOut));
                }
                case "sales_by_product_rep":
                case "purchases_by_product_rep":
                {
                    var purchaseMode = key == "purchases_by_product_rep";
                    var saleMode = !purchaseMode;
                    var includedKinds = purchaseMode ? new[] { "purchase" } : new[] { "sale" };
                    var map = new Dictionary<string, double[]>(StringComparer.Ordinal);
                    var linkedReturnIds = new HashSet<string>(transactions
                        .Where(x => (purchaseMode ? S(x, "type") == "purchase_return" : (S(x, "type") == "sale_return" || S(x, "type") == "sales_return")) &&
                            !String.IsNullOrWhiteSpace(S(x, "invoiceId")))
                        .Select(x => S(x, "invoiceId")), StringComparer.Ordinal);

                    foreach (var inv in periodInvoices.Where(x => includedKinds.Contains(S(x, "kind"))))
                    {
                        var items = (inv["items"] as JArray ?? new JArray()).OfType<JObject>()
                            .Where(x => key != "products_perf" || !IsServiceReportItem(x)).ToList();
                        var qtyByProduct = items.GroupBy(ReportItemKey, StringComparer.Ordinal)
                            .ToDictionary(g => g.Key, g => g.Sum(x => Math.Max(0d, D(x, "qty"))), StringComparer.Ordinal);
                        var returned = inv["returnedQuantities"] as JObject;
                        var invoiceHasLinkedReturn = linkedReturnIds.Contains(S(inv, "id"));
                        var itemBase = items.Sum(EffectiveItemLineTotal);
                        var invoiceDiscount = Math.Max(0d, D(inv, "discount"));
                        var includedTax = MoneyMath.B(inv, "taxIncluded") ? Math.Max(0d, D(inv, "tax")) : 0d;
                        var discountRatio = itemBase > 0.000001d ? Math.Max(0d, itemBase - invoiceDiscount - (key == "products_perf" ? includedTax : 0d)) / itemBase : 1d;

                        foreach (var item in items)
                        {
                            var id = ReportItemKey(item);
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
                            values[0] += netQty;
                            values[1] += netQty * unitNet;
                            values[2] += netQty * unitCost;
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
                    foreach (var returnInvoice in periodInvoices.Where(x => { var k = S(x, "kind"); return k == standaloneReturnKind || (!purchaseMode && k == "sales_return"); }))
                    {
                        var returnSubtotal = EffectiveInvoiceSubtotal(returnInvoice);
                        var returnIncludedTax = MoneyMath.B(returnInvoice, "taxIncluded") ? Math.Max(0d, D(returnInvoice, "tax")) : 0d;
                        var returnNetRatio = returnSubtotal > 0.000001d ? Math.Max(0d, returnSubtotal - Math.Max(0d, D(returnInvoice, "discount")) - returnIncludedTax) / returnSubtotal : 1d;
                        foreach (var item in (returnInvoice["items"] as JArray ?? new JArray()).OfType<JObject>().Where(x => key != "products_perf" || !IsServiceReportItem(x)))
                        {
                            var id = ReportItemKey(item);
                            if (String.IsNullOrWhiteSpace(id)) continue;
                            double[] values; if (!map.TryGetValue(id, out values)) { values = new double[7]; map[id] = values; }
                            var qty = Math.Max(0d, D(item, "qty"));
                            var lineValue = EffectiveItemLineTotal(item) * returnNetRatio;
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
                        ? S(x, "type") == "purchase_return" && !purchaseReturnDocumentIds.Contains(S(x, "invoiceId"))
                        : (S(x, "type") == "sale_return" || S(x, "type") == "sales_return") &&
                            !saleReturnDocumentIds.Contains(S(x, "invoiceId"))).ToList();
                    var processedMovementIds = new HashSet<string>(StringComparer.Ordinal);
                    var returnTxCountByOriginal = selectedReturnTransactions.GroupBy(x => S(x, "invoiceId"), StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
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
                                    var origIncludedTax = MoneyMath.B(originalInvoice, "taxIncluded") ? Math.Max(0d, D(originalInvoice, "tax")) : 0d;
                                    var ratio = D(originalInvoice, "subtotal") > 0.000001d
                                        ? Math.Max(0d, D(originalInvoice, "subtotal") - D(originalInvoice, "discount") - origIncludedTax) / D(originalInvoice, "subtotal") : 1d;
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
                            foreach (var movement in movements.Where(m => S(m, "docRef") == originalId && S(m, "type") == returnType && InRange(S(m, "date"), from, to) &&
                                (S(m, "returnTransactionId").Length > 0 ? S(m, "returnTransactionId") == S(returnTx, "id") : (returnTxCountByOriginal.ContainsKey(originalId) && returnTxCountByOriginal[originalId] == 1)) &&
                                !String.IsNullOrWhiteSpace(S(m, "id")) && processedMovementIds.Add(S(m, "id"))))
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
                                    var origIncludedTax = MoneyMath.B(originalInvoice, "taxIncluded") ? Math.Max(0d, D(originalInvoice, "tax")) : 0d;
                                    var ratio = invoiceSubtotal > 0.000001d
                                        ? Math.Max(0d, invoiceSubtotal - D(originalInvoice, "discount") - origIncludedTax) / invoiceSubtotal : 1d;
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

                    if (key == "products_perf")
                    {
                        foreach (var product in products.Where(x => Active(x) && !String.IsNullOrWhiteSpace(S(x, "id"))))
                            if (!map.ContainsKey(S(product, "id"))) map[S(product, "id")] = new double[7];
                    }

                    double grandProductTotal = 0d;
                    var rows = map.Select(kv =>
                    {
                        var product = products.FirstOrDefault(x => S(x, "id") == kv.Key);
                        var name = product == null ? ReportItemName(periodInvoices, kv.Key) : S(product, "name", kv.Key);
                        var value = key == "products_perf" ? kv.Value[1] - kv.Value[2] : kv.Value[1];
                        grandProductTotal += value;
                        var margin = kv.Value[1] > 0.000001d ? (value / kv.Value[1]) * 100d : 0d;
                        var reportRow = Row(kv.Key, kv.Key, "", name, purchaseMode ? "مشتريات" : "مبيعات", value,
                            N(kv.Value[0]) + " وحدة", "صافي القيمة " + N(kv.Value[1]) + " • التكلفة " + N(kv.Value[2]) + " • الهامش " + N(margin) + "%");
                        reportRow.UnitName = product == null ? "وحدة" : S(product, "unitName", S(product, "unit", "وحدة"));
                        reportRow.Subtotal = N(kv.Value[1]);
                        reportRow.Cost = N(kv.Value[2]);
                        var currentQuantity = product == null ? 0d : qtyAsOf(product);
                        var currentUnitCost = product == null ? 0d : CompositeProductEngine.ResolveCost(product, products, store);
                        reportRow.InventoryValue = N(currentQuantity * Math.Max(0d, currentUnitCost));
                        reportRow.Quantity = N(kv.Value[0]) + " " + reportRow.UnitName;
                        reportRow.NetQuantity = N(kv.Value[0]);
                        reportRow.ReturnedQuantity = N(kv.Value[3]);
                        reportRow.GrossAmount = N(kv.Value[6]);
                        reportRow.ReturnedAmount = N(kv.Value[4]);
                        return reportRow;
                    }).OrderByDescending(x => Parse(x.Total)).ToList();
                    return Result(rows, key == "products_perf" ? "ربحية الأصناف بعد استبعاد خدمات البرمجة والطباعة واحتساب المرتجعات بتاريخها، مع عرض هامش الربح التقديري." : key == "sales_by_product_rep" ? "كميات وقيمة مبيعات الأصناف بعد المرتجعات، مع استبعاد بنود الخدمات غير المخزنية." : "كميات وقيمة مشتريات الأصناف بعد مرتجعات الشراء، مع استبعاد بنود الخدمات غير المخزنية.", Tuple.Create("إجمالي القيمة", grandProductTotal));
                }
                case "low_stock":
                {
                    var hasDefaultMin = store != null && store["defaultMinStock"] != null && store["defaultMinStock"].Type != JTokenType.Null;
                    var defaultMin = Math.Max(0d, hasDefaultMin ? D(store, "defaultMinStock") : 5d);
                    // Android's low-stock report includes composite availability across all warehouses.
                    var warehouseId = "ALL";
                    double suggestedCostTotal = 0d;
                    var rows = products.Where(p => p != null && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived")).Select(p => new
                    {
                        Product = p,
                        Available = MoneyMath.B(p, "isComposite") ? CompositeProductEngine.AvailableQuantity(p, products, warehouseId) : qtyAsOf(p),
                        Minimum = D(p, "minStock") > 0d ? D(p, "minStock") : defaultMin
                    }).Where(x => x.Available <= x.Minimum).Select(x =>
                    {
                        var cost = CompositeProductEngine.ResolveCost(x.Product, products, store);
                        var suggested = Math.Max(1d, (x.Minimum * 2d) - x.Available);
                        suggestedCostTotal += suggested * cost;
                        var row = Row(S(x.Product, "id"), S(x.Product, "barcode"), "", S(x.Product, "name"), "مخزون منخفض", x.Available,
                            "الحد " + N(x.Minimum), "مقترح شراء " + N(suggested) + " • تكلفة التزويد " + N(suggested * cost));
                        row.Quantity = N(x.Available) + " " + S(x.Product, "unitName", S(x.Product, "unit", "وحدة"));
                        row.MinStock = N(x.Minimum) + " " + S(x.Product, "unitName", S(x.Product, "unit", "وحدة"));
                        row.Cost = N(cost);
                        row.RemainingAmount = N(suggested * cost);
                        row.Details = "الكمية المقترحة: " + N(suggested);
                        row.Status = x.Available <= 0.005d ? "نفد" : "منخفض";
                        return row;
                    }).OrderBy(x => Parse(x.Total)).ToList();
                    var suggestedCost = suggestedCostTotal;
                    return Result(rows, "الأصناف التي بلغت الحد الأدنى عبر إجمالي المخازن، مع احتساب الكمية المتاحة للصنف المركب. الكمية المقترحة ترفع الرصيد إلى ضعفي الحد الأدنى على الأقل.", Tuple.Create("عدد الأصناف", (double)rows.Count), Tuple.Create("تكلفة التزويد المقترحة", suggestedCost));
                }
                case "cashboxes_banks_rep":
                {
                    var rows = new List<CloudRow>();
                    double totalOpening = 0d, totalIn = 0d, totalOut = 0d, totalEnding = 0d;
                    var cashLinesByAccount = new Dictionary<string, List<Tuple<JObject, JObject, bool>>>(StringComparer.Ordinal);
                    foreach (var tx in periodTransactions)
                    {
                        var invFlag = DoubleEntryAndBalanceEngine.IsInvertedDebitPartyTransaction(tx, accountsById);
                        foreach (var line in (tx["lines"] as JArray ?? new JArray()).OfType<JObject>())
                        {
                            var accId = S(line, "accountId");
                            if (accId.Length == 0) continue;
                            List<Tuple<JObject, JObject, bool>> bucket;
                            if (!cashLinesByAccount.TryGetValue(accId, out bucket))
                            {
                                bucket = new List<Tuple<JObject, JObject, bool>>();
                                cashLinesByAccount[accId] = bucket;
                            }
                            bucket.Add(Tuple.Create(tx, line, invFlag));
                        }
                    }
                    foreach (var account in accounts.Where(x => new[] { "cashbox", "bank", "wallet" }.Contains(S(x, "category"))))
                    {
                        var id = S(account, "id");
                        var ending = allBalances.ContainsKey(id) ? allBalances[id] : D(account, "openingBalance");
                        double periodDelta = 0d, incoming = 0d, outgoing = 0d;
                        List<Tuple<JObject, JObject, bool>> bucket;
                        if (cashLinesByAccount.TryGetValue(id, out bucket))
                        {
                            foreach (var item in bucket)
                            {
                                var net = DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(account, item.Item1, D(item.Item2, "debit"), D(item.Item2, "credit"), item.Item3);
                                periodDelta += net;
                                if (net > 0.005d) incoming += net;
                                else if (net < -0.005d) outgoing += Math.Abs(net);
                            }
                        }
                        var opening = ending - periodDelta;
                        var cashKind = S(account, "category") == "bank" ? "بنك" : S(account, "category") == "wallet" ? "محفظة" : "صندوق";
                        rows.Add(new CloudRow { Id = id, Reference = S(account, "code"), Name = S(account, "name"), Type = cashKind,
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
                    double grandExpensesTotal = 0d;
                    var expenseTransactions = periodTransactions.Where(x => S(x, "type") != "opening" && S(x, "type") != "opening_balance").ToList();
                    var expenseEntriesByAccount = new Dictionary<string, List<double>>(StringComparer.Ordinal);
                    foreach (var tx in expenseTransactions)
                    foreach (var line in (tx["lines"] as JArray ?? new JArray()).OfType<JObject>())
                    {
                        var accId = S(line, "accountId");
                        if (accId.Length == 0) continue;
                        var amount = D(line, "debit") - D(line, "credit");
                        if (Math.Abs(amount) <= 0.005d) continue;
                        List<double> list;
                        if (!expenseEntriesByAccount.TryGetValue(accId, out list))
                        {
                            list = new List<double>();
                            expenseEntriesByAccount[accId] = list;
                        }
                        list.Add(amount);
                    }
                    foreach (var account in accounts.Where(x => S(x, "category") == "expense" || S(x, "category") == "daily_expense"))
                    {
                        var accountId = S(account, "id");
                        List<double> entries;
                        if (!expenseEntriesByAccount.TryGetValue(accountId, out entries)) entries = new List<double>();
                        var amountTotal = entries.Sum();
                        if (Math.Abs(amountTotal) <= 0.005d && entries.Count == 0) continue;
                        grandExpensesTotal += amountTotal;
                        var row = Row(accountId, S(account, "code"), "", S(account, "name"),
                            S(account, "category") == "daily_expense" ? "مصروف يومي" : "مصروف تشغيلي", amountTotal);
                        row.ItemCount = entries.Count.ToString(CultureInfo.InvariantCulture);
                        rows.Add(row);
                    }
                    rows = rows.OrderByDescending(x => Parse(x.Total)).ToList();
                    return Result(rows, "تجميع المصروفات بحسب حساب المصروف، مع عدد الحركات وإجمالي كل حساب، مثل تقرير أندرويد.",
                        Tuple.Create("عدد الحسابات", (double)rows.Count), Tuple.Create("إجمالي المصروفات", grandExpensesTotal));
                }
                case "daily_journal_rep":
                {
                    var rows = new List<CloudRow>();
                    var journalEntries = dailyJournalEntries.Where(x => InRange(S(x, "date"), from, to)).ToList();
                    double journalTotal = 0d, journalPaid = 0d, journalUnpaid = 0d;
                    foreach (var entry in journalEntries.OrderBy(x => S(x, "date"), StringComparer.Ordinal).ThenBy(x => S(x, "time"), StringComparer.Ordinal))
                    {
                        var amount = Math.Max(0d, D(entry, "amount"));
                        var paidFlag = MoneyMath.B(entry, "isPaid") || String.Equals(S(entry, "status"), "paid", StringComparison.OrdinalIgnoreCase) ||
                            (amount > 0d && D(entry, "paidAmount") >= amount - 0.005d);
                        var paid = paidFlag ? amount : Math.Min(amount, Math.Max(0d, D(entry, "paidAmount")));
                        var unpaid = paidFlag ? 0d : Math.Max(0d, amount - paid);
                        journalTotal += amount; journalPaid += paid; journalUnpaid += unpaid;
                        rows.Add(new CloudRow
                        {
                            Id = S(entry, "id"), Reference = S(entry, "txId", S(entry, "id")), Date = S(entry, "date"),
                            Time = S(entry, "time"), Name = S(entry, "name"), Type = "دفتر يومية",
                            Subtotal = N(amount), Total = N(amount), PaidAmount = N(paid), RemainingAmount = N(unpaid),
                            Status = paidFlag ? "مسدد (" + S(entry, "paidDate") + ")" : paid > 0d ? "مسدد جزئياً (" + N(paid) + ")" : "غير مسدد",
                            Details = S(entry, "details", S(entry, "notes")),
                            InvoiceReference = S(entry, "txId"), RawJson = entry.ToString(Newtonsoft.Json.Formatting.None)
                        });
                    }
                    rows = rows.OrderBy(x => x.Date, StringComparer.Ordinal).ThenBy(x => x.Time, StringComparer.Ordinal).ToList();
                    return Result(rows, "يعرض التقرير سجلات دفتر اليومية المسددة وغير المسددة مع التفاصيل والحالة والمبلغ، دون خلطها بقيود الأستاذ العام.",
                        Tuple.Create("الإجمالي", journalTotal), Tuple.Create("المسدد", journalPaid),
                        Tuple.Create("غير المسدد", journalUnpaid));
                }
                case "cashflow_rep":
                {
                    var cashIds = new HashSet<string>(accounts.Where(x => new[] { "cashbox", "bank", "wallet" }.Contains(S(x, "category"))).Select(x => S(x, "id")), StringComparer.Ordinal);
                    var rows = new List<CloudRow>(); double inflow = 0d, outflow = 0d;
                    foreach (var tx in periodTransactions.OrderBy(x => S(x, "date"), StringComparer.Ordinal).ThenBy(x => S(x, "time"), StringComparer.Ordinal))
                    {
                        var cashLines = (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(line => cashIds.Contains(S(line, "accountId"))).ToList();
                        if (cashLines.Count == 0) continue;
                        var rawDebit = cashLines.Sum(line => D(line, "debit"));
                        var rawCredit = cashLines.Sum(line => D(line, "credit"));
                        var netEffect = MoneyMath.B(tx, "supplierCashLahuAlayhV39") ? rawCredit - rawDebit : rawDebit - rawCredit;
                        if (Math.Abs(netEffect) <= 0.005d) continue;
                        if (netEffect > 0d) inflow += netEffect; else outflow += Math.Abs(netEffect);
                        var row = Row(S(tx, "id"), S(tx, "docRef"), S(tx, "date"), S(tx, "description"),
                            netEffect > 0d ? "وارد (+)" : "صادر (-)", Math.Abs(netEffect));
                        row.Details = S(tx, "description");
                        rows.Add(row);
                    }
                    return Result(rows, "التدفقات النقدية بحسب القيود التي أثرت فعلياً في الصناديق والبنوك والمحافظ خلال الفترة، كل قيد في صف مستقل.",
                        Tuple.Create("التدفقات الداخلة", inflow), Tuple.Create("التدفقات الخارجة", outflow), Tuple.Create("صافي التدفق", inflow - outflow));
                }
                case "debt_aging":
                {
                    DateTime asOf;
                    if (!DateTime.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out asOf))
                        throw new InvalidOperationException("تاريخ نهاية الفترة غير صالح لتقرير أعمار الديون.");
                    var asOfText = asOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var debtInvoices = invoices.Where(x =>
                    {
                        var invoiceDate = ServiceDailyInvoiceEngine.NormalizeDateStrict(S(x, "date"));
                        return invoiceDate.Length == 10 && String.CompareOrdinal(invoiceDate, asOfText) <= 0;
                    }).ToList();
                    var asOfTransactions = transactions.Where(x =>
                    {
                        var transactionDate = ServiceDailyInvoiceEngine.NormalizeDateStrict(S(x, "date"));
                        return transactionDate.Length == 10 && String.CompareOrdinal(transactionDate, asOfText) <= 0;
                    }).ToList();
                    var debtBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, asOfTransactions, false, debtInvoices, store, (store == null ? null : store["annualClosings"] as JArray)?.OfType<JObject>());
                    var validTransactions = transactions.Where(tx => !IsOpeningCarriedForward(tx, store))
                        .OrderBy(x => ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), StringComparer.Ordinal)
                        .ThenBy(x => S(x, "time"), StringComparer.Ordinal).ThenBy(x => D(x, "timestamp")).ToList();
                    var explicitOpeningTargets = new HashSet<string>(StringComparer.Ordinal);
                    var debtTxByParty = new Dictionary<string, List<Tuple<JObject, double>>>(StringComparer.Ordinal);
                    var debtAccountsById = accounts.Where(a => !String.IsNullOrWhiteSpace(S(a, "id")))
                        .GroupBy(a => S(a, "id"), StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                    foreach (var tx in validTransactions)
                    {
                        var txDate = ServiceDailyInvoiceEngine.NormalizeDateStrict(S(tx, "date"));
                        if (txDate.Length != 10 || String.CompareOrdinal(txDate, asOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) > 0)
                            continue;
                        var txType = S(tx, "type");
                        if (txType == "opening" || txType == "opening_balance")
                        {
                            var targetId = ResolveOpeningTargetAccountId(tx);
                            if (!String.IsNullOrWhiteSpace(targetId)) explicitOpeningTargets.Add(targetId);
                        }
                        var lines = tx["lines"] as JArray;
                        if (lines == null) continue;
                        var inverted = IsTrialInvertedPartyTransaction(tx, debtAccountsById, store);
                        foreach (var line in lines.OfType<JObject>())
                        {
                            var lineAccId = S(line, "accountId");
                            if (String.IsNullOrWhiteSpace(lineAccId)) continue;
                            JObject lineAcc;
                            if (!debtAccountsById.TryGetValue(lineAccId, out lineAcc)) continue;
                            var cat = S(lineAcc, "category");
                            if (cat != "customer" && cat != "customers") continue;
                            var debit = D(line, "debit");
                            var credit = D(line, "credit");
                            var delta = DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(lineAcc, tx, debit, credit, inverted, true);
                            List<Tuple<JObject, double>> list;
                            if (!debtTxByParty.TryGetValue(lineAccId, out list))
                            {
                                list = new List<Tuple<JObject, double>>();
                                debtTxByParty[lineAccId] = list;
                            }
                            list.Add(Tuple.Create(tx, delta));
                        }
                    }
                    var rows = new List<CloudRow>();
                    double customerDebtTotal = 0d;
                    foreach (var party in accounts.Where(x =>
                        (S(x, "category") == "customer" || S(x, "category") == "customers") &&
                        S(x, "id") != "ACC-CUST-CASH"))
                    {
                        var category = S(party, "category");
                        var isCustomer = category == "customer" || category == "customers";
                        var partyId = S(party, "id");
                        var signedBalance = debtBalances.ContainsKey(partyId) ? debtBalances[partyId] : D(party, "openingBalance");
                        var debt = Math.Max(0d, -signedBalance);
                        if (debt <= 0.01d) continue;
                        var lots = new LinkedList<DebtLot>();
                        // Suppress the account's cached opening balance when an explicit opening
                        // journal already targets it. That journal itself will be included below.
                        var hasExplicitOpening = explicitOpeningTargets.Contains(partyId);
                        var openingBalance = hasExplicitOpening ? 0d : D(party, "openingBalance");
                        var openingDebt = isCustomer ? Math.Max(0d, -openingBalance) : Math.Max(0d, openingBalance);
                        var existingCredit = isCustomer ? Math.Max(0d, openingBalance) : Math.Max(0d, -openingBalance);
                        if (openingDebt > 0.005d)
                        {
                            var openingDate = DateFromToken(party["createdAt"]);
                            if (openingDate.Length == 0)
                            {
                                var expectedKind = isCustomer ? "sale" : "purchase";
                                var firstInvoice = debtInvoices.Where(x => S(x, "kind") == expectedKind &&
                                    (S(x, "partyId") == partyId || S(x, "accountId") == partyId) && D(x, "remainingAmount") > 0.005d)
                                    .OrderBy(x => ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), StringComparer.Ordinal).FirstOrDefault();
                                openingDate = firstInvoice == null ? String.Empty : ServiceDailyInvoiceEngine.NormalizeDate(S(firstInvoice, "date"));
                            }
                            lots.AddLast(new DebtLot { Date = openingDate, Amount = openingDebt });
                        }
                        List<Tuple<JObject, double>> partyTxDeltas;
                        if (debtTxByParty.TryGetValue(partyId, out partyTxDeltas))
                        foreach (var pair in partyTxDeltas)
                        {
                            var tx = pair.Item1;
                            var signedDelta = pair.Item2;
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
                            var oldestInvoice = debtInvoices.Where(x => S(x, "kind") == expectedKind &&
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
                        var hasValidDate = DateTime.TryParseExact(oldestDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out firstDebtDate);
                        var ageDays = hasValidDate ? Math.Max(0, (asOf.Date - firstDebtDate.Date).Days) : 0;
                        var agingBreakdown = "0–30: " + N(age0To30) + " • 31–60: " + N(age31To60) +
                            " • 61–90: " + N(age61To90) + " • أكثر من 90: " + N(ageOver90) +
                            (unknownAge > 0.005d ? " • تاريخ غير محدد: " + N(unknownAge) : String.Empty);
                        var ageBand = !hasValidDate ? "تاريخ غير محدد" : ageDays <= 0 ? "حالي" : ageDays <= 30 ? "1-30 يوم" : ageDays <= 60 ? "31-60 يوم" : ageDays <= 90 ? "61-90 يوم" : "+90 يوم";
                        var debtRow = Row(partyId, S(party, "phone"), oldestDate, S(party, "name"), isCustomer ? "مبالغ لنا لدى العميل" : "مبالغ علينا للمورد", debt,
                            ageDays.ToString(CultureInfo.InvariantCulture) + " يوم", agingBreakdown);
                        debtRow.Phone = S(party, "phone");
                        debtRow.PaymentMethod = ageBand;
                        debtRow.Details = agingBreakdown;
                        if (isCustomer) customerDebtTotal += debt;
                        rows.Add(debtRow);
                    }
                    rows = rows.OrderByDescending(x => Parse(x.Total)).ToList();
                    return Result(rows, "أعمار ديون العملاء حتى تاريخ اليوم، مع توزيع الرصيد المفتوح على الحركات والمدفوعات بطريقة FIFO ومعالجة الرصيد الافتتاحي.",
                        Tuple.Create("عدد العملاء أصحاب الرصيد المستحق", (double)rows.Count), Tuple.Create("إجمالي الديون المتأخرة", customerDebtTotal));
                }
                case "daily_summary_rep":
                {
                    // The Android daily-summary report is transaction-ledger based. A consolidated
                    // programming/printing invoice therefore contributes through its single journal
                    // transaction, not once as an invoice and again as individual source records.
                    // Same filter as Android: opening entries count unless an annual closing already carried them.
                    var inactiveSummaryInvoiceIds = new HashSet<string>(invoices.Where(x => !Active(x)).Select(x => S(x, "id")), StringComparer.Ordinal);
                    var summaryTransactions = periodTransactions.Where(x =>
                        String.IsNullOrWhiteSpace(S(x, "annualClosingId")) && !IsOpeningCarriedForward(x, store) &&
                        !inactiveSummaryInvoiceIds.Contains(S(x, "invoiceId")))
                        .OrderBy(x => ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date")), StringComparer.Ordinal)
                        .ThenBy(x => S(x, "time"), StringComparer.Ordinal).ToList();
                    var rows = summaryTransactions.Select(x => new CloudRow
                    {
                        Id = S(x, "id"), Reference = S(x, "docRef"), Date = S(x, "date"),
                        Name = S(x, "description"), Details = S(x, "description"), Type = S(x, "typeLabel", S(x, "type")), Total = N(D(x, "amount")),
                        ItemCount = (x["lines"] as JArray ?? new JArray()).Count.ToString(CultureInfo.InvariantCulture),
                        Status = S(x, "invoiceId").StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal) ? "فاتورة خدمات مجمعة" : S(x, "user"),
                        InvoiceReference = S(x, "invoiceId"), RawJson = x.ToString(Newtonsoft.Json.Formatting.None)
                    }).ToList();
                    var serviceRecordIds = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var inv in periodInvoices.Where(x => MoneyMath.B(x, "isProgrammingAndPrintingDailyInvoiceV31") || S(x, "id").StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal)))
                        foreach (var item in (inv["items"] as JArray ?? new JArray()).OfType<JObject>())
                            if (!String.IsNullOrWhiteSpace(S(item, "sourceRecordId"))) serviceRecordIds.Add(S(item, "sourceRecordId"));
                    var printPaperCount = printing.Where(x => InRange(S(x, "date"), from, to)).Sum(x => D(x, "paperCount"));
                    return Result(rows, "ملخص الفترة من قيود اليومية الفعلية؛ كل فاتورة (بما فيها فاتورة البرمجة والطباعة المجمعة) تظهر من قيدها مرة واحدة، ولا تُضاف سجلات المصدر بقيم مالية مكررة. عدد أوراق الطباعة: " + printPaperCount.ToString("N0", CultureInfo.InvariantCulture) + ".", Tuple.Create("إجمالي مبالغ القيود", summaryTransactions.Sum(x => D(x, "amount"))), Tuple.Create("عدد القيود", (double)rows.Count), Tuple.Create("عدد سجلات الخدمة المضمّنة", (double)serviceRecordIds.Count));
                }
                case "balance_sheet":
                {
                    // Android V1.3.77 defines this key as a true trial balance: period debits,
                    // period credits and the signed account balance, not an assets/liabilities sheet.
                    var validTransactions = transactions.Where(tx => !IsOpeningCarriedForward(tx, store) &&
                        ServiceDailyInvoiceEngine.NormalizeDateStrict(S(tx, "date")).Length == 10 &&
                        String.CompareOrdinal(ServiceDailyInvoiceEngine.NormalizeDateStrict(S(tx, "date")), to) <= 0).ToList();
                    var accountsWithMoves = new HashSet<string>(validTransactions
                        .SelectMany(tx => (tx["lines"] as JArray ?? new JArray()).OfType<JObject>())
                        .Select(line => S(line, "accountId"))
                        .Where(id => !String.IsNullOrWhiteSpace(id)), StringComparer.Ordinal);
                    var trialAccounts = allAccountRows.Where(a =>
                    {
                        var id = S(a, "id");
                        var currentlyActive = !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") &&
                            (a["active"] == null || MoneyMath.B(a, "active"));
                        return currentlyActive || accountsWithMoves.Contains(id);
                    }).GroupBy(a => S(a, "id"), StringComparer.Ordinal).Select(g => g.First()).ToList();
                    var trialAccountsById = trialAccounts.Where(a => !String.IsNullOrWhiteSpace(S(a, "id")))
                        .GroupBy(a => S(a, "id"), StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                    // Android resolves party-account semantics from the full account catalog,
                    // including archived/inactive parties referenced by historical journal lines.
                    var allTrialAccountsById = allAccountRows.Where(a => !String.IsNullOrWhiteSpace(S(a, "id")))
                        .GroupBy(a => S(a, "id"), StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
                    var activeTrialTransactions = validTransactions.Where(x => InRange(S(x, "date"), from, to)).ToList();
                    var priorTrialTransactions = String.IsNullOrWhiteSpace(from) ? new List<JObject>() : validTransactions
                        .Where(x =>
                        {
                            var txDate = ServiceDailyInvoiceEngine.NormalizeDate(S(x, "date"));
                            return !String.IsNullOrWhiteSpace(txDate) && String.CompareOrdinal(txDate, from) < 0;
                        }).ToList();
                    var hasExplicitOpening = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var tx in validTransactions.Where(x => S(x, "type") == "opening" || S(x, "type") == "opening_balance"))
                    {
                        var openingDate = ServiceDailyInvoiceEngine.NormalizeDate(S(tx, "date"));
                        if (String.IsNullOrWhiteSpace(to) || String.IsNullOrWhiteSpace(openingDate) || String.CompareOrdinal(openingDate, to) > 0) continue;
                        var targetId = ResolveOpeningTargetAccountId(tx);
                        if (!String.IsNullOrWhiteSpace(targetId)) hasExplicitOpening.Add(targetId);
                    }

                    var trialLinesByAccount = new Dictionary<string, List<Tuple<JObject, JObject, bool>>>(StringComparer.Ordinal);
                    foreach (var tx in priorTrialTransactions.Concat(activeTrialTransactions))
                    {
                        var lines = tx["lines"] as JArray;
                        if (lines == null) continue;
                        var inverted = IsTrialInvertedPartyTransaction(tx, allTrialAccountsById, store);
                        foreach (var line in lines.OfType<JObject>())
                        {
                            var lineAccId = S(line, "accountId");
                            if (String.IsNullOrWhiteSpace(lineAccId)) continue;
                            List<Tuple<JObject, JObject, bool>> list;
                            if (!trialLinesByAccount.TryGetValue(lineAccId, out list))
                            {
                                list = new List<Tuple<JObject, JObject, bool>>();
                                trialLinesByAccount[lineAccId] = list;
                            }
                            list.Add(Tuple.Create(tx, line, inverted));
                        }
                    }

                    double grandDebit = 0d, grandCredit = 0d, totalOpeningDebit = 0d, totalOpeningCredit = 0d;
                    var rows = new List<CloudRow>();
                    foreach (var account in trialAccounts)
                    {
                        var accountId = S(account, "id");
                        if (String.IsNullOrWhiteSpace(accountId)) continue;
                        var category = S(account, "category");
                        var nature = String.IsNullOrWhiteSpace(S(account, "nature")) ? "debit" : S(account, "nature");
                        var isDebitParty = IsTrialDebitPartyAccount(account, store);
                        var isPartyAccount = category == "supplier" || category == "suppliers" || isDebitParty;
                        var baseOpening = hasExplicitOpening.Contains(accountId) ? 0d : D(account, "openingBalance");
                        double openingDebit, openingCredit;
                        ResolveOpeningSides(baseOpening, nature, isPartyAccount, out openingDebit, out openingCredit);
                        totalOpeningDebit += openingDebit;
                        totalOpeningCredit += openingCredit;

                        double sumDebit = openingDebit, sumCredit = openingCredit, net = baseOpening;
                        List<Tuple<JObject, JObject, bool>> accountLines;
                        if (trialLinesByAccount.TryGetValue(accountId, out accountLines))
                        {
                            foreach (var entry in accountLines)
                            {
                                var tx = entry.Item1;
                                var line = entry.Item2;
                                var inverted = entry.Item3;
                                var debit = D(line, "debit"); var credit = D(line, "credit");
                                sumDebit += inverted ? credit : debit;
                                sumCredit += inverted ? debit : credit;
                                net += DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(account, tx, debit, credit, inverted, isDebitParty);
                            }
                        }
                        grandDebit += sumDebit;
                        grandCredit += sumCredit;
                        var statusValue = (category == "expense" || category == "daily_expense") ? -net : net;
                        var status = TrialBalanceStatus(account, statusValue);
                        rows.Add(new CloudRow
                        {
                            Id = accountId, Reference = S(account, "code"), Name = S(account, "name"),
                            Type = category, DebitTotal = N(sumDebit), CreditTotal = N(sumCredit),
                            Total = N(Math.Abs(net)) + " (" + status + ")", Status = status, PaymentMethod = nature,
                            RawJson = account.ToString(Newtonsoft.Json.Formatting.None)
                        });
                    }

                    // Retain journal lines whose account record no longer exists, so posted debits
                    // and credits are not silently omitted from the trial-balance totals.
                    var orphanIds = new HashSet<string>(accountsWithMoves.Where(id => !trialAccountsById.ContainsKey(id)), StringComparer.Ordinal);
                    if (orphanIds.Count > 0)
                    {
                        double orphanDebit = 0d, orphanCredit = 0d;
                        foreach (var orphanId in orphanIds)
                        {
                            List<Tuple<JObject, JObject, bool>> orphanLines;
                            if (!trialLinesByAccount.TryGetValue(orphanId, out orphanLines)) continue;
                            foreach (var entry in orphanLines)
                            {
                                var line = entry.Item2;
                                var inverted = entry.Item3;
                                orphanDebit += inverted ? D(line, "credit") : D(line, "debit");
                                orphanCredit += inverted ? D(line, "debit") : D(line, "credit");
                            }
                        }
                        if (orphanDebit > 0.005d || orphanCredit > 0.005d)
                        {
                            var orphanNet = orphanCredit - orphanDebit;
                            rows.Add(new CloudRow { Id = "trial-balance-orphan", Reference = "9999", Name = "حسابات محذوفة / غير مصنّفة", Type = "غير مصنّف",
                                DebitTotal = N(orphanDebit), CreditTotal = N(orphanCredit), Total = N(Math.Abs(orphanNet)) + " (" + TrialBalanceStatus(null, orphanNet) + ")", Status = TrialBalanceStatus(null, orphanNet) });
                            grandDebit += orphanDebit;
                            grandCredit += orphanCredit;
                        }
                    }

                    // Android's balancing line represents account.openingBalance values that have
                    // not yet been posted as opening journal transactions.
                    var openingDifference = totalOpeningDebit - totalOpeningCredit;
                    if (Math.Abs(openingDifference) > 0.005d)
                    {
                        var balancingDebit = openingDifference < 0d ? Math.Abs(openingDifference) : 0d;
                        var balancingCredit = openingDifference > 0d ? openingDifference : 0d;
                        var balancingNet = balancingCredit - balancingDebit;
                        rows.Add(new CloudRow { Id = "trial-balance-opening", Reference = "3999", Name = "تسوية أرصدة افتتاحية غير مقيدة", Type = "تسوية افتتاحية",
                            DebitTotal = N(balancingDebit), CreditTotal = N(balancingCredit), Total = N(Math.Abs(balancingNet)) + " (" + TrialBalanceStatus(null, balancingNet) + ")", Status = TrialBalanceStatus(null, balancingNet) });
                        grandDebit += balancingDebit;
                        grandCredit += balancingCredit;
                    }
                    if (rows.Count == 0)
                        rows.Add(new CloudRow { Id = "empty", Reference = "—", Name = "لا توجد حسابات", Type = "—", DebitTotal = N(0d), CreditTotal = N(0d), Total = N(0d), Status = "—" });

                    // تدقيق القيد المزدوج (قراءة فقط): يجب أن يتساوى طرفا كل قيد.
                    var unbalanced = validTransactions.Where(tx =>
                    {
                        var lines = (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().ToList();
                        return lines.Count > 0 && Math.Abs(lines.Sum(l => D(l, "debit")) - lines.Sum(l => D(l, "credit"))) > 0.005d;
                    }).ToList();
                    foreach (var tx in unbalanced.Take(100))
                    {
                        var lines = (tx["lines"] as JArray).OfType<JObject>().ToList();
                        var gap = Math.Abs(lines.Sum(l => D(l, "debit")) - lines.Sum(l => D(l, "credit")));
                        rows.Add(new CloudRow { Id = "audit-" + S(tx, "id"), Reference = S(tx, "id"), Date = S(tx, "date"), Type = "summary",
                            Name = "⚠ قيد غير متوازن — الفرق " + gap.ToString("N2", CultureInfo.InvariantCulture) });
                    }
                    if (unbalanced.Count > 0)
                        rows.Add(new CloudRow { Id = "audit-count", Type = "summary", Name = "⚠ عدد القيود غير المتوازنة: " + unbalanced.Count.ToString(CultureInfo.InvariantCulture) });
                    var difference = Math.Abs(grandDebit - grandCredit);
                    return Result(rows,
                        "ميزان المراجعة للفترة من " + from + " إلى " + to + ". يعرض إجمالي الجانب الأول والجانب المقابل لكل حساب مع الرصيد الصافي، ويُظهر الحسابات التي لا يزال لها أثر في القيود حتى عند تعطيلها، ويكشف الأرصدة الافتتاحية غير المرحلة بدلاً من إخفائها.",
                        Tuple.Create("إجمالي الجانب الأول", grandDebit), Tuple.Create("إجمالي الجانب المقابل", grandCredit), Tuple.Create("فرق الميزان", difference));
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
            return Math.Max(0d, lines.OfType<JObject>().Where(x => S(x, "accountId") == "ACC-COST-COGS").Sum(x => D(x, "credit") - D(x, "debit")));
        }

        private static CloudRow InvoiceReportRow(JObject invoice)
        {
            double grossValue, returnedValue, netValue, paidValue, remainingValue;
            return InvoiceReportRow(invoice, out grossValue, out returnedValue, out netValue, out paidValue, out remainingValue);
        }

        private static CloudRow InvoiceReportRow(JObject invoice, out double grossValue, out double returnedValue, out double netValue, out double paidValue, out double remainingValue)
        {
            var items = invoice?["items"] as JArray ?? new JArray();
            var kind = S(invoice, "kind");
            var isReturn = kind.IndexOf("return", StringComparison.OrdinalIgnoreCase) >= 0;
            var invoiceTotal = Math.Max(0d, Math.Abs(D(invoice, "total")));
            grossValue = isReturn ? 0d : invoiceTotal;
            returnedValue = 0d;
            netValue = invoiceTotal;
            paidValue = 0d;
            remainingValue = 0d;

            if (isReturn)
            {
                returnedValue = invoiceTotal;
                netValue = -invoiceTotal;
                paidValue = -Math.Min(invoiceTotal, Math.Max(0d, D(invoice, "paidAmount")));
                remainingValue = -Math.Max(0d, invoiceTotal - Math.Max(0d, D(invoice, "paidAmount")));
            }
            else
            {
                // Same proportional return calculation as Android computeInvoiceNetAfterReturnsV30.
                var returnedQuantities = invoice?["returnedQuantities"] as JObject;
                if (returnedQuantities != null && returnedQuantities.Properties().Any())
                {
                    var subtotal = D(invoice, "subtotal");
                    if (subtotal <= 0.005d)
                        subtotal = items.OfType<JObject>().Sum(x => Math.Max(0d, D(x, "total") > 0.005d
                            ? D(x, "total") : D(x, "qty") * D(x, "price") - D(x, "discount")));
                    var qtyByProduct = items.OfType<JObject>()
                        .GroupBy(x => S(x, "productId", S(x, "name")), StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.Sum(x => Math.Max(0d, D(x, "qty"))), StringComparer.Ordinal);
                    foreach (var item in items.OfType<JObject>())
                    {
                        var productId = S(item, "productId", S(item, "name"));
                        var totalQty = qtyByProduct.ContainsKey(productId) ? qtyByProduct[productId] : Math.Max(0d, D(item, "qty"));
                        var productReturnQty = returnedQuantities[productId] == null ? 0d : Math.Max(0d, MoneyMath.Safe(returnedQuantities[productId]));
                        var returnQty = totalQty > 0.000001d
                            ? Math.Min(Math.Max(0d, D(item, "qty")), productReturnQty * Math.Max(0d, D(item, "qty")) / totalQty)
                            : 0d;
                        var itemQty = Math.Max(0d, D(item, "qty"));
                        var lineTotal = D(item, "total") > 0.005d
                            ? D(item, "total")
                            : Math.Max(0d, itemQty * D(item, "price") - D(item, "discount"));
                        var unitNet = itemQty > 0.000001d ? lineTotal / itemQty : Math.Max(0d, D(item, "price"));
                        returnedValue += returnQty * unitNet;
                    }
                    var returnRatio = subtotal > 0.000001d ? Math.Max(0d, Math.Min(1d, returnedValue / subtotal)) : 0d;
                    netValue = Math.Max(0d, invoiceTotal * (1d - returnRatio));
                    returnedValue = Math.Max(0d, invoiceTotal - netValue);
                }
                if (String.Equals(S(invoice, "status"), "returned", StringComparison.OrdinalIgnoreCase)) { netValue = 0d; returnedValue = invoiceTotal; }
                var remainingBeforePayment = String.Equals(S(invoice, "status"), "returned", StringComparison.OrdinalIgnoreCase)
                    ? 0d : Math.Max(0d, Math.Min(D(invoice, "remainingAmount"), netValue));
                var maxPaid = Math.Max(0d, netValue - remainingBeforePayment);
                paidValue = String.Equals(S(invoice, "status"), "returned", StringComparison.OrdinalIgnoreCase)
                    ? 0d : Math.Min(Math.Max(0d, D(invoice, "paidAmount")), maxPaid);
                remainingValue = String.Equals(S(invoice, "status"), "returned", StringComparison.OrdinalIgnoreCase)
                    ? 0d : Math.Max(0d, netValue - paidValue);
            }

            return new CloudRow
            {
                Id = S(invoice, "id"),
                Reference = S(invoice, "number", S(invoice, "id")),
                Date = S(invoice, "date"),
                Name = S(invoice, "partyName", S(invoice, "accountName", S(invoice, "accountId"))),
                Type = kind,
                PaymentMethod = InvoicePaymentMethodArabic(S(invoice, "paymentMethod")),
                ItemCount = items.Count.ToString(CultureInfo.InvariantCulture),
                Quantity = N(items.OfType<JObject>().Sum(x => D(x, "qty"))),
                Subtotal = N(isReturn ? 0d : invoiceTotal),
                GrossAmount = N(isReturn ? 0d : invoiceTotal),
                ReturnedAmount = N(returnedValue),
                Discount = N(D(invoice, "discount")),
                Tax = N(D(invoice, "tax")),
                Total = N(netValue),
                PaidAmount = N(paidValue),
                RemainingAmount = N(remainingValue),
                Status = S(invoice, "status"),
                InvoiceReference = S(invoice, "id"),
                RawJson = invoice.ToString(Newtonsoft.Json.Formatting.None)
            };
        }

        private static string InvoicePaymentMethodArabic(string value)
        {
            switch ((value ?? String.Empty).Trim().ToLowerInvariant())
            {
                case "cash": return "نقدي";
                case "credit": return "آجل";
                default: return "مختلط";
            }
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
                    GrossAmount = N(0d), ReturnedAmount = N(Math.Abs(amount)), Total = N(-Math.Abs(amount)),
                    PaidAmount = N(-Math.Min(Math.Abs(amount), Math.Max(0d, D(tx, "paidAmount")))),
                    RemainingAmount = N(-Math.Max(0d, Math.Abs(amount) - Math.Max(0d, D(tx, "paidAmount")))),
                    Status = "مرتجع من " + S(invoice, "number", invoiceId),
                    InvoiceReference = invoiceId, RawJson = tx.ToString(Newtonsoft.Json.Formatting.None)
                });
            }
            return result;
        }

        private static double EstimateNetProfit(IList<JObject> invoices, IList<JObject> transactions, IDictionary<string, JObject> accounts, IEnumerable<JObject> dailyClosings = null, IEnumerable<JObject> allInvoices = null, IEnumerable<JObject> allTransactions = null)
        {
            var saleInvoices = invoices.Where(x => S(x, "kind") == "sale").ToList();
            var sales = saleInvoices.Sum(EffectiveInvoiceSubtotal);
            var discounts = saleInvoices.Sum(x => D(x, "discount"));
            var includedTax = saleInvoices.Where(x => MoneyMath.B(x, "taxIncluded")).Sum(x => Math.Max(0d, D(x, "tax")));
            var returnDocs = invoices.Where(x => S(x, "kind") == "sale_return" || S(x, "kind") == "sales_return").ToList();
            var allReturnDocs = (allInvoices ?? invoices).Where(x => S(x, "kind") == "sale_return" || S(x, "kind") == "sales_return").ToList();
            var returnDocIds = new HashSet<string>(allReturnDocs.Select(x => S(x, "id")).Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var allReturnTxs = (allTransactions ?? transactions).Where(x => (S(x, "type") == "sale_return" || S(x, "type") == "sales_return") &&
                !returnDocIds.Contains(S(x, "invoiceId"))).ToList();
            var returnTxs = transactions.Where(x => (S(x, "type") == "sale_return" || S(x, "type") == "sales_return") &&
                !returnDocIds.Contains(S(x, "invoiceId"))).ToList();
            var returnIds = new HashSet<string>(allReturnTxs.Select(x => S(x, "invoiceId")).Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var legacyReturns = saleInvoices.Where(x => !returnIds.Contains(S(x, "id"))).Sum(LegacyReturnedRevenue);
            var returns = returnDocs.Sum(InvoiceNetRevenueExTax) + returnTxs.Sum(ReturnSalesRevenue) + legacyReturns;
            var grossCogs = saleInvoices.Sum(x => returnIds.Contains(S(x, "id")) ? Math.Max(0d, D(x, "totalCost")) :
                String.Equals(S(x, "status"), "returned", StringComparison.OrdinalIgnoreCase) ? 0d : Math.Max(0d, D(x, "totalCost") - LegacyReturnedCost(x)));
            var cogs = Math.Max(0d, grossCogs - returnDocs.Sum(x => Math.Max(0d, D(x, "totalCost"))) - returnTxs.Sum(ReturnSalesCost));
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
        /// <summary>
        /// Android computeProductQtyMapAsOfDate: an open-ended report uses the stored quantity
        /// (negative stock included); a dated one rolls back later movements and never goes below zero.
        /// </summary>
        private static Func<JObject, double> StockAsOf(IEnumerable<JObject> movements, string to)
        {
            if (String.CompareOrdinal(to, "2099-01-01") >= 0) return product => D(product, "currentQty");
            var later = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var movement in movements)
            {
                var id = S(movement, "productId");
                var date = ServiceDailyInvoiceEngine.NormalizeDateStrict(S(movement, "date"));
                if (String.IsNullOrWhiteSpace(id) || date.Length != 10 || String.CompareOrdinal(date, to) <= 0) continue;
                double total;
                later.TryGetValue(id, out total);
                later[id] = total + D(movement, "qtyChange");
            }
            return product =>
            {
                double delta;
                later.TryGetValue(S(product, "id"), out delta);
                return Math.Max(0d, D(product, "currentQty") - delta);
            };
        }

        private static string ReportItemKey(JObject item)
        {
            var id = S(item, "productId");
            if (!String.IsNullOrWhiteSpace(id)) return id;
            var name = S(item, "name").Trim();
            return name.Length == 0 ? String.Empty : "name:" + name.ToLowerInvariant();
        }

        private static string ReportItemName(IEnumerable<JObject> invoices, string key)
        {
            var item = invoices.SelectMany(x => (x["items"] as JArray ?? new JArray()).OfType<JObject>())
                .FirstOrDefault(x => ReportItemKey(x) == key);
            var name = item == null ? String.Empty : S(item, "name");
            return name.Length > 0 ? name : key;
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
            return MoneyMath.TryParseDoubleInput(value, out parsed) ? parsed : 0d;
        }

        // computeInvoiceNetAfterReturnsV30 في الأندرويد.
        private static double InvoiceNetAfterReturns(JObject invoice)
        {
            if (S(invoice, "status") == "returned") return 0d;
            var total = D(invoice, "total");
            var returned = invoice["returnedQuantities"] as JObject;
            if (returned == null || !returned.HasValues) return total;
            var items = (invoice["items"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            Func<JObject, double> qty = i => i["qty"] != null ? D(i, "qty") : D(i, "quantity");
            var sub = D(invoice, "subtotal");
            if (sub <= 0d) sub = items.Sum(i => Math.Max(0d, qty(i) * D(i, "price") - D(i, "discount")));
            var grossReturned = items.Sum(i =>
            {
                var quantity = qty(i);
                var productTotal = items.Where(o => S(o, "productId") == S(i, "productId")).Sum(o => qty(o));
                var returnedQty = productTotal > 1e-6 ? D(returned, S(i, "productId")) * (quantity / productTotal) : 0d;
                var lineTotal = D(i, "total") > 0d ? D(i, "total") : Math.Max(0d, quantity * D(i, "price") - D(i, "discount"));
                return returnedQty * (quantity > 0d ? lineTotal / quantity : D(i, "price"));
            });
            var ratio = sub > 0d ? Math.Min(1d, Math.Max(0d, grossReturned / sub)) : 0d;
            return Math.Max(0d, total * (1d - ratio));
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
            // Match Android 1.3.80: count only positive surplus using surplusAmount -> difference -> differenceAmount fallback,
            // never treating a negative closing deficit as positive revenue.
            return (dailyClosings ?? Enumerable.Empty<JObject>())
                .Where(x => Active(x) && String.IsNullOrWhiteSpace(S(x, "annualClosingId")) && InRange(S(x, "date"), from, to))
                .Sum(x =>
                {
                    double surplus = 0d;
                    if (x["surplusAmount"] != null && x["surplusAmount"].Type != JTokenType.Null)
                        surplus = D(x, "surplusAmount");
                    else if (x["difference"] != null && x["difference"].Type != JTokenType.Null)
                        surplus = D(x, "difference");
                    else if (D(x, "deficitAmount") > 0.005d)
                        surplus = 0d;
                    else
                        surplus = D(x, "differenceAmount");
                    return Math.Max(0d, D(x, "extraBalance")) + Math.Max(0d, surplus);
                });
        }
        private static double OtherRevenueTotal(IEnumerable<JObject> transactions, IDictionary<string, JObject> accounts)
        {
            var list = (transactions ?? Enumerable.Empty<JObject>()).ToList();
            var hasRevenueLedger = accounts.Values.Any(x => S(x, "category").StartsWith("revenue", StringComparison.OrdinalIgnoreCase) && !String.Equals(S(x, "category"), "revenue_contra", StringComparison.OrdinalIgnoreCase) && S(x, "id") != "ACC-REV-SALES");
            if (!hasRevenueLedger)
                return list.Where(x => S(x, "toAccountId") == "ACC-REV-OTHER").Sum(x => Math.Max(0d, D(x, "amount")));
            double total = 0d;
            foreach (var tx in list)
            foreach (var line in (tx["lines"] as JArray ?? new JArray()).OfType<JObject>())
            {
                JObject account;
                if (!accounts.TryGetValue(S(line, "accountId"), out account)) continue;
                var category = S(account, "category");
                if (!category.StartsWith("revenue", StringComparison.OrdinalIgnoreCase) || String.Equals(category, "revenue_contra", StringComparison.OrdinalIgnoreCase) || S(account, "id") == "ACC-REV-SALES") continue;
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
