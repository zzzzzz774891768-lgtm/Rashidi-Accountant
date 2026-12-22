using System;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Domain
{
    public sealed class SmartRecapSummary
    {
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        public double Sales { get; set; }
        public double Purchases { get; set; }
        public double SalesCost { get; set; }
        public double GrossMargin { get; set; }
        public int InvoiceCount { get; set; }
        public double GrowthPercent { get; set; }
    }
    /// <summary>عرض موجز مبسّط للفترة الحالية؛ لا يستبدل التحليل المقارن الكامل في SmartRecapEngine.kt.</summary>
    public static class SmartRecapEngine
    {
        public static SmartRecapSummary Build(JArray invoices, bool monthly, DateTime today, JArray transactions = null)
        {
            var from = monthly ? new DateTime(today.Year, today.Month, 1) : StartOfWeek(today, DayOfWeek.Saturday);
            var to = (!monthly && today.DayOfWeek == DayOfWeek.Saturday) ? today.Date.AddDays(-1) : today.Date;
            var active = (invoices ?? new JArray()).OfType<JObject>().Where(IsActive).ToList();
            Func<JObject, bool> range = x =>
            {
                DateTime d;
                var date = NormalizeDate(S(x, "date"));
                return DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d) && d.Date >= from && d.Date <= to;
            };
            var period = active.Where(range).ToList();
            var sales = period.Where(x => S(x, "kind") == "sale").ToList();
            var returnInvoices = period.Where(x => S(x, "kind") == "sale_return" || S(x, "kind") == "sales_return").ToList();
            var purchases = period.Where(x => S(x, "kind") == "purchase").ToList();

            // Match ReportsEngine: sticker subtotal less header discount and included VAT.
            // A legacy returnedQuantities snapshot is counted only on the original invoice;
            // standalone return documents are counted on their own date.
            var allActiveReturnDocumentIds = new System.Collections.Generic.HashSet<string>(active
                .Where(x => S(x, "kind") == "sale_return" || S(x, "kind") == "sales_return")
                .Select(x => S(x, "id")).Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var allActiveSaleReturnTransactions = (transactions ?? new JArray()).OfType<JObject>()
                .Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") &&
                    (S(x, "type") == "sale_return" || S(x, "type") == "sales_return") &&
                    !allActiveReturnDocumentIds.Contains(S(x, "invoiceId"))).ToList();
            // A linked return suppresses the legacy returnedQuantities fallback even when
            // that return belongs to another reporting period; its amount is recognized
            // only in the period containing the return transaction itself.
            var linkedReturnInvoiceIds = new System.Collections.Generic.HashSet<string>(allActiveSaleReturnTransactions
                .Select(x => S(x, "invoiceId")).Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
            var returnTransactions = allActiveSaleReturnTransactions.Where(range).ToList();
            var legacyRevenue = sales.Where(x => !linkedReturnInvoiceIds.Contains(S(x, "id"))).Sum(LegacyReturnedRevenue);
            var legacyCost = sales.Where(x => !linkedReturnInvoiceIds.Contains(S(x, "id"))).Sum(LegacyReturnedCost);
            var returnTransactionRevenue = returnTransactions.Sum(ReturnSalesRevenue);
            var returnTransactionCost = returnTransactions.Sum(ReturnSalesCost);
            var salesAmount = Math.Max(0d, sales.Sum(InvoiceNetRevenueExTax) - returnInvoices.Sum(InvoiceNetRevenueExTax) -
                returnTransactionRevenue - legacyRevenue);
            var originalCost = sales.Sum(x => Math.Max(0d, D(x, "totalCost"))) - legacyCost;
            var returnCost = returnInvoices.Sum(x => Math.Max(0d, D(x, "totalCost"))) + returnTransactionCost;
            var costs = Math.Max(0d, originalCost - returnCost);
            return new SmartRecapSummary
            {
                From = from,
                To = to,
                Sales = salesAmount,
                Purchases = purchases.Sum(InvoiceNetRevenueExTax),
                SalesCost = costs,
                GrossMargin = salesAmount - costs,
                InvoiceCount = period.Count
            };
        }

        private static bool IsActive(JObject invoice)
        {
            return invoice != null && !MoneyMath.B(invoice, "isDeleted") && !MoneyMath.B(invoice, "isArchived") &&
                !String.Equals(S(invoice, "status"), "deleted", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeDate(string value)
        {
            return ServiceDailyInvoiceEngine.NormalizeDateStrict(value);
        }

        private static double InvoiceNetRevenueExTax(JObject invoice)
        {
            var subtotal = EffectiveSubtotal(invoice);
            var includedTax = MoneyMath.B(invoice, "taxIncluded") ? Math.Max(0d, D(invoice, "tax")) : 0d;
            return Math.Max(0d, subtotal - Math.Max(0d, D(invoice, "discount")) - includedTax);
        }

        private static double EffectiveSubtotal(JObject invoice)
        {
            var subtotal = Math.Max(0d, D(invoice, "subtotal"));
            if (subtotal > 0d) return subtotal;
            var items = invoice["items"] as JArray ?? new JArray();
            var itemTotal = items.OfType<JObject>().Sum(x =>
            {
                var lineTotal = D(x, "total");
                return lineTotal > 0d ? lineTotal : Math.Max(0d, D(x, "qty") * D(x, "price") - D(x, "discount"));
            });
            return itemTotal > 0d ? itemTotal : Math.Max(0d, D(invoice, "total"));
        }

        private static double LegacyReturnedRevenue(JObject invoice)
        {
            var netSubtotal = InvoiceNetRevenueExTax(invoice);
            if (String.Equals(S(invoice, "status"), "returned", StringComparison.OrdinalIgnoreCase)) return netSubtotal;
            var returned = invoice["returnedQuantities"] as JObject;
            if (returned == null || !returned.Properties().Any()) return 0d;
            var subtotal = EffectiveSubtotal(invoice);
            if (subtotal <= 0.000001d) return 0d;
            var ratio = netSubtotal / subtotal;
            var items = invoice["items"] as JArray ?? new JArray();
            var qtyByProduct = items.OfType<JObject>().GroupBy(x => S(x, "productId", S(x, "name")), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Sum(x => D(x, "qty")), StringComparer.Ordinal);
            double amount = 0d;
            foreach (var item in items.OfType<JObject>())
            {
                var id = S(item, "productId", S(item, "name"));
                double totalQty;
                if (!qtyByProduct.TryGetValue(id, out totalQty)) totalQty = D(item, "qty");
                var returnedQty = returned[id] == null ? 0d : Math.Max(0d, MoneyMath.Safe(returned[id]));
                var qty = D(item, "qty");
                var allocatedQty = totalQty > 0.000001d ? returnedQty * qty / totalQty : 0d;
                var lineTotal = D(item, "total");
                if (lineTotal <= 0d) lineTotal = Math.Max(0d, qty * D(item, "price") - D(item, "discount"));
                var unitValue = qty > 0.000001d ? lineTotal / qty : D(item, "price");
                amount += allocatedQty * unitValue * ratio;
            }
            return Math.Min(netSubtotal, Math.Max(0d, amount));
        }

        private static double LegacyReturnedCost(JObject invoice)
        {
            if (String.Equals(S(invoice, "status"), "returned", StringComparison.OrdinalIgnoreCase)) return Math.Max(0d, D(invoice, "totalCost"));
            var returned = invoice["returnedQuantities"] as JObject;
            if (returned == null || !returned.Properties().Any()) return 0d;
            var items = invoice["items"] as JArray ?? new JArray();
            var qtyByProduct = items.OfType<JObject>().GroupBy(x => S(x, "productId", S(x, "name")), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Sum(x => D(x, "qty")), StringComparer.Ordinal);
            double cost = 0d;
            foreach (var item in items.OfType<JObject>())
            {
                var id = S(item, "productId", S(item, "name"));
                double totalQty;
                if (!qtyByProduct.TryGetValue(id, out totalQty)) totalQty = D(item, "qty");
                var returnedQty = returned[id] == null ? 0d : Math.Max(0d, MoneyMath.Safe(returned[id]));
                var qty = D(item, "qty");
                cost += totalQty > 0.000001d ? returnedQty * qty / totalQty * D(item, "cost") : 0d;
            }
            return Math.Min(Math.Max(0d, D(invoice, "totalCost")), Math.Max(0d, cost));
        }

        private static double ReturnSalesRevenue(JObject transaction)
        {
            var lines = transaction["lines"] as JArray ?? new JArray();
            var lineAmount = lines.OfType<JObject>()
                .Where(x => S(x, "accountId") == "ACC-REV-RET" || S(x, "accountId") == "ACC-REV-SALES")
                .Sum(x => D(x, "debit") - D(x, "credit"));
            return lineAmount > 0d ? lineAmount : Math.Max(0d, D(transaction, "amount"));
        }

        private static double ReturnSalesCost(JObject transaction)
        {
            var lines = transaction["lines"] as JArray ?? new JArray();
            return Math.Max(0d, lines.OfType<JObject>().Where(x => S(x, "accountId") == "ACC-COST-COGS")
                .Sum(x => D(x, "credit") - D(x, "debit")));
        }

        private static string S(JObject value, string key, string fallback = "")
        {
            return value == null || value[key] == null || value[key].Type == JTokenType.Null ? fallback : value[key].ToString();
        }

        private static double D(JObject value, string key) { return MoneyMath.D(value, key); }

        private static DateTime StartOfWeek(DateTime dt, DayOfWeek weekStartDay)
        {
            int daysSinceStart = ((int)dt.DayOfWeek - (int)weekStartDay + 7) % 7;
            var start = dt.Date.AddDays(-daysSinceStart);
            if (dt.DayOfWeek == weekStartDay) start = start.AddDays(-7);
            return start;
        }
    }
}
