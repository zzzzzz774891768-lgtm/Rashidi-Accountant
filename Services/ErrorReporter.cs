using System;
using System.IO;
using System.Text;
using System.Windows;

namespace Rashidi.Accountant.Windows.Services
{
    /// <summary>
    /// رسائل الأخطاء للمستخدم: عربية دائماً، برسالة مفهومة أولاً، ثم «نسخ التفاصيل».
    /// سبب وجودها: أي عطل كان يظهر برسالة إنجليزية غير مفهومة (مثل استثناء WPF الخام)
    /// ولا يستطيع صاحب المحل إبلاغنا بما حدث. الآن كل عطل يشرح نفسه ويُسجَّل في ملف.
    /// </summary>
    public static class ErrorReporter
    {
        private static readonly object LogLock = new object();

        /// <summary>مسار ملف السجل اليومي بجانب بيانات التطبيق.</summary>
        public static string LogPath
        {
            get
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RashidiAccountant", "logs");
                return Path.Combine(dir, "errors-" + DateTime.Now.ToString("yyyy-MM-dd") + ".log");
            }
        }

        /// <summary>يعرض رسالة عربية واضحة، ويحفظ التفاصيل التقنية في السجل.</summary>
        public static void Report(string context, Exception exception, string friendlyMessage = null)
        {
            var detail = Describe(context, exception);
            WriteLog(context, exception, detail);
            var text = String.IsNullOrWhiteSpace(friendlyMessage)
                ? "تعذّر إكمال هذه الخطوة. لم يتغيّر أي شيء في بياناتك.\n\nجرّب مرة أخرى، أو أغلق الشاشة وافتحها من جديد."
                : friendlyMessage;
            var answer = MessageBox.Show(
                text + "\n\nهل تريد نسخ التفاصيل التقنية لإرسالها للمطوّر؟",
                "محاسب الراشدي — تعذّر إكمال العملية",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer == MessageBoxResult.Yes) TryCopyToClipboard(detail);
        }

        /// <summary>يعرض خطأ تشغيلياً برسالة المستخدم العربية فقط (بدون تفاصيل تقنية).</summary>
        public static void ReportOperational(string context, Exception exception, string friendlyMessage)
        {
            WriteLog(context, exception, Describe(context, exception));
            MessageBox.Show(friendlyMessage, "محاسب الراشدي", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        public static string Describe(string context, Exception exception)
        {
            var builder = new StringBuilder();
            builder.AppendLine("التاريخ: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            builder.AppendLine("الشاشة: " + (String.IsNullOrWhiteSpace(context) ? "غير محددة" : context));
            var ex = exception;
            var depth = 0;
            while (ex != null)
            {
                builder.AppendLine("---");
                builder.AppendLine("النوع: " + ex.GetType().FullName);
                builder.AppendLine("الرسالة: " + ex.Message);
                if (!String.IsNullOrWhiteSpace(ex.StackTrace)) builder.AppendLine("المسار: " + ex.StackTrace.Trim());
                ex = ex.InnerException;
                depth++;
                if (depth > 5) break;
            }
            return builder.ToString();
        }

        private static void TryCopyToClipboard(string text)
        {
            try { Clipboard.SetText(text); } catch { /* الحافظة قد تكون مشغولة؛ لا نُفشل العملية. */ }
        }

        private static void WriteLog(string context, Exception exception, string detail)
        {
            try
            {
                var path = LogPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                lock (LogLock) File.AppendAllText(path, detail + Environment.NewLine, Encoding.UTF8);
            }
            catch { /* التسجيل مساعد فقط ولا يجوز أن يُخفي الخطأ الأصلي. */ }
        }
    }
}
