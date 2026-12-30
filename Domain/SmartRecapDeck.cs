using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Domain
{
    public sealed class RecapProduct
    {
        public string Name;
        public double Quantity, Sales, Cost;
        public double Profit { get { return Sales - Cost; } }
    }

    /// <summary>فترات وأصناف وترتيب الملخص الذكي وفق SmartRecapEngine.kt.</summary>
    public static class SmartRecapDeck
    {
        public static void Period(bool monthly, int back, DateTime today, string weekEndDay, out DateTime from, out DateTime to)
        {
            if (monthly)
            {
                from = new DateTime(today.Year, today.Month, 1).AddMonths(-back);
                to = back == 0 ? today.Date : from.AddMonths(1).AddDays(-1);
                return;
            }
            DayOfWeek endDay;
            if (!Enum.TryParse((weekEndDay ?? "").Trim(), true, out endDay)) endDay = DayOfWeek.Friday;
            var startDay = (DayOfWeek)(((int)endDay + 1) % 7);
            var start = today.Date.AddDays(-(((int)today.DayOfWeek - (int)startDay + 7) % 7));
            // في أول يوم من الأسبوع الجديد يبقى المعروض هو الأسبوع المنتهي.
            if (today.DayOfWeek == startDay) start = start.AddDays(-7);
            from = start.AddDays(-7 * back);
            to = from.AddDays(6);
            if (to > today.Date) to = today.Date;
        }

        public static void Previous(bool monthly, DateTime from, DateTime to, out DateTime previousFrom, out DateTime previousTo)
        {
            var days = (to - from).Days + 1;
            if (!monthly) { previousTo = from.AddDays(-1); previousFrom = previousTo.AddDays(1 - days); return; }
            previousFrom = from.AddMonths(-1);
            var lastDay = from.AddDays(-1);
            var complete = to.Day >= DateTime.DaysInMonth(from.Year, from.Month);
            var sameLength = previousFrom.AddDays(days - 1);
            previousTo = complete || sameLength > lastDay ? lastDay : sameLength;
        }

        private static bool ActiveSale(JObject x)
        {
            return x != null && (string)x["kind"] == "sale" && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") &&
                (string)x["status"] != "deleted" && (string)x["status"] != "returned";
        }

        private static bool Date(JObject x, out DateTime date)
        {
            return DateTime.TryParseExact(ServiceDailyInvoiceEngine.NormalizeDate((string)x["date"]), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        }

        private static double Returned(JObject invoice, string productId)
        {
            var map = invoice["returnedQuantities"] as JObject;
            return map == null || String.IsNullOrEmpty(productId) ? 0d : Math.Max(0d, MoneyMath.D(map, productId));
        }

        private static IEnumerable<JObject> Items(JObject invoice)
        {
            return (invoice["items"] as JArray ?? new JArray()).OfType<JObject>()
                .Where(x => String.IsNullOrWhiteSpace((string)x["sourceType"]));
        }

        private static double LineGross(JObject item)
        {
            var total = MoneyMath.D(item, "total");
            return total > 0d ? total : Math.Max(0d, MoneyMath.D(item, "qty") * MoneyMath.D(item, "price") - MoneyMath.D(item, "discount"));
        }

        private static double NetAfterReturns(JObject invoice)
        {
            var total = MoneyMath.D(invoice, "total");
            var map = invoice["returnedQuantities"] as JObject;
            if (map == null || !map.HasValues) return Math.Max(0d, total);
            var items = Items(invoice).ToList();
            var subtotal = MoneyMath.D(invoice, "subtotal");
            if (subtotal <= 0d) subtotal = items.Sum(LineGross);
            if (subtotal <= 0d) return Math.Max(0d, total);
            var returned = items.GroupBy(x => (string)x["productId"] ?? "").Sum(g =>
            {
                var quantity = g.Sum(x => MoneyMath.D(x, "qty"));
                return quantity <= 0d ? 0d : g.Sum(LineGross) * Math.Min(1d, Returned(invoice, g.Key) / quantity);
            });
            return Math.Max(0d, total * (1d - Math.Min(1d, returned / subtotal)));
        }

        public static double SalesBetween(IEnumerable<JObject> invoices, DateTime from, DateTime to, out int count)
        {
            var values = invoices.Where(ActiveSale).Where(x => { DateTime d; return Date(x, out d) && d >= from && d <= to; })
                .Select(NetAfterReturns).Where(x => x > 0.005d).ToList();
            count = values.Count;
            return values.Sum();
        }

        /// <summary>ترتيب الفترة بين كل الفترات المسجلة حتى تاريخ نهايتها.</summary>
        public static void Rank(IList<JObject> invoices, bool monthly, DateTime from, DateTime to, out int rank, out int periods)
        {
            int count;
            var current = SalesBetween(invoices, from, to, out count);
            var first = from;
            foreach (var invoice in invoices.Where(ActiveSale))
            {
                DateTime d;
                if (Date(invoice, out d) && d < first) first = d;
            }
            var partial = monthly && to.Day < DateTime.DaysInMonth(to.Year, to.Month);
            var days = (to - from).Days + 1;
            rank = 1; periods = 1;
            var start = monthly ? from.AddMonths(-1) : from.AddDays(-7);
            while (periods < 600 && (monthly ? start.AddMonths(1) : start.AddDays(7)) > first)
            {
                var end = monthly ? start.AddMonths(1).AddDays(-1) : start.AddDays(6);
                if (partial && start.AddDays(days - 1) < end) end = start.AddDays(days - 1);
                if (SalesBetween(invoices, start, end, out count) > current + 0.01d) rank++;
                periods++;
                start = monthly ? start.AddMonths(-1) : start.AddDays(-7);
            }
        }

        public static List<RecapProduct> Products(IEnumerable<JObject> invoices, IEnumerable<JObject> products, DateTime from, DateTime to)
        {
            var names = products.Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived"))
                .GroupBy(p => (string)p["id"] ?? "").ToDictionary(g => g.Key, g => (string)g.First()["name"]);
            var result = new Dictionary<string, RecapProduct>(StringComparer.Ordinal);
            foreach (var invoice in invoices.Where(ActiveSale))
            {
                DateTime date;
                if (!Date(invoice, out date) || date < from || date > to) continue;
                var items = Items(invoice).ToList();
                var subtotal = items.Sum(LineGross);
                var discount = Math.Max(0d, MoneyMath.D(invoice, "discount"));
                var tax = MoneyMath.B(invoice, "taxIncluded") ? Math.Max(0d, MoneyMath.D(invoice, "tax")) : 0d;
                foreach (var item in items)
                {
                    var id = (string)item["productId"] ?? "";
                    var quantity = MoneyMath.D(item, "qty");
                    if (!names.ContainsKey(id) || quantity <= 0d) continue;
                    var all = items.Where(x => (string)x["productId"] == id).Sum(x => Math.Max(0d, MoneyMath.D(x, "qty")));
                    var remaining = Math.Max(0d, quantity - Math.Min(quantity, Returned(invoice, id) * quantity / all));
                    if (remaining <= 0d) continue;
                    var gross = LineGross(item);
                    var share = subtotal > 0d ? gross / subtotal : 0d;
                    RecapProduct metric;
                    if (!result.TryGetValue(id, out metric)) result[id] = metric = new RecapProduct { Name = names[id] };
                    metric.Quantity += remaining;
                    metric.Sales += Math.Max(0d, gross - (discount + tax) * share) * (remaining / quantity);
                    metric.Cost += Math.Max(0d, MoneyMath.D(item, "cost")) * remaining;
                }
            }
            return result.Values.ToList();
        }
    }
}
