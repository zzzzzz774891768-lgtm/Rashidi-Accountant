using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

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
        private static readonly Lazy<string> LocalFirebaseApiKey = new Lazy<string>(LoadLocalFirebaseApiKey, true);

        private static string LoadLocalFirebaseApiKey()
        {
            try
            {
                var localConfigPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Configuration", "firebase.local.json");
                if (!File.Exists(localConfigPath)) return String.Empty;
                var localConfigText = File.ReadAllText(localConfigPath);
                var match = Regex.Match(localConfigText, @"""apiKey""\s*:\s*""(?<key>[^""]+)""", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
                return match.Success ? (match.Groups["key"].Value ?? String.Empty).Trim() : String.Empty;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is RegexMatchTimeoutException || ex is ArgumentException)
            { return String.Empty; }
        }

        /// <summary>مسار ملف السجل اليومي بجانب بيانات التطبيق.</summary>
        public static string LogPath
        {
            get
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RashidiAccountant", "logs");
                return Path.Combine(dir, "errors-" + DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".log");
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
            var answer = ShowMessageBox(
                text + "\n\nهل تريد نسخ التفاصيل التقنية لإرسالها للمطوّر؟",
                "محاسب الراشدي — تعذّر إكمال العملية",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer == MessageBoxResult.Yes) TryCopyToClipboard(detail);
        }

        /// <summary>يعرض خطأ تشغيلياً برسالة المستخدم العربية فقط (بدون تفاصيل تقنية).</summary>
        public static void ReportOperational(string context, Exception exception, string friendlyMessage)
        {
            WriteLog(context, exception, Describe(context, exception));
            ShowMessageBox(friendlyMessage, "محاسب الراشدي", MessageBoxButton.OK, MessageBoxImage.Warning, MessageBoxResult.OK);
        }

        public static string Describe(string context, Exception exception)
        {
            var builder = new StringBuilder();
            builder.AppendLine("التاريخ: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            builder.AppendLine("الشاشة: " + (String.IsNullOrWhiteSpace(context) ? "غير محددة" : context));
            var ex = exception;
            var depth = 0;
            while (ex != null)
            {
                builder.AppendLine("---");
                builder.AppendLine("النوع: " + ex.GetType().FullName);
                builder.AppendLine("الرسالة: " + Sanitize(ex.Message));
                if (!String.IsNullOrWhiteSpace(ex.StackTrace)) builder.AppendLine("المسار: " + Sanitize(ex.StackTrace.Trim()));
                ex = ex.InnerException;
                depth++;
                if (depth > 5) break;
            }
            return builder.ToString();
        }

        public static string SafeMessage(Exception exception, string fallback)
        {
            var message = exception == null ? String.Empty : Sanitize(exception.Message);
            return String.IsNullOrWhiteSpace(message) ? (fallback ?? String.Empty) : message;
        }

        public static string Sanitize(string text)
        {
            if (String.IsNullOrEmpty(text)) return text ?? String.Empty;
            var result = text;
            var envKey = Environment.GetEnvironmentVariable("RASHIDI_FIREBASE_API_KEY");
            if (!String.IsNullOrWhiteSpace(envKey)) result = result.Replace(envKey.Trim(), "[REDACTED]");
            var localKey = LocalFirebaseApiKey.Value;
            if (!String.IsNullOrWhiteSpace(localKey)) result = result.Replace(localKey, "[REDACTED]");
            result = Redact(result, @"([?&](?:auth|key|api_key|apiKey|token|access_token|refresh_token|id_token)=)[^&\s""']+", "$1[REDACTED]", RegexOptions.IgnoreCase);
            result = Redact(result, @"(\bBearer\s+)[A-Za-z0-9\-._~+/]+=*", "$1[REDACTED]", RegexOptions.IgnoreCase);
            result = Redact(result, @"(\bx-goog-api-key\s*[:=]\s*)[^\s,;]+", "$1[REDACTED]", RegexOptions.IgnoreCase);
            result = Redact(result, @"(""(?:idToken|refreshToken|id_token|refresh_token|apiKey|api_key|access_token)""\s*:\s*"")[^""]+("")", "$1[REDACTED]$2", RegexOptions.IgnoreCase);
            result = Redact(result, @"AIza[0-9A-Za-z\-_]{20,}", "[REDACTED]", RegexOptions.None);
            result = Redact(result, @"sk-(?:or-v1-)?[A-Za-z0-9\-_]{16,}", "[REDACTED]", RegexOptions.None);
            result = Redact(result, @"gsk_[A-Za-z0-9\-_]{16,}", "[REDACTED]", RegexOptions.None);
            result = Redact(result, @"eyJ[A-Za-z0-9\-_]+\.eyJ[A-Za-z0-9\-_]+\.[A-Za-z0-9\-_]+", "[REDACTED]", RegexOptions.None);
            return result;
        }

        private static string Redact(string input, string pattern, string replacement, RegexOptions options)
        {
            try { return Regex.Replace(input, pattern, replacement, options, TimeSpan.FromMilliseconds(100)); }
            catch (RegexMatchTimeoutException) { return input; }
            catch (ArgumentException) { return input; }
        }

        private static MessageBoxResult ShowMessageBox(string message, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
        {
            Func<MessageBoxResult> show = delegate
            {
                return MessageBox.Show(message ?? String.Empty, caption ?? "محاسب الراشدي", buttons, image, defaultResult);
            };
            try
            {
                var app = Application.Current;
                if (app == null || app.Dispatcher == null) return defaultResult;
                if (app.Dispatcher.CheckAccess()) return show();
                if (app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished) return defaultResult;
                // Never synchronously block a worker while the UI thread may be awaiting that
                // worker. Queue the dialog on the UI dispatcher and let the background task exit.
                app.Dispatcher.BeginInvoke(show, DispatcherPriority.Normal);
                return defaultResult;
            }
            catch (InvalidOperationException) { return defaultResult; }
            catch (TaskCanceledException) { return defaultResult; }
        }

        private static void TryCopyToClipboard(string text)
        {
            Action copy = delegate { try { Clipboard.SetText(text ?? String.Empty); } catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Clipboard copy failed: " + ex.Message); } };
            try
            {
                var app = Application.Current;
                if (app == null || app.Dispatcher == null || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished) return;
                if (app.Dispatcher.CheckAccess()) copy();
                else app.Dispatcher.BeginInvoke(copy, DispatcherPriority.Background);
            }
            catch (InvalidOperationException ex) { System.Diagnostics.Trace.TraceWarning("Clipboard dispatcher unavailable: " + ex.Message); }
        }

        private static void WriteLog(string context, Exception exception, string detail)
        {
            try
            {
                var path = LogPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                lock (LogLock) File.AppendAllText(path, detail + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception loggingError) { System.Diagnostics.Trace.TraceWarning("Error log write failed: " + loggingError.Message); }
        }
    }
}
