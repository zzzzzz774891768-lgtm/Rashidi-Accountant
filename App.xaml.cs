using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Rashidi.Accountant.Windows
{
    public partial class App : Application
    {
        public App()
        {
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            // Windows 7 SP1 may not negotiate TLS 1.2 by default. Set protocols before any Firebase HTTP client is created.
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            ServicePointManager.Expect100Continue = false;
            base.OnStartup(e);
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            WriteFatalLog("WPF Dispatcher", e.Exception);
            e.Handled = true;
            try
            {
                MessageBox.Show("حدث خطأ غير متوقع، وتم منع إغلاق واجهة البرنامج. احفظ عملك ثم أعد المحاولة.\n\nالتفاصيل: " +
                    (e.Exception == null ? "غير متاحة" : e.Exception.GetBaseException().Message),
                    "محاسب الراشدي - خطأ غير متوقع", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { /* لا نسمح لفشل عرض الرسالة بإخفاء الخطأ الأصلي. */ }
        }

        private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            var ex = e.ExceptionObject as Exception;
            WriteFatalLog(e.IsTerminating ? "AppDomain terminating" : "AppDomain", ex);
            // AppDomain unhandled exceptions may terminate the CLR; logging and notification are best effort only.
            try
            {
                MessageBox.Show("حدث خطأ خارج واجهة WPF." + (e.IsTerminating ? " قد يضطر النظام إلى إنهاء العملية لحماية البيانات." : "") +
                    "\n\nالتفاصيل: " + (ex == null ? Convert.ToString(e.ExceptionObject) : ex.GetBaseException().Message),
                    "محاسب الراشدي - خطأ عام", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { }
        }

        private void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            WriteFatalLog("Unobserved Task", e.Exception);
            if (e.Exception != null) e.SetObserved();
        }

        private static void WriteFatalLog(string source, Exception exception)
        {
            try
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RashidiAccountant", "Logs");
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, "application-errors.log");
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " | " + source + Environment.NewLine +
                    (exception == null ? "Unknown error" : exception.ToString()) + Environment.NewLine + "----------------------------------------" + Environment.NewLine);
            }
            catch { }
        }
    }
}
