using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace Rashidi.Accountant.Windows
{
    public partial class App : Application
    {
        private const string ShowInstanceEventName = @"Local\Rashidi.Accountant.Windows.ShowInstance";
        private static System.Threading.Mutex _instanceMutex;
        private static bool _ownsInstanceMutex;
        private static System.Threading.EventWaitHandle _showInstanceEvent;
        private static System.Threading.RegisteredWaitHandle _showInstanceRegistration;
        private static readonly object CrashLogLock = new object();

        public App()
        {
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            bool createdNew;
            _instanceMutex = new System.Threading.Mutex(true, @"Local\Rashidi.Accountant.Windows.SingleInstance", out createdNew);
            if (!createdNew)
            {
                _instanceMutex.Dispose();
                _instanceMutex = null;
                if (!SignalRunningInstanceToShow() && !ActivateRunningInstance())
                {
                    // If the first instance is still initializing its window, wait briefly and try once more.
                    System.Threading.Thread.Sleep(900);
                    if (!SignalRunningInstanceToShow() && !ActivateRunningInstance())
                        MessageBox.Show("محاسب الراشدي يعمل في الخلفية الآن. افتحه من أيقونة البرنامج بجوار الساعة أو أغلقَه من مدير المهام ثم أعد فتحه.", "تنبيه", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                Shutdown();
                return;
            }
            _ownsInstanceMutex = true;
            RegisterShowInstanceListener();
            ConfigureDisplay();
            // Windows 7 SP1 may not negotiate TLS 1.2 by default. Preserve newer system defaults (e.g. TLS 1.3).
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            ServicePointManager.Expect100Continue = false;
            if (ServicePointManager.DefaultConnectionLimit < 16) ServicePointManager.DefaultConnectionLimit = 16;
            base.OnStartup(e);
            // الأجهزة الضعيفة (ويندوز 7 أو بدون تسريع رسومي كامل): 30 إطاراً للحركة لتخفيف المعالج.
            try
            {
                if ((System.Windows.Media.RenderCapability.Tier >> 16) < 2 || Environment.OSVersion.Version < new Version(6, 2))
                    System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty.OverrideMetadata(
                        typeof(System.Windows.Media.Animation.Timeline), new FrameworkPropertyMetadata { DefaultValue = 30 });
            }
            catch (ArgumentException) { /* تحسين اختياري: لا يوقف تشغيل البرنامج. */ }
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);

        private void RegisterShowInstanceListener()
        {
            try
            {
                bool createdEvent;
                _showInstanceEvent = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, ShowInstanceEventName, out createdEvent);
                _showInstanceRegistration = System.Threading.ThreadPool.RegisterWaitForSingleObject(
                    _showInstanceEvent,
                    (state, timedOut) =>
                    {
                        if (timedOut) return;
                        var dispatcher = Current == null ? null : Current.Dispatcher;
                        if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
                        try
                        {
                            dispatcher.BeginInvoke(new Action(RestoreAnyWindowToFront), DispatcherPriority.Normal);
                        }
                        catch (InvalidOperationException ex) { Trace.WriteLine(ex); }
                    },
                    null,
                    -1,
                    false);
            }
            catch (Exception ex) { Trace.WriteLine("Show-instance listener could not be registered: " + ex.Message); }
        }

        private static bool SignalRunningInstanceToShow()
        {
            try
            {
                System.Threading.EventWaitHandle existing;
                if (System.Threading.EventWaitHandle.TryOpenExisting(ShowInstanceEventName, out existing))
                {
                    using (existing)
                    {
                        return existing.Set();
                    }
                }
            }
            catch (Exception ex) { Trace.WriteLine("SignalRunningInstanceToShow failed: " + ex.Message); }
            return false;
        }

        private static void RestoreAnyWindowToFront()
        {
            try
            {
                var app = Current;
                if (app == null) return;
                Window target = app.MainWindow;
                if (target == null)
                {
                    foreach (Window win in app.Windows)
                    {
                        if (win != null) { target = win; break; }
                    }
                }
                if (target == null) return;
                var mainWin = target as Views.MainWindow;
                if (mainWin != null)
                {
                    mainWin.RestoreFromTray();
                    return;
                }
                if (!target.IsVisible) target.Show();
                if (target.WindowState == WindowState.Minimized) target.WindowState = WindowState.Normal;
                target.Activate();
                target.Topmost = true;
                target.Topmost = false;
                target.Focus();
            }
            catch (Exception ex) { Trace.WriteLine("RestoreAnyWindowToFront failed: " + ex.Message); }
        }

        /// <summary>يُظهر نافذة النسخة المفتوحة بدل الاكتفاء برسالة "قيد التشغيل".</summary>
        private static bool ActivateRunningInstance()
        {
            try
            {
                using (var current = Process.GetCurrentProcess())
                {
                    foreach (var other in Process.GetProcessesByName(current.ProcessName))
                    {
                        using (other)
                        {
                            if (other.Id == current.Id || other.SessionId != current.SessionId) continue;
                            var window = other.MainWindowHandle;
                            if (window == IntPtr.Zero) continue;
                            if (IsIconic(window)) ShowWindow(window, 9); // SW_RESTORE
                            SetForegroundWindow(window);
                            return true;
                        }
                    }
                }
            }
            catch (InvalidOperationException ex) { Trace.WriteLine(ex); }
            catch (System.ComponentModel.Win32Exception ex) { Trace.WriteLine(ex); }
            return false;
        }

        /// <summary>أرقام 0-9 دائماً (مثل الأندرويد)، وتلميح عربي لخانات التاريخ.</summary>
        private static void ConfigureDisplay()
        {
            // استبدال الأرقام في WPF يحوّل الفاصلة إلى U+066B التي لا يملكها خط ويندوز 7 فتظهر مربعاً.
            foreach (var type in new[] { typeof(TextBlock), typeof(TextBox), typeof(Run) })
                NumberSubstitution.SubstitutionProperty.OverrideMetadata(type, new FrameworkPropertyMetadata(NumberSubstitutionMethod.European));

            EventManager.RegisterClassHandler(typeof(DatePicker), FrameworkElement.SizeChangedEvent,
                new SizeChangedEventHandler((sender, args) => SetDateWatermark((DatePicker)sender)));
            EventManager.RegisterClassHandler(typeof(DatePicker), DatePicker.SelectedDateChangedEvent,
                new EventHandler<SelectionChangedEventArgs>((sender, args) => SetDateWatermark((DatePicker)sender)));
        }

        private static void SetDateWatermark(DatePicker picker)
        {
            picker.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (picker.Template == null) return;
                var box = picker.Template.FindName("PART_TextBox", picker) as DatePickerTextBox;
                if (box == null || box.Template == null) return;
                var watermark = box.Template.FindName("PART_Watermark", box) as ContentControl;
                if (watermark != null) watermark.Content = "التاريخ";
            }), DispatcherPriority.Background);
        }


        /// <summary>رموز المستوى الإضافي (الإيموجي) لا يعرضها ويندوز 7؛ تُستبدل عند العرض فقط دون تغيير البيانات.</summary>
        internal static string SafeGlyph(string glyph)
        {
            if (Environment.OSVersion.Version >= new Version(6, 2)) return glyph;
            foreach (var ch in glyph ?? String.Empty)
                if (Char.IsSurrogate(ch)) return "◆";
            return glyph;
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            WriteFatalLog("WPF Dispatcher", e.Exception);
            if (IsFatalException(e.Exception))
            {
                e.Handled = false;
                return;
            }
            e.Handled = true;
            try
            {
                // رسالة عربية مفهومة + زر نسخ التفاصيل، بدل نص الاستثناء الإنجليزي الخام.
                Rashidi.Accountant.Windows.Services.ErrorReporter.Report("خطأ غير متوقع في الواجهة", e.Exception,
                    "حدث خطأ غير متوقع، وتم منع إغلاق البرنامج. بياناتك سليمة. احفظ عملك ثم أعد المحاولة.");
            }
            catch (Exception reportError) { System.Diagnostics.Trace.TraceWarning("Could not show dispatcher error notification: " + reportError.Message); }
        }

        private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            var ex = e.ExceptionObject as Exception;
            WriteFatalLog(e.IsTerminating ? "AppDomain terminating" : "AppDomain", ex);
            // AppDomain events may arrive on worker threads. Never create a WPF window
            // from a non-UI thread, and never block CLR termination waiting for dispatch.
            if (!e.IsTerminating && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                Action show = delegate
                {
                    if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                    try
                    {
                        MessageBox.Show("حدث خطأ خارج واجهة WPF." +
                            "\n\nالتفاصيل: " + Rashidi.Accountant.Windows.Services.ErrorReporter.Sanitize(ex == null ? Convert.ToString(e.ExceptionObject) : ex.GetBaseException().Message),
                            "محاسب الراشدي - خطأ عام", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                    catch (Exception mbError) { System.Diagnostics.Trace.TraceWarning("Could not show AppDomain MessageBox: " + mbError.Message); }
                };
                try
                {
                    if (Dispatcher.CheckAccess()) show();
                    else Dispatcher.BeginInvoke(show, System.Windows.Threading.DispatcherPriority.Background);
                }
                catch (InvalidOperationException dispatchError)
                {
                    System.Diagnostics.Trace.TraceWarning("Could not dispatch AppDomain error notification: " + dispatchError.Message);
                }
            }
        }

        private void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            var flattened = e.Exception == null ? null : e.Exception.Flatten();
            WriteFatalLog("Unobserved Task", flattened ?? e.Exception);
            if (flattened != null && !flattened.InnerExceptions.Any(IsFatalException) && !IsFatalException(flattened))
                e.SetObserved();
        }

        private static bool IsFatalException(Exception exception)
        {
            if (exception == null) return false;
            var aggregate = exception as AggregateException;
            if (aggregate != null) return aggregate.Flatten().InnerExceptions.Any(IsFatalException);
            return exception is OutOfMemoryException || exception is StackOverflowException ||
                exception is AccessViolationException || exception is AppDomainUnloadedException ||
                exception is BadImageFormatException || exception is CannotUnloadAppDomainException;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                if (_showInstanceRegistration != null)
                {
                    try { _showInstanceRegistration.Unregister(null); } catch (Exception ex) { Trace.WriteLine(ex); }
                    _showInstanceRegistration = null;
                }
                if (_showInstanceEvent != null)
                {
                    try { _showInstanceEvent.Dispose(); } catch (Exception ex) { Trace.WriteLine(ex); }
                    _showInstanceEvent = null;
                }
                if (_instanceMutex != null)
                {
                    if (_ownsInstanceMutex) { try { _instanceMutex.ReleaseMutex(); } catch (ApplicationException releaseError) { System.Diagnostics.Trace.WriteLine("Instance mutex was already released or not owned: " + releaseError.Message); } _ownsInstanceMutex = false; }
                    _instanceMutex.Dispose();
                    _instanceMutex = null;
                }
            }
            finally { base.OnExit(e); }
        }

        private static void WriteFatalLog(string source, Exception exception)
        {
            try
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RashidiAccountant", "logs");
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, "crash_log.txt");
                lock (CrashLogLock)
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > 5L * 1024L * 1024L)
                    {
                        var rotated = path + ".old";
                        if (File.Exists(rotated)) File.Delete(rotated);
                        File.Move(path, rotated);
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " | " + source + Environment.NewLine +
                        Rashidi.Accountant.Windows.Services.ErrorReporter.Sanitize(exception == null ? "Unknown error" : exception.ToString()) + Environment.NewLine + "----------------------------------------" + Environment.NewLine);
                }
            }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
        }
    }
}
