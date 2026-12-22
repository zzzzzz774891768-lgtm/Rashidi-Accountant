using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Models;

namespace Rashidi.Accountant.Windows.Domain
{
    /// <summary>تحليل محلي حتمي للبيانات الفعلية؛ لا يرسل بيانات المتجر إلى أي خدمة خارجية.</summary>
    public static class LocalAssistantEngine
    {
        public static string Answer(string prompt, IEnumerable<JObject> accounts, IEnumerable<JObject> transactions,
            IEnumerable<JObject> invoices, IEnumerable<JObject> products, IEnumerable<JObject> movements,
            IEnumerable<JObject> serviceOrders, IEnumerable<JObject> printing, JObject store, IEnumerable<JObject> dailyClosings = null, DateTime? now = null)
        {
            var question = Normalize(prompt ?? String.Empty);
            var today = (now ?? DateTime.Now).Date;
            var from = question.Contains("اليوم") ? today : question.Contains("السنه") || question.Contains("السنة")
                ? new DateTime(today.Year, 1, 1) : new DateTime(today.Year, today.Month, 1);
            var to = today;
            var fromText = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var toText = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var accountList = (accounts ?? Enumerable.Empty<JObject>()).ToList();
            var transactionList = (transactions ?? Enumerable.Empty<JObject>()).ToList();
            var invoiceList = (invoices ?? Enumerable.Empty<JObject>()).ToList();
            var productList = (products ?? Enumerable.Empty<JObject>()).ToList();
            var movementList = (movements ?? Enumerable.Empty<JObject>()).ToList();
            var serviceList = (serviceOrders ?? Enumerable.Empty<JObject>()).ToList();
            var printingList = (printing ?? Enumerable.Empty<JObject>()).ToList();
            var periodLabel = question.Contains("اليوم") ? "اليوم " + toText : "من بداية الفترة " + fromText + " إلى " + toText;

            if (HasAny(question, "ربح", "الارباح", "الربح", "الخساره", "الخسارة", "مجمل"))
            {
                var report = Build("profit_loss", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                var profit = FindMetric(report, "صافي الربح");
                var netSales = FindMetric(report, "صافي المبيعات");
                var expensesValue = FindMetric(report, "المصروفات");
                var state = profit >= 0 ? "ربح" : "خسارة";
                return "تحليل الأرباح والخسائر للفترة " + periodLabel + ":\n" +
                    "صافي المبيعات: " + F(netSales) + Currency(store) + "\n" +
                    "المصروفات: " + F(expensesValue) + Currency(store) + "\n" +
                    "صافي النتيجة: " + state + " " + F(Math.Abs(profit)) + Currency(store) + "\n\n" +
                    "هذه قراءة من القيود والفواتير المحفوظة محلياً، وقد تتأثر بأي أرصدة افتتاحية غير مرحّلة أو سجلات ناقصة.";
            }
            if (HasAny(question, "مبيعات", "البيع", "الفواتير"))
            {
                var report = Build("sales_rep", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                return "ملخص المبيعات للفترة " + periodLabel + ":\n" +
                    MetricLines(report) + "\n\nتتضمن النتيجة فواتير البيع ومعاملات المرتجع المسجلة في هذه الفترة، ولا تُضاف فاتورة البرمجة والطباعة مرتين.";
            }
            if (HasAny(question, "مشتريات", "شراء", "الموردين"))
            {
                var report = Build("purchases_rep", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                return "ملخص المشتريات للفترة " + periodLabel + ":\n" + MetricLines(report);
            }
            if (HasAny(question, "دين", "ديون", "مديون", "العملاء", "مستحقات"))
            {
                var report = Build("customers", "2000-01-01", toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                var rows = report.Rows ?? new List<CloudRow>();
                rows = rows.Where(x => x != null && !String.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase)).ToList();
                var debtors = rows.Where(x => Parse(x.Total) < -0.005d).OrderBy(x => Parse(x.Total)).Take(8).ToList();
                var creditors = rows.Where(x => Parse(x.Total) > 0.005d).OrderByDescending(x => Parse(x.Total)).Take(8).ToList();
                return "أرصدة حسابات العملاء حتى " + toText + ":\n" +
                    "عدد حسابات العملاء: " + rows.Count.ToString(CultureInfo.InvariantCulture) + "\n" +
                    "مبالغ مستحقة لنا لدى العملاء: " + F(rows.Where(x => Parse(x.Total) < -0.005d).Sum(x => Math.Abs(Parse(x.Total)))) + Currency(store) + "\n" +
                    "مبالغ مستحقة علينا: " + F(rows.Where(x => Parse(x.Total) > 0.005d).Sum(x => Parse(x.Total))) + Currency(store) + "\n" +
                    "أكبر المبالغ المستحقة لنا لدى العملاء:\n" + FormatRows(debtors) + "\n" +
                    (creditors.Count > 0 ? "أكبر المبالغ المستحقة للعملاء لدينا:\n" + FormatRows(creditors) : String.Empty) +
                    "\nالأرصدة معروضة بصيغة ما لنا وما علينا؛ راجع كشف الحساب قبل التسوية.";
            }
            if (HasAny(question, "ناقص", "نقص", "المخزون", "المخزن", "نفد", "الباركود"))
            {
                var report = Build("low_stock", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                var rows = report.Rows ?? new List<CloudRow>();
                return "الأصناف عند حد التنبيه أو تحته: " + rows.Count.ToString(CultureInfo.InvariantCulture) + " صنف.\n" + FormatRows(rows.Take(12).ToList()) +
                    (rows.Count == 0 ? "لا توجد أصناف وصلت إلى الحد الأدنى وفق الكميات الحالية." : String.Empty);
            }
            if (HasAny(question, "مصروف", "الصرف", "المصاريف"))
            {
                var report = Build("expenses_rep", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                return "تحليل المصروفات للفترة " + periodLabel + ":\n" + MetricLines(report) + "\n\nالمصروفات هنا مبنية على الحسابات المصنفة مصروفات في دليل الحسابات والقيود النشطة.";
            }
            if (HasAny(question, "سيوله", "السيولة", "الصندوق", "البنك", "المحفظه", "المحفظة"))
            {
                var report = Build("cashboxes_banks_rep", "2000-01-01", toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                var rows = report.Rows ?? new List<CloudRow>();
                return "أرصدة أوعية السيولة حتى " + toText + ":\n" + FormatRows(rows) + "\nالإجمالي وفق أرصدة الحسابات: " + F(report.GrandTotal) + Currency(store);
            }
            if (HasAny(question, "اكثر صنف", "أكثر صنف", "الاكثر مبيعا", "الأكثر مبيعاً", "المنتجات"))
            {
                var report = Build("products_perf", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
                return "أداء المنتجات للفترة " + periodLabel + ":\n" + FormatRows((report.Rows ?? new List<CloudRow>()).Take(10).ToList());
            }
            if (HasAny(question, "برمجه", "برمجة", "صيانه", "صيانة", "طباعه", "طباعة", "تصوير"))
            {
                var delivered = serviceList.Where(x => { var dd = ServiceDailyInvoiceEngine.NormalizeDateStrict(S(x, "deliveredDate")); if (dd.Length != 10) dd = ServiceDailyInvoiceEngine.NormalizeDateStrict(S(x, "date")); return Active(x) && S(x, "status") == "delivered" && dd.Length == 10 && InRange(dd, fromText, toText); }).ToList();
                var printRows = printingList.Where(x => Active(x) && InRange(S(x, "date"), fromText, toText)).ToList();
                return "خدمات البرمجة والطباعة للفترة " + periodLabel + ":\n" +
                    "طلبات تمت تسليمها: " + delivered.Count.ToString(CultureInfo.InvariantCulture) + "\n" +
                    "إجمالي طلبات التسليم المسجلة: " + F(delivered.Sum(x => D(x, "price") * Math.Max(1d, Math.Min(1000000000d, Math.Round(D(x, "qty")))))) + Currency(store) + "\n" +
                    "عمليات الطباعة والتصوير: " + printRows.Count.ToString(CultureInfo.InvariantCulture) + "\n" +
                    "دخل الطباعة المسجل: " + F(printRows.Sum(x => D(x, "price"))) + Currency(store) + "\n" +
                    "ملاحظة: قيمة الأوراق للتوثيق فقط؛ دخل العملية يُقرأ من price ولا يُضرب في paperCount.";
            }

            var daily = Build("daily_summary_rep", fromText, toText, accountList, transactionList, invoiceList, productList, movementList, serviceList, printingList, store, dailyClosings);
            return "ملخص النشاط للفترة " + periodLabel + ":\n" + MetricLines(daily) +
                "\n\nأستطيع استخراج تفاصيل المبيعات أو المشتريات أو الأرباح أو المصروفات أو أرصدة العملاء أو نقص المخزون أو السيولة من البيانات المحلية. هذا المساعد تحليلي محلي قائم على قواعد محددة، وليس نموذجاً لغوياً خارجياً.";
        }

        private static ReportResult Build(string key, string from, string to, IList<JObject> accounts, IList<JObject> transactions, IList<JObject> invoices, IList<JObject> products, IList<JObject> movements, IList<JObject> services, IList<JObject> printing, JObject store, IEnumerable<JObject> dailyClosings)
        { return ReportsEngine.Build(key, from, to, accounts, transactions, invoices, products, movements, services, printing, store, dailyClosings); }
        private static double FindMetric(ReportResult result, string label)
        {
            if (result == null || result.MetricLabels == null || result.MetricValues == null) return 0d;
            for (var i = 0; i < result.MetricLabels.Length && i < result.MetricValues.Length; i++) if (result.MetricLabels[i].IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0) return Parse(result.MetricValues[i]);
            return result.GrandTotal;
        }
        private static string MetricLines(ReportResult result)
        {
            if (result == null) return "لا تتوفر نتيجة.";
            var lines = new List<string>();
            for (var i = 0; i < result.MetricLabels.Length && i < result.MetricValues.Length; i++) lines.Add(result.MetricLabels[i] + ": " + result.MetricValues[i]);
            return String.Join("\n", lines);
        }
        private static string FormatRows(IList<CloudRow> rows)
        {
            if (rows == null || rows.Count == 0) return "لا توجد سجلات في النطاق المحدد.";
            return String.Join("\n", rows.Select((x, i) => (i + 1).ToString(CultureInfo.InvariantCulture) + ". " + x.Name + " — " + x.Total + " " + (x.Quantity ?? String.Empty)));
        }
        private static bool Active(JObject o)
        {
            return o != null && !MoneyMath.B(o, "isDeleted") && !MoneyMath.B(o, "isArchived") &&
                !String.Equals(S(o, "status"), "deleted", StringComparison.OrdinalIgnoreCase);
        }
        private static bool InRange(string date, string from, string to) { var d = ServiceDailyInvoiceEngine.NormalizeDate(date); return String.CompareOrdinal(d, from) >= 0 && String.CompareOrdinal(d, to) <= 0; }
        private static string S(JObject o, string key, string fallback = "") { return o == null || o[key] == null || o[key].Type == JTokenType.Null ? fallback : o[key].ToString(); }
        private static double D(JObject o, string key) { return MoneyMath.D(o, key); }
        private static double Parse(string s) { double value; return MoneyMath.TryParseDoubleInput(s, out value) ? value : 0d; }
        private static string F(double value) { return (Double.IsNaN(value) || Double.IsInfinity(value) ? 0d : value).ToString("N2", CultureInfo.InvariantCulture); }
        private static string Currency(JObject store) { return " " + S(store, "currency", "ر.ي"); }
        private static bool HasAny(string text, params string[] words) { return words.Any(x => text.Contains(Normalize(x))); }
        private static string Normalize(string value)
        {
            return (value ?? String.Empty).Replace('أ', 'ا').Replace('إ', 'ا').Replace('آ', 'ا').Replace('ى', 'ي').Replace('ة', 'ه').ToLowerInvariant();
        }
    }
}
