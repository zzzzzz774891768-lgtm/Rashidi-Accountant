using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Domain
{
    /// <summary>
    /// Ports the core Android V1.3.77 daily-closing auto metrics to WPF.
    /// The account-ledger book balance remains the sole source for actual closing balance;
    /// these figures are descriptive breakdowns and must never be posted a second time.
    /// </summary>
    public static class DailyClosingMetricsEngine
    {
        private const double Epsilon = 0.005d;

        public static JObject Calculate(string date, string cashboxId,
            IEnumerable<JObject> accountSource, IEnumerable<JObject> transactionSource,
            IEnumerable<JObject> invoiceSource, JObject store)
        {
            var cleanDate = ServiceDailyInvoiceEngine.NormalizeDateStrict(date);
            if (cleanDate.Length != 10) throw new InvalidOperationException("تاريخ الإغلاق فارغ أو غير صالح؛ اختر تاريخاً صحيحاً قبل الحساب.");
            var accounts = (accountSource ?? Enumerable.Empty<JObject>()).Where(x => x != null).ToList();
            var transactions = (transactionSource ?? Enumerable.Empty<JObject>()).Where(x => x != null).ToList();
            var invoices = (invoiceSource ?? Enumerable.Empty<JObject>()).Where(x => x != null).ToList();
            var accountMap = accounts.Where(x => !String.IsNullOrWhiteSpace(S(x, "id")))
                .GroupBy(x => S(x, "id"), StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            JObject cash;
            if (!accountMap.TryGetValue(cashboxId ?? String.Empty, out cash))
                throw new InvalidOperationException("تعذر حساب ملخص الإغلاق لأن الصندوق المحدد غير موجود.");

            var inactiveInvoiceIds = new HashSet<string>(
                invoices.Where(x => !IsActive(x)).Select(x => S(x, "id")), StringComparer.Ordinal);
            var dayInvoices = invoices.Where(x => IsActive(x) && Normalize(S(x, "date")).Length == 10 && Normalize(S(x, "date")) == cleanDate).ToList();
            var dayInvoiceById = dayInvoices.Where(x => !String.IsNullOrWhiteSpace(S(x, "id")))
                .GroupBy(x => S(x, "id"), StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            var countedInvoiceTransactionIds = new HashSet<string>(
                dayInvoices.Select(x => S(x, "txId")).Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var dayTransactions = transactions.Where(tx => IsActive(tx) &&
                String.IsNullOrWhiteSpace(S(tx, "annualClosingId")) &&
                S(tx, "type") != "daily_closing_settlement" &&
                S(tx, "type") != "daily_closing_transfer" &&
                String.IsNullOrWhiteSpace(S(tx, "dailyClosingId")) &&
                (String.IsNullOrWhiteSpace(S(tx, "invoiceId")) || !inactiveInvoiceIds.Contains(S(tx, "invoiceId"))) &&
                Normalize(S(tx, "date")).Length == 10 && Normalize(S(tx, "date")) == cleanDate).ToList();

            double creditSales = 0d;
            foreach (var invoice in dayInvoices)
            {
                if (NormalizeInvoiceKind(S(invoice, "kind")) == "sale" && S(invoice, "status") != "returned")
                    creditSales += Math.Max(0d, D(invoice, "remainingAmount"));
            }

            double cashSalesFromTransactions = 0d, cashSalesReturns = 0d;
            double cashPurchasesFromTransactions = 0d, cashPurchaseReturns = 0d;
            double generalExpensesRaw = 0d, dailyExpensesRaw = 0d, cashCustomerDebts = 0d;
            double customerReceipts = 0d, supplierPayments = 0d, nonCashCustomerDebts = 0d;
            double servicesDaily = 0d;
            var invoiceIdsWithDayTransaction = new HashSet<string>(StringComparer.Ordinal);
            // Remaining cash share after core expenses/debts/party receipts is reserved for
            // linked custom fields. This mirrors Android's per-transaction cash cap and avoids
            // letting two custom fields consume the same cash movement twice.
            var coreRemainingCashCapByTxId = new Dictionary<string, double>(StringComparer.Ordinal);

            foreach (var tx in dayTransactions)
            {
                var txId = S(tx, "id");
                var invoiceId = S(tx, "invoiceId");
                JObject linkedInvoice = null;
                var linkedKind = !String.IsNullOrWhiteSpace(invoiceId) && dayInvoiceById.TryGetValue(invoiceId, out linkedInvoice)
                    ? NormalizeInvoiceKind(S(linkedInvoice, "kind")) : String.Empty;
                var type = S(tx, "type");
                var lines = (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().ToList();
                if (!String.IsNullOrWhiteSpace(invoiceId)) invoiceIdsWithDayTransaction.Add(invoiceId);

                // Returns must be recognized on their own transaction date, not on the original invoice date.
                if (type == "sale_return" || type == "sales_return" || type == "purchase_return" ||
                    linkedKind == "sale_return" || linkedKind == "purchase_return")
                {
                    foreach (var line in lines.Where(x => S(x, "accountId") == cashboxId))
                    {
                        if (type == "sale_return" || type == "sales_return" || linkedKind == "sale_return")
                            cashSalesReturns += Math.Max(0d, D(line, "credit"));
                        else
                            cashPurchaseReturns += Math.Max(0d, D(line, "debit"));
                    }
                    continue;
                }

                // Invoice-linked journal transactions are counted once. This also covers legacy invoice IDs.
                if (countedInvoiceTransactionIds.Contains(txId) || type == "sale_invoice" || type == "purchase_invoice")
                {
                    foreach (var line in lines.Where(x => S(x, "accountId") == cashboxId))
                    {
                        if (type == "sale_invoice" || linkedKind == "sale")
                        {
                            cashSalesFromTransactions += Math.Max(0d, D(line, "debit"));
                            if (linkedInvoice != null &&
                                (B(linkedInvoice, "isProgrammingAndPrintingDailyInvoiceV31") || invoiceId.StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal)))
                                servicesDaily += Math.Max(0d, D(line, "debit"));
                        }
                        else if (type == "purchase_invoice" || linkedKind == "purchase")
                            cashPurchasesFromTransactions += Math.Max(0d, D(line, "credit"));
                    }
                    continue;
                }

                var cashLines = lines.Where(x => S(x, "accountId") == cashboxId).ToList();
                var supplierCashConvention = B(tx, "supplierCashLahuAlayhV39");
                var mainCashNet = cashLines.Sum(x => supplierCashConvention
                    ? D(x, "credit") - D(x, "debit")
                    : D(x, "debit") - D(x, "credit"));
                var cashShare = Math.Abs(mainCashNet);

                if (cashShare <= Epsilon)
                {
                    // Customer credit/debt recorded without cash movement is informational only.
                    if (IsExplicitCustomerDebt(tx, type))
                    {
                        foreach (var line in lines)
                        {
                            var party = AccountFor(accountMap, S(line, "accountId"));
                            if (IsCustomerAccount(party) && S(party, "id") != "ACC-CUST-CASH")
                                nonCashCustomerDebts += Math.Abs(D(line, "debit") - D(line, "credit"));
                        }
                    }
                    continue;
                }

                var invertedParty = IsInvertedPartyTransaction(tx, accountMap, store);
                double txGeneralExpense = 0d, txDailyExpense = 0d;
                double txGeneralRefund = 0d, txDailyRefund = 0d;
                foreach (var line in lines)
                {
                    var account = AccountFor(accountMap, S(line, "accountId"));
                    if (account == null) continue;
                    var category = S(account, "category");
                    var isDailyExpense = category == "daily_expense" || S(account, "id") == "ACC-EXP-DAILY";
                    var isGeneralExpense = category == "expense";
                    if (!isDailyExpense && !isGeneralExpense) continue;

                    var lineNet = D(line, "debit") - D(line, "credit");
                    var lineModeForCustom = ResolveCustomLineMode(account, tx, line, lines, invertedParty, true);
                    if (IsCoveredByLinkedCustomField(store, account, lineModeForCustom)) continue;
                    var blankCompound = String.IsNullOrWhiteSpace(S(tx, "partyId")) && lines.Count > 2;
                    var useTransactionMode = !blankCompound && !String.IsNullOrWhiteSpace(S(tx, "lahuAlayhMode")) &&
                        (String.IsNullOrWhiteSpace(S(tx, "partyId")) || S(tx, "partyId") == S(account, "id"));
                    var amount = Math.Abs(lineNet);
                    if (isDailyExpense)
                    {
                        if (type == "expense_refund") txDailyRefund += amount;
                        else if (useTransactionMode && S(tx, "lahuAlayhMode") == "alayh") txDailyExpense += amount;
                        else if (useTransactionMode && S(tx, "lahuAlayhMode") == "lahu") txDailyRefund += amount;
                        else
                        {
                            txDailyExpense += Math.Max(0d, lineNet);
                            txDailyRefund += Math.Max(0d, -lineNet);
                        }
                    }
                    else
                    {
                        if (type == "expense_refund") txGeneralRefund += amount;
                        else if (useTransactionMode && S(tx, "lahuAlayhMode") == "alayh") txGeneralExpense += amount;
                        else if (useTransactionMode && S(tx, "lahuAlayhMode") == "lahu") txGeneralRefund += amount;
                        else
                        {
                            txGeneralExpense += Math.Max(0d, lineNet);
                            txGeneralRefund += Math.Max(0d, -lineNet);
                        }
                    }
                }

                var txCustomerDebt = ComputeCustomerCashDebt(tx, accountMap, mainCashNet);
                // Restrict recognized expense/debt portions to the cash share of this transaction.
                var txOutTotal = txGeneralExpense + txDailyExpense + txCustomerDebt;
                var txInTotal = txGeneralRefund + txDailyRefund;
                var cashOutCap = Math.Max(0d, -mainCashNet);
                var cashInCap = Math.Max(0d, mainCashNet);
                if (mainCashNet < -Epsilon && txOutTotal > Epsilon && txOutTotal - txInTotal > cashOutCap + Epsilon)
                {
                    var scale = Math.Max(0d, Math.Min(1d, (cashOutCap + txInTotal) / txOutTotal));
                    txGeneralExpense *= scale;
                    txDailyExpense *= scale;
                    txCustomerDebt *= scale;
                }
                else if (mainCashNet > Epsilon && txInTotal > Epsilon && txInTotal - txOutTotal > cashInCap + Epsilon)
                {
                    var scale = Math.Max(0d, Math.Min(1d, (cashInCap + txOutTotal) / txInTotal));
                    txGeneralRefund *= scale;
                    txDailyRefund *= scale;
                }

                generalExpensesRaw += txGeneralExpense - txGeneralRefund;
                dailyExpensesRaw += txDailyExpense - txDailyRefund;
                cashCustomerDebts += txCustomerDebt;

                var coreNetCashImpact = txGeneralRefund + txDailyRefund -
                    (txGeneralExpense + txDailyExpense + txCustomerDebt);
                var sameSignCoreImpact = (mainCashNet > Epsilon && coreNetCashImpact > Epsilon) ||
                    (mainCashNet < -Epsilon && coreNetCashImpact < -Epsilon);
                var remainingCashCap = sameSignCoreImpact
                    ? Math.Max(0d, cashShare - Math.Abs(coreNetCashImpact))
                    : cashShare + Math.Abs(coreNetCashImpact);

                var customerLines = lines.Where(x => IsCustomerAccount(AccountFor(accountMap, S(x, "accountId"))) &&
                    S(x, "accountId") != "ACC-CUST-CASH").ToList();
                var supplierLines = lines.Where(x => IsSupplierAccount(AccountFor(accountMap, S(x, "accountId")))).ToList();
                if (customerLines.Count > 0 && mainCashNet > Epsilon && remainingCashCap > Epsilon)
                {
                    double rawReceipt = 0d;
                    foreach (var line in customerLines)
                    {
                        var accountId = S(line, "accountId");
                        var blankCompound = String.IsNullOrWhiteSpace(S(tx, "partyId")) && lines.Count > 2;
                        var useTransactionMode = !blankCompound &&
                            (String.IsNullOrWhiteSpace(S(tx, "partyId")) || S(tx, "partyId") == accountId);
                        var isReceiptLine = useTransactionMode && S(tx, "lahuAlayhMode") == "lahu"
                            ? Math.Abs(D(line, "debit") - D(line, "credit")) > Epsilon
                            : supplierCashConvention
                                ? D(line, "debit") - D(line, "credit") > Epsilon
                                : D(line, "credit") - D(line, "debit") > Epsilon;
                        if (isReceiptLine) rawReceipt += Math.Abs(D(line, "debit") - D(line, "credit"));
                    }
                    var usedReceipt = Math.Min(rawReceipt, remainingCashCap);
                    customerReceipts += usedReceipt;
                    remainingCashCap = Math.Max(0d, remainingCashCap - usedReceipt);
                }
                else if (supplierLines.Count > 0 && mainCashNet < -Epsilon && remainingCashCap > Epsilon)
                {
                    double rawPayment = 0d;
                    foreach (var line in supplierLines)
                    {
                        if (IsSupplierLineClaimed(store, S(line, "accountId"),
                            D(line, "debit") - D(line, "credit") > Epsilon ? "alayh" : "lahu")) continue;
                        var blankCompound = String.IsNullOrWhiteSpace(S(tx, "partyId")) && lines.Count > 2;
                        var useTransactionMode = !blankCompound &&
                            (String.IsNullOrWhiteSpace(S(tx, "partyId")) || S(tx, "partyId") == S(line, "accountId"));
                        var isPaymentLine = useTransactionMode && S(tx, "lahuAlayhMode") == "alayh"
                            ? Math.Abs(D(line, "debit") - D(line, "credit")) > Epsilon
                            : D(line, "debit") - D(line, "credit") > Epsilon;
                        if (isPaymentLine) rawPayment += Math.Abs(D(line, "debit") - D(line, "credit"));
                    }
                    var usedPayment = Math.Min(rawPayment, remainingCashCap);
                    supplierPayments += usedPayment;
                    remainingCashCap = Math.Max(0d, remainingCashCap - usedPayment);
                }
                else if (supplierLines.Count > 0 && mainCashNet > Epsilon && remainingCashCap > Epsilon)
                {
                    // Supplier gave cash to the cashbox: cash IN, same as Android.
                    double rawSupplierReceipt = 0d;
                    foreach (var line in supplierLines)
                    {
                        var accountId = S(line, "accountId");
                        var net = D(line, "debit") - D(line, "credit");
                        if (IsSupplierLineClaimed(store, accountId, net > Epsilon ? "alayh" : "lahu")) continue;
                        var blankCompound = String.IsNullOrWhiteSpace(S(tx, "partyId")) && lines.Count > 2;
                        var useTransactionMode = !blankCompound &&
                            (String.IsNullOrWhiteSpace(S(tx, "partyId")) || S(tx, "partyId") == accountId);
                        var isReceiptLine = useTransactionMode && S(tx, "lahuAlayhMode") == "lahu"
                            ? Math.Abs(net) > Epsilon
                            : -net > Epsilon;
                        if (isReceiptLine) rawSupplierReceipt += Math.Abs(net);
                    }
                    var usedSupplierReceipt = Math.Min(rawSupplierReceipt, remainingCashCap);
                    customerReceipts += usedSupplierReceipt;
                    remainingCashCap = Math.Max(0d, remainingCashCap - usedSupplierReceipt);
                }
                coreRemainingCashCapByTxId[txId] = Math.Max(0d, remainingCashCap);
            }

            // Match Android V1.3.80: a blank receiveAccountId falls back only to the
            // default primary active cash-like account, never to an arbitrary secondary box.
            var defaultPrimaryCashId = ResolveDefaultPrimaryCashboxId(accounts, store);
            foreach (var invoice in dayInvoices)
            {
                var invoiceId = S(invoice, "id");
                if (invoiceIdsWithDayTransaction.Contains(invoiceId) || S(invoice, "status") == "returned") continue;
                var paymentMethod = S(invoice, "paymentMethod");
                if (paymentMethod != "cash" && paymentMethod != "mixed") continue;
                var receiveId = S(invoice, "receiveAccountId");
                if (String.IsNullOrWhiteSpace(receiveId))
                {
                    if (!String.Equals(cashboxId, defaultPrimaryCashId, StringComparison.Ordinal)) continue;
                }
                else if (!String.Equals(receiveId, cashboxId, StringComparison.Ordinal)) continue;
                var paid = Math.Max(0d, D(invoice, "paidAmount"));
                var kind = NormalizeInvoiceKind(S(invoice, "kind"));
                if (kind == "sale")
                {
                    cashSalesFromTransactions += paid;
                    if (B(invoice, "isProgrammingAndPrintingDailyInvoiceV31") || S(invoice, "id").StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal)) servicesDaily += paid;
                }
                else if (kind == "purchase") cashPurchasesFromTransactions += paid;
            }

            var appliedPurchaseReturn = Math.Min(cashPurchasesFromTransactions, cashPurchaseReturns);
            var excessPurchaseReturn = Math.Max(0d, cashPurchaseReturns - appliedPurchaseReturn);
            var netCashPurchases = Math.Max(0d, cashPurchasesFromTransactions - appliedPurchaseReturn);
            var generalExpenses = Math.Max(0d, generalExpensesRaw);
            var dailyExpenses = Math.Max(0d, dailyExpensesRaw);
            var excessGeneralRefund = Math.Max(0d, -generalExpensesRaw);
            var excessDailyRefund = Math.Max(0d, -dailyExpensesRaw);
            var cashSales = Math.Max(0d, cashSalesFromTransactions);
            var customAutoValues = ComputeCustomFieldAutoValues(cleanDate, cashboxId, accounts, dayTransactions, store, coreRemainingCashCapByTxId);
            var customFormulaImpact = 0d;
            foreach (var customValue in customAutoValues.OfType<JObject>())
            {
                if (!B(customValue, "isAutoLinked")) continue;
                var amount = D(customValue, "amount");
                var effect = S(customValue, "effect");
                customFormulaImpact += (effect == "subtract" || effect == "minus" || effect == "negative") ? -amount : amount;
            }

            double transfersIn, transfersOut;
            ComputeCashLikeTransfers(cashboxId, accountMap, dayTransactions, countedInvoiceTransactionIds,
                dayInvoiceById, out transfersIn, out transfersOut);

            var expectedCashMovement = cashSales + excessPurchaseReturn + customerReceipts +
                excessGeneralRefund + excessDailyRefund + transfersIn -
                (generalExpenses + dailyExpenses + netCashPurchases + cashCustomerDebts + cashSalesReturns + supplierPayments + transfersOut);

            return new JObject
            {
                ["cashSalesTotal"] = Round(cashSales),
                ["cashPurchases"] = Round(netCashPurchases),
                ["cashReturnsTotal"] = Round(cashSalesReturns),
                ["purchaseReturnsCashIn"] = Round(cashPurchaseReturns),
                ["customerReceiptsTotal"] = Round(customerReceipts),
                ["customerPaymentsIn"] = Round(customerReceipts),
                ["supplierPaymentsTotal"] = Round(supplierPayments),
                ["operationalExpensesTotal"] = Round(generalExpenses),
                ["dailyExpensesTotal"] = Round(dailyExpenses),
                ["cashDebtsOut"] = Round(cashCustomerDebts),
                ["creditSalesTotal"] = Round(creditSales),
                ["creditTelecomTotal"] = 0d,
                ["servicesDailyTotal"] = Round(servicesDaily),
                ["nonCashCreditDebtsToday"] = Round(creditSales + nonCashCustomerDebts),
                ["expectedCashInDrawer"] = Round(expectedCashMovement),
                // Only the core cash movements represented by the closing formula are
                // deducted from the settlement. Excess purchase returns and excess expense
                // refunds remain outside the formula, matching Android's settlement delta.
                ["customFieldsAutoValues"] = customAutoValues,
                ["bankWalletTransfersIn"] = Round(transfersIn),
                ["bankWalletTransfersOut"] = Round(transfersOut),
                ["alreadyInMainCashbox"] = Round(cashSales + customerReceipts + transfersIn -
                    (generalExpenses + dailyExpenses + netCashPurchases + cashCustomerDebts + cashSalesReturns + supplierPayments + transfersOut) + customFormulaImpact)
            };
        }

        /// <summary>
        /// Calculates the starting values for linked daily-closing custom fields. Each journal
        /// line can be consumed by only one field, and the total is capped by the remaining cash
        /// share of its transaction. Unlinked fields retain their configured default amount.
        /// </summary>
        public static JArray ComputeCustomFieldAutoValues(string date, string cashboxId,
            IEnumerable<JObject> accountSource, IEnumerable<JObject> transactionSource, JObject store,
            IDictionary<string, double> remainingCashCapByTxId = null)
        {
            var result = new JArray();
            var definitions = store == null ? null : store["dailyClosingCustomFields"] as JArray;
            if (definitions == null || definitions.Count == 0) return result;
            var accounts = (accountSource ?? Enumerable.Empty<JObject>()).Where(x => x != null && !MoneyMath.B(x, "isDeleted")).ToList();
            var byId = accounts.Where(x => !String.IsNullOrWhiteSpace(S(x, "id")))
                .GroupBy(x => S(x, "id"), StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            var cleanDate = Normalize(date);
            if (cleanDate.Length != 10) return result;
            var txs = (transactionSource ?? Enumerable.Empty<JObject>()).Where(tx => IsActive(tx) &&
                String.IsNullOrWhiteSpace(S(tx, "annualClosingId")) &&
                String.IsNullOrWhiteSpace(S(tx, "dailyClosingId")) &&
                S(tx, "type") != "daily_closing_settlement" && S(tx, "type") != "daily_closing_transfer" &&
                S(tx, "type") != "sale_invoice" && S(tx, "type") != "purchase_invoice" &&
                S(tx, "type") != "sale_return" && S(tx, "type") != "sales_return" && S(tx, "type") != "purchase_return" &&
                Normalize(S(tx, "date")).Length == 10 && Normalize(S(tx, "date")) == cleanDate).ToList();
            var usedLines = new HashSet<string>(StringComparer.Ordinal);
            var availableByTx = new Dictionary<string, double>(StringComparer.Ordinal);
            if (remainingCashCapByTxId != null)
                foreach (var pair in remainingCashCapByTxId) availableByTx[pair.Key] = Math.Max(0d, pair.Value);

            foreach (var defToken in definitions)
            {
                var def = defToken as JObject;
                if (def == null) continue;
                var id = S(def, "id");
                var name = S(def, "name");
                var effect = String.IsNullOrWhiteSpace(S(def, "effect")) ? "add" : S(def, "effect");
                var targetType = S(def, "linkedTargetType");
                var linkedAccountId = S(def, "linkedAccountId");
                var linkedCategory = S(def, "linkedCategory");
                var effType = targetType == "category" && linkedCategory.Length > 0 ? "category" :
                    (targetType == "account" && linkedAccountId.Length > 0) || (targetType == "none" && linkedAccountId.Length > 0) ? "account" : "none";
                var mode = String.IsNullOrWhiteSpace(S(def, "linkedTxMode")) ? "alayh" : S(def, "linkedTxMode");
                var autoAmount = MoneyMath.D(def, "defaultAmount");
                if (effType != "none")
                {
                    autoAmount = 0d;
                    foreach (var tx in txs)
                    {
                        var txId = S(tx, "id");
                        if (txId.Length == 0) continue;
                        var lines = (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().ToList();
                        var cashNet = lines.Where(line => S(line, "accountId") == cashboxId)
                            .Sum(line => MoneyMath.B(tx, "supplierCashLahuAlayhV39")
                                ? D(line, "credit") - D(line, "debit") : D(line, "debit") - D(line, "credit"));
                        if (Math.Abs(cashNet) <= Epsilon) continue;
                        double available;
                        if (availableByTx.TryGetValue(txId, out available))
                        {
                            if (available <= Epsilon) continue;
                        }
                        else
                        {
                            available = Math.Abs(cashNet);
                            availableByTx[txId] = available;
                        }
                        var inverted = IsInvertedPartyTransaction(tx, byId, store);
                        var matchedKeys = new List<string>();
                        var matchedAmount = 0d;
                        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
                        {
                            var line = lines[lineIndex];
                            var accountId = S(line, "accountId");
                            JObject account;
                            if (!byId.TryGetValue(accountId, out account) || !IsActive(account)) continue;
                            var lineKey = txId + "|" + lineIndex.ToString(CultureInfo.InvariantCulture);
                            if (usedLines.Contains(lineKey)) continue;
                            if (!IsCustomTargetMatch(effType, linkedAccountId, linkedCategory, account)) continue;
                            var isExpense = S(account, "category") == "expense" || S(account, "category") == "daily_expense" || accountId == "ACC-EXP-DAILY";
                            var effectiveMode = ResolveCustomLineMode(account, tx, line, lines, inverted, isExpense);
                            if (!(mode == "both" || mode == effectiveMode)) continue;
                            var amount = Math.Abs(D(line, "debit") - D(line, "credit"));
                            if (amount <= 0.0001d) continue;
                            matchedAmount += amount;
                            matchedKeys.Add(lineKey);
                        }
                        if (matchedAmount <= 0.0001d) continue;
                        var capped = Math.Min(matchedAmount, available);
                        if (capped <= 0.0001d) continue;
                        var isSubtract = effect == "subtract" || effect == "minus" || effect == "negative";
                        double contribution;
                        if (isSubtract) contribution = cashNet < 0d ? capped : -capped;
                        else if (mode == "both") contribution = cashNet >= 0d ? capped : -capped;
                        else contribution = capped;
                        autoAmount += contribution;
                        availableByTx[txId] = Math.Max(0d, available - capped);
                        foreach (var key in matchedKeys) usedLines.Add(key);
                    }
                }
                result.Add(new JObject
                {
                    ["id"] = id, ["name"] = name, ["effect"] = effect,
                    ["amount"] = Round(autoAmount), ["isAutoLinked"] = effType != "none"
                });
            }
            return result;
        }

        private static bool IsSupplierLineClaimed(JObject store, string accountId, string mode)
        {
            var definitions = store == null ? null : store["dailyClosingCustomFields"] as JArray;
            if (definitions == null) return false;
            foreach (var def in definitions.OfType<JObject>())
            {
                var targetType = S(def, "linkedTargetType");
                var matches = (targetType == "category" && S(def, "linkedCategory") == "supplier") ||
                    ((targetType == "account" || targetType == "none") && S(def, "linkedAccountId") == accountId);
                var fieldMode = String.IsNullOrWhiteSpace(S(def, "linkedTxMode")) ? "alayh" : S(def, "linkedTxMode");
                if (matches && (fieldMode == "both" || fieldMode == mode)) return true;
            }
            return false;
        }

        private static bool IsCashLikeAccount(JObject account)
        {
            var category = S(account, "category");
            return category == "cashbox" || category == "bank" || category == "wallet";
        }

        /// <summary>
        /// Direct transfers between the selected cashbox and banks/wallets. Android includes them
        /// so that the daily closing agrees with the official cashbox balance.
        /// </summary>
        private static void ComputeCashLikeTransfers(string cashboxId, IDictionary<string, JObject> accounts,
            IEnumerable<JObject> dayTransactions, ICollection<string> invoiceTransactionIds,
            IDictionary<string, JObject> dayInvoices, out double transfersIn, out double transfersOut)
        {
            transfersIn = 0d;
            transfersOut = 0d;
            var cash = AccountFor(accounts, cashboxId);
            if (cash == null || !IsCashLikeAccount(cash)) return;
            foreach (var tx in dayTransactions)
            {
                var type = S(tx, "type");
                if (type == "sale_invoice" || type == "sale_return" || type == "sales_return" || type == "purchase_invoice" ||
                    type == "purchase_return" || type == "opening" || type == "opening_balance") continue;
                if (invoiceTransactionIds.Contains(S(tx, "id"))) continue;
                JObject invoice;
                if (dayInvoices.TryGetValue(S(tx, "invoiceId"), out invoice))
                {
                    var kind = NormalizeInvoiceKind(S(invoice, "kind"));
                    if (kind == "sale_return" || kind == "purchase_return") continue;
                }
                var moving = (tx["lines"] as JArray ?? new JArray()).OfType<JObject>()
                    .Where(x => Math.Abs(D(x, "debit") - D(x, "credit")) > Epsilon).ToList();
                var selected = moving.Where(x => S(x, "accountId") == cashboxId).ToList();
                var others = moving.Where(x => S(x, "accountId") != cashboxId).ToList();
                if (selected.Count == 0 || others.Count == 0) continue;
                if (!others.All(x =>
                {
                    var other = AccountFor(accounts, S(x, "accountId"));
                    return other != null && IsCashLikeAccount(other) && IsActive(other);
                })) continue;
                var impact = selected.Sum(x => DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(cash, tx,
                    D(x, "debit"), D(x, "credit"), false));
                if (impact > Epsilon) transfersIn += impact;
                else if (impact < -Epsilon) transfersOut -= impact;
            }
        }

        private static bool IsCustomTargetMatch(string targetType, string accountId, string category, JObject account)
        {
            if (account == null) return false;
            if (targetType == "account") return S(account, "id") == accountId;
            if (targetType != "category") return false;
            var actual = S(account, "category");
            if (category == "capital") return actual == "capital" || actual == "drawings";
            if (category == "revenue") return actual.StartsWith("revenue", StringComparison.OrdinalIgnoreCase);
            return actual == category;
        }

        private static string ResolveCustomLineMode(JObject account, JObject tx, JObject line,
            IList<JObject> lines, bool invertedParty, bool expense)
        {
            var txMode = S(tx, "lahuAlayhMode");
            var blankPartyCompound = String.IsNullOrWhiteSpace(S(tx, "partyId")) && lines.Count > 2;
            var useTxMode = !blankPartyCompound && txMode.Length > 0 &&
                (String.IsNullOrWhiteSpace(S(tx, "partyId")) || S(tx, "partyId") == S(account, "id"));
            bool isLahu;
            if (useTxMode) isLahu = txMode == "lahu";
            else
            {
                var delta = DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(account, tx,
                    D(line, "debit"), D(line, "credit"), invertedParty);
                isLahu = expense ? delta < 0d : delta > 0d;
            }
            return isLahu ? "lahu" : "alayh";
        }

        private static bool IsCoveredByLinkedCustomField(JObject store, JObject account, string effectiveMode)
        {
            var definitions = store == null ? null : store["dailyClosingCustomFields"] as JArray;
            if (definitions == null) return false;
            return definitions.OfType<JObject>().Any(def =>
            {
                var type = S(def, "linkedTargetType");
                var matches = (type == "account" || type == "none") && S(def, "linkedAccountId") == S(account, "id") && S(def, "linkedAccountId").Length > 0;
                if (type == "category") matches = S(def, "linkedCategory") == S(account, "category") && S(def, "linkedCategory").Length > 0;
                var fieldMode = String.IsNullOrWhiteSpace(S(def, "linkedTxMode")) ? "alayh" : S(def, "linkedTxMode");
                return matches && (fieldMode == "both" || fieldMode == effectiveMode);
            });
        }

        private static double ComputeCustomerCashDebt(JObject tx, IDictionary<string, JObject> accounts, double cashNet)
        {
            if (cashNet >= -Epsilon) return 0d;
            var type = S(tx, "type");
            var excluded = new[] { "sale_invoice", "purchase_invoice", "sale_return", "purchase_return", "opening", "opening_balance", "customer_payout", "receipt", "voucher_receipt" };
            if (excluded.Contains(type)) return 0d;
            var explicitAlayh = S(tx, "lahuAlayhMode") == "alayh" || type == "add_debt" || type == "customer_debt" ||
                (type == "customer_payment" && S(tx, "lahuAlayhMode") != "lahu");
            var lines = tx["lines"] as JArray ?? new JArray();
            double total = 0d;
            foreach (var line in lines.OfType<JObject>())
            {
                var account = AccountFor(accounts, S(line, "accountId"));
                if (!IsCustomerAccount(account) || S(account, "id") == "ACC-CUST-CASH") continue;
                var amount = Math.Abs(D(line, "debit") - D(line, "credit"));
                if (amount <= Epsilon) continue;
                var blankCompound = String.IsNullOrWhiteSpace(S(tx, "partyId")) && lines.Count > 2;
                var useTransactionMode = !blankCompound &&
                    (String.IsNullOrWhiteSpace(S(tx, "partyId")) || S(tx, "partyId") == S(account, "id"));
                if (useTransactionMode && S(tx, "lahuAlayhMode") == "lahu") continue;
                if ((useTransactionMode && explicitAlayh) ||
                    (B(tx, "supplierCashLahuAlayhV39") ? D(line, "credit") - D(line, "debit") : D(line, "debit") - D(line, "credit")) > Epsilon)
                    total += amount;
            }
            return Math.Min(total, Math.Abs(cashNet));
        }

        private static bool IsExplicitCustomerDebt(JObject tx, string type)
        {
            var excluded = new[] { "sale_return", "purchase_return", "opening", "opening_balance", "customer_payout", "receipt" };
            return !excluded.Contains(type) &&
                (S(tx, "lahuAlayhMode") == "alayh" || type == "add_debt" || type == "customer_debt" ||
                 (type == "customer_payment" && S(tx, "lahuAlayhMode") != "lahu"));
        }

        private static string ResolveDefaultPrimaryCashboxId(IList<JObject> accounts, JObject store)
        {
            var defaultId = S(store, "defaultCashboxId");
            var active = (accounts ?? new List<JObject>()).Where(IsActive).ToList();
            var selected = active.FirstOrDefault(x => String.Equals(S(x, "id"), defaultId, StringComparison.Ordinal));
            if (selected != null) return S(selected, "id");
            selected = active.FirstOrDefault(x => String.Equals(S(x, "id"), "ACC-CASH-MAIN", StringComparison.Ordinal));
            if (selected != null) return S(selected, "id");
            selected = active.FirstOrDefault(x => new[] { "cashbox", "bank", "wallet" }.Contains(S(x, "category")));
            return selected == null ? "ACC-CASH-MAIN" : S(selected, "id");
        }

        private static bool IsActive(JObject o)
        {
            return o != null && !MoneyMath.B(o, "isDeleted") && !MoneyMath.B(o, "isArchived") &&
                (o["active"] == null || MoneyMath.B(o, "active")) &&
                !String.Equals(S(o, "status"), "deleted", StringComparison.OrdinalIgnoreCase);
        }
        private static string Normalize(string date) { return ServiceDailyInvoiceEngine.NormalizeDate(date); }
        private static string S(JObject o, string key) { return o == null || o[key] == null || o[key].Type == JTokenType.Null ? String.Empty : o[key].ToString(); }
        private static double D(JObject o, string key) { return MoneyMath.D(o, key); }
        private static bool B(JObject o, string key) { return MoneyMath.B(o, key); }
        private static double Round(double v) { return (double)MoneyMath.Round(v); }
        private static JObject AccountFor(IDictionary<string, JObject> accounts, string id)
        { JObject value; return accounts != null && accounts.TryGetValue(id ?? String.Empty, out value) ? value : null; }
        private static bool IsCustomerAccount(JObject account)
        { var category = S(account, "category"); return category == "customer" || category == "customers"; }
        private static bool IsSupplierAccount(JObject account)
        { var category = S(account, "category"); return category == "supplier" || category == "suppliers"; }
        private static bool IsDebitPartyAccount(JObject account, JObject store)
        {
            if (account == null) return false;
            var category = S(account, "category");
            if (String.Equals(category, "customer", StringComparison.OrdinalIgnoreCase) || String.Equals(category, "customers", StringComparison.OrdinalIgnoreCase) || String.Equals(category, "drawings", StringComparison.OrdinalIgnoreCase)) return true;
            var nature = String.IsNullOrWhiteSpace(S(account, "nature")) ? "debit" : S(account, "nature");
            if (!String.Equals(nature, "debit", StringComparison.OrdinalIgnoreCase)) return false;
            if (category.StartsWith("custom_", StringComparison.OrdinalIgnoreCase)) return true;
            var custom = store == null ? null : store["customAccountCategories"] as JArray;
            return custom != null && custom.OfType<JObject>().Any(x => S(x, "id") == category);
        }
        private static bool IsInvertedPartyTransaction(JObject tx, IDictionary<string, JObject> accounts, JObject store)
        {
            if (tx == null) return false;
            var docRef = S(tx, "docRef");
            if (String.Equals(docRef, "DCUST_ENTRY", StringComparison.Ordinal) || docRef.StartsWith("DCUST_PAY:", StringComparison.Ordinal)) return false;
            var lines = tx["lines"] as JArray ?? new JArray();
            if (B(tx, "supplierCashLahuAlayhV39"))
            {
                var party = AccountFor(accounts, S(tx, "partyId"));
                if (IsCustomerAccount(party) && S(party, "id") != "ACC-CUST-CASH") return true;
                if (lines.OfType<JObject>().Any(x => IsCustomerAccount(AccountFor(accounts, S(x, "accountId"))) && S(x, "accountId") != "ACC-CUST-CASH")) return true;
            }
            if (String.IsNullOrWhiteSpace(S(tx, "lahuAlayhMode"))) return false;
            var explicitParty = AccountFor(accounts, S(tx, "partyId"));
            if (explicitParty != null) return IsDebitPartyAccount(explicitParty, store);
            return lines.OfType<JObject>().Any(x => IsDebitPartyAccount(AccountFor(accounts, S(x, "accountId")), store));
        }
        private static string NormalizeInvoiceKind(string kind)
        {
            var value = (kind ?? String.Empty).Trim().ToLowerInvariant();
            if (value == "sales" || value == "sales_invoice" || value == "sale_invoice") return "sale";
            if (value == "purchases" || value == "purchase_invoice") return "purchase";
            if (value == "sales_return" || value == "return_sale") return "sale_return";
            if (value == "purchases_return" || value == "return_purchase") return "purchase_return";
            return value;
        }
    }
}
