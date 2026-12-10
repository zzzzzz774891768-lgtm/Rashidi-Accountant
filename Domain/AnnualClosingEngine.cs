using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Infrastructure;

namespace Rashidi.Accountant.Windows.Domain
{
    public sealed class AnnualClosingEstimate
    {
        public int Year { get; set; }
        public double GrossSales { get; set; }
        public double SalesReturns { get; set; }
        public double NetSales { get; set; }
        public double CostOfGoods { get; set; }
        public double EstimatedNetProfit { get; set; }
        public int InvoiceCount { get; set; }
        public int TransactionCount { get; set; }
        public bool CanClose { get; set; }
        public string BlockReason { get; set; }
        public string Warning { get; set; }
    }

    /// <summary>فحص التتابع والإتاحة وبعض مؤشرات السنة. حساب الإقفال النهائي والترحيل ليس نقلاً كاملاً من محرك Kotlin ولا ينفذ تغييراً سحابياً.</summary>
    public static class AnnualClosingEngine
    {
        public static int NextEligibleYear(JObject store, JArray annualClosings, JArray invoices, JArray transactions, JArray dailyClosings, DateTime today)
        {
            var closed = (annualClosings ?? new JArray()).OfType<JObject>().Select(x => (int?)x["year"]).Where(x => x.HasValue).Select(x => x.Value).DefaultIfEmpty(0).Max();
            if (closed > 0) return closed + 1;
            var years = new System.Collections.Generic.List<int>();
            foreach (var x in (invoices ?? new JArray()).OfType<JObject>()) { var y = Year(x["date"]?.ToString()); if (y.HasValue) years.Add(y.Value); }
            foreach (var x in (transactions ?? new JArray()).OfType<JObject>()) { var y = Year(x["date"]?.ToString()); if (y.HasValue && x["type"]?.ToString() != "opening" && x["type"]?.ToString() != "opening_balance") years.Add(y.Value); }
            foreach (var x in (dailyClosings ?? new JArray()).OfType<JObject>()) { var y = Year(x["date"]?.ToString()); if (y.HasValue) years.Add(y.Value); }
            var latest = years.Where(y => y >= 2000 && y <= today.Year - 1).DefaultIfEmpty(today.Year - 1).Max();
            return today.Month == 12 && years.Any(y => y == today.Year) ? today.Year : latest;
        }
        public static string AvailabilityBlockReason(JObject store, DateTime today)
        {
            if (store != null && store["annualClosingAvailabilityEnabled"] != null && !MoneyMath.B(store, "annualClosingAvailabilityEnabled")) return "تم إيقاف إتاحة الإغلاق السنوي من إعدادات المحل.";
            var mode = store?["annualClosingAvailabilityMode"]?.ToString() ?? "all_year";
            if (mode == "december_onward" && today.Month < 12) return "الإغلاق السنوي متاح ابتداءً من 1 ديسمبر.";
            if (mode == "specific_date") { DateTime dt; if (!DateTime.TryParse(store?["annualClosingAvailabilityDate"]?.ToString(), out dt)) return "حدد تاريخ إتاحة صحيحاً للإغلاق السنوي."; if (today.Date < dt.Date) return "سيصبح الإغلاق السنوي متاحاً بتاريخ " + dt.ToString("yyyy-MM-dd") + "."; }
            return null;
        }
        public static AnnualClosingEstimate Estimate(int year, JObject store, JArray annualClosings, JArray invoices, JArray transactions, JArray dailyClosings, DateTime today)
        {
            var result = new AnnualClosingEstimate { Year = year };
            var reason = AvailabilityBlockReason(store, today);
            if (reason != null) result.BlockReason = reason;
            else if (year < 2000 || year > today.Year || (year == today.Year && today.Month < 12)) result.BlockReason = "السنة المطلوبة غير متاحة للإغلاق بعد.";
            else if ((annualClosings ?? new JArray()).OfType<JObject>().Any(x => (int?)x["year"] == year)) result.BlockReason = "هذه السنة مغلقة مسبقاً.";
            else { var next = NextEligibleYear(store, annualClosings, invoices, transactions, dailyClosings, today); if (year != next) result.BlockReason = "يجب إغلاق السنوات بالتتابع. السنة التالية المتاحة: " + next; }
            var from = year.ToString("0000") + "-01-01"; var to = year.ToString("0000") + "-12-31";
            var invs = (invoices ?? new JArray()).OfType<JObject>().Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && String.CompareOrdinal(x["date"]?.ToString(), from) >= 0 && String.CompareOrdinal(x["date"]?.ToString(), to) <= 0).ToList();
            var sales = invs.Where(x => x["kind"]?.ToString() == "sale").ToList();
            var returns = invs.Where(x => x["kind"]?.ToString() == "sale_return").ToList();
            result.InvoiceCount = invs.Count;
            result.GrossSales = sales.Sum(x => MoneyMath.D(x, "subtotal"));
            result.SalesReturns = returns.Sum(x => MoneyMath.D(x, "total"));
            result.NetSales = sales.Sum(x => MoneyMath.D(x, "total")) - result.SalesReturns;
            result.CostOfGoods = sales.Sum(x => MoneyMath.D(x, "totalCost")) - returns.Sum(x => MoneyMath.D(x, "totalCost"));
            var txs = (transactions ?? new JArray()).OfType<JObject>().Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && String.CompareOrdinal(x["date"]?.ToString(), from) >= 0 && String.CompareOrdinal(x["date"]?.ToString(), to) <= 0).ToList();
            result.TransactionCount = txs.Count;
            // الربح هنا مؤشر تقريبي (صافي مبيعات - تكلفة مبيعات)، وليس حساب AnnualClosingEngine.calculate الأصلي.
            result.EstimatedNetProfit = result.NetSales - result.CostOfGoods;
            var activityDates = sales.Select(x => x["date"]?.ToString()).Concat(txs.Select(x => x["date"]?.ToString())).Where(x => !String.IsNullOrWhiteSpace(x)).Distinct().ToList();
            var closingDates = (dailyClosings ?? new JArray()).OfType<JObject>().Where(x => !MoneyMath.B(x, "isDeleted") && (x["date"]?.ToString() ?? "").StartsWith(year.ToString())).Select(x => x["date"]?.ToString()).ToList();
            var missing = activityDates.Except(closingDates).Count();
            result.Warning = missing > 0 ? "يوجد نشاط في " + missing + " يوم/أيام دون إغلاق يومي مسجل. راجع الملخص الأصلي قبل اعتماد الإقفال." : "راجع الأرصدة والقيود والمخزون في تطبيق أندرويد قبل إتمام الإقفال النهائي.";
            result.CanClose = String.IsNullOrWhiteSpace(result.BlockReason);
            return result;
        }
        private static int? Year(string raw) { int y; return raw != null && raw.Length >= 4 && Int32.TryParse(raw.Substring(0, 4), out y) && y >= 2000 ? (int?)y : null; }
    }
}
