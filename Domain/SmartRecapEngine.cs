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
        public static SmartRecapSummary Build(JArray invoices, bool monthly, DateTime today)
        {
            var from = monthly ? new DateTime(today.Year, today.Month, 1) : StartOfWeek(today, DayOfWeek.Saturday);
            var to = today.Date;
            var active = (invoices ?? new JArray()).OfType<JObject>().Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived")).ToList();
            Func<JObject, bool> range = x => { DateTime d; return DateTime.TryParseExact(x["date"]?.ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d) && d.Date >= from && d.Date <= to; };
            var period = active.Where(range).ToList();
            var sales = period.Where(x => x["kind"]?.ToString() == "sale").ToList();
            var purchases = period.Where(x => x["kind"]?.ToString() == "purchase").ToList();
            var saleAmount = sales.Sum(x => MoneyMath.D(x, "total"));
            var costs = sales.Sum(x => MoneyMath.D(x, "totalCost"));
            return new SmartRecapSummary { From = from, To = to, Sales = saleAmount, Purchases = purchases.Sum(x => MoneyMath.D(x, "total")), SalesCost = costs, GrossMargin = saleAmount - costs, InvoiceCount = period.Count };
        }
        private static DateTime StartOfWeek(DateTime dt, DayOfWeek endDay)
        {
            int delta = ((int)dt.DayOfWeek - (int)endDay + 7) % 7;
            var end = dt.Date.AddDays(-delta); return end.AddDays(-6);
        }
    }
}
