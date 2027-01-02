using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Rashidi.Accountant.Windows.Infrastructure;
using Rashidi.Accountant.Windows.Models;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class AuthWindow : Window
    {
        private readonly FirebaseConfig _config;
        private readonly FirebaseAuthClient _auth;
        private readonly FirebaseRestClient _db;
        private readonly LocalStore _local;
        private readonly SessionService _sessions;
        private bool _signup;
        private bool _busy;

        public AuthWindow()
        {
            InitializeComponent();
            try
            {
                _config = FirebaseConfig.Load(); _auth = new FirebaseAuthClient(_config); _db = new FirebaseRestClient(_config); _local = new LocalStore(); _sessions = new SessionService(_config, _auth, _db, _local);
            }
            catch (InvalidOperationException ex)
            {
                SetStatusMessage("تعذر تحميل إعداد Firebase. تأكد من وجود الملفين Configuration/firebase.json و Configuration/source-google-services.json بجانب البرنامج، أو استخدم إعداد RASHIDI_FIREBASE_API_KEY. يمكنك استخدام وضع التجربة المحلي عند عدم توفر الإنترنت.");
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("إعداد Firebase", ex, txtError.Text);
                btnSubmit.IsEnabled = false;
                btnForgot.IsEnabled = false;
                btnToggle.IsEnabled = false;
                btnLocal.IsEnabled = true;
            }
            catch (System.IO.FileNotFoundException ex)
            {
                SetStatusMessage("ملفات إعداد Firebase غير مكتملة. أعد تثبيت نسخة البرنامج الكاملة التي تحتوي مجلد Configuration، أو استخدم إعداد الجهاز المحلي. يمكنك استخدام وضع التجربة المحلي عند عدم توفر الاتصال.");
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("إعداد Firebase", ex, txtError.Text);
                btnSubmit.IsEnabled = false;
                btnForgot.IsEnabled = false;
                btnToggle.IsEnabled = false;
                btnLocal.IsEnabled = true;
            }
            catch (Exception ex) { SetStatusMessage("تعذّر التحقق من بيانات الدخول. تحقق من الاتصال بالإنترنت وحاول مرة أخرى."); Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تسجيل الدخول", ex, txtError.Text); btnSubmit.IsEnabled = false; btnLocal.IsEnabled = true; }
        }
        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (_busy || _sessions == null) return;
            SetBusy(true);
            try
            {
                var fast = _sessions.TryLoadFastOfflineSession();
                if (fast != null) { OpenMain(fast); return; }
                var restored = await _sessions.RestoreSessionAsync();
                if (restored != null) OpenMain(restored);
            }
            catch (Exception ex)
            {
                SetStatusMessage("تعذرت استعادة الجلسة المحفوظة. سجّل الدخول من جديد أو استخدم وضع التجربة المحلي.");
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("استعادة الجلسة", ex, txtError.Text);
            }
            finally { SetBusy(false); }
        }
        private void GmailSuffix_Click(object sender, RoutedEventArgs e)
        {
            var email = (txtEmail.Text ?? "").Trim();
            if (email.Length == 0) txtEmail.Text = "@gmail.com";
            else if (!email.Contains("@")) txtEmail.Text = email + "@gmail.com";
            txtEmail.CaretIndex = txtEmail.Text.Length;
            txtEmail.Focus();
        }

        private void LocalMode_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            try
            {
                // Local trial is an independent store. Never erase a saved cloud session here;
                // the local database and PIN gate must succeed before the current window changes.

                // This database scope is fully independent from cloud-room caches and never writes an outbox.
                var localStore = new LocalStore("local-trial");
                var session = new FirebaseSession
                {
                    Uid = "LOCAL-TRIAL", OwnerUid = "LOCAL-TRIAL", OwnerRoomKey = "local_trial",
                    Name = "وضع التجربة المحلي", Email = "", RoleLabel = "محلي",
                    IsOwner = true, IsSubUser = false, IsLocal = true
                };
                var localSync = new CloudSyncService(null, null, localStore);
                localSync.ActivateLocalOnlySession(session);
                // A new local room starts with the same structural accounts/warehouse IDs as Android.
                new AccountingWorkspaceService(localSync).EnsureDefaultStructures();
                if (PinLockWindow.IsPinEnabled(localStore))
                {
                    var gate = new PinLockWindow(localStore, false, true) { Owner = this };
                    if (gate.ShowDialog() != true) return;
                }
                var win = new MainWindow(session, null, localSync, localStore, null);
                win.Show();
                Close();
            }
            catch (Exception ex) { SetStatusMessage("تعذّر فتح قاعدة البيانات المحلية على هذا الجهاز. تحقق من مساحة القرص والصلاحيات."); Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("وضع التجربة المحلي", ex, txtError.Text); }
        }

        private void Toggle_Click(object sender, RoutedEventArgs e)
        {
            _signup = !_signup;
            signupFields.Visibility = _signup ? Visibility.Visible : Visibility.Collapsed;
            txtTitle.Text = _signup ? "إنشاء حساب مالك جديد" : "تسجيل الدخول إلى حسابك";
            btnSubmit.Content = _signup ? "إنشاء الحساب وربط الغرفة" : "تسجيل الدخول";
            btnToggle.Content = _signup ? "العودة إلى تسجيل الدخول" : "إنشاء حساب مالك جديد برمز دعوة";
            btnForgot.Visibility = _signup ? Visibility.Collapsed : Visibility.Visible;
            SetStatusMessage(String.Empty);
        }
        private async void Submit_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _sessions == null) return;
            if (String.IsNullOrWhiteSpace(txtEmail.Text) || String.IsNullOrWhiteSpace(txtPassword.Password)) { SetStatusMessage("أدخل البريد الإلكتروني وكلمة المرور."); return; }
            SetBusy(true);
            try
            {
                FirebaseSession session = _signup
                    ? await _sessions.SignUpOwnerAsync(txtOwnerName.Text, txtStoreName.Text, txtEmail.Text, txtPassword.Password, txtInvitation.Text)
                    : await _sessions.SignInAsync(txtEmail.Text, txtPassword.Password);
                OpenMain(session);
            }
            catch (Exception ex)
            {
                var detail = ex.GetBaseException() == null ? ex.Message : ex.GetBaseException().Message;
                var isNet = ex is FirebaseNetworkException ||
                            ex is System.Net.Http.HttpRequestException ||
                            ex is System.Net.Sockets.SocketException ||
                            ex is System.Net.WebException ||
                            ex is TimeoutException ||
                            (detail != null && (detail.IndexOf("could not be resolved", StringComparison.OrdinalIgnoreCase) >= 0 || detail.IndexOf("Unable to connect", StringComparison.OrdinalIgnoreCase) >= 0));
                SetStatusMessage(isNet
                    ? "لا يوجد اتصال بالإنترنت حالياً. تحقق من الشبكة ثم حاول مرة أخرى."
                    : (String.IsNullOrWhiteSpace(detail) ? "تعذّر إكمال العملية. راجع البيانات المدخلة وحاول مرة أخرى." : detail));
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تسجيل الدخول", ex, txtError.Text);
            }
            finally { SetBusy(false); }
        }
        private async void Forgot_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _sessions == null) return;
            if (String.IsNullOrWhiteSpace(txtEmail.Text)) { SetStatusMessage("أدخل البريد الإلكتروني أولاً."); return; }
            SetBusy(true);
            try { await _sessions.SendPasswordResetAsync(txtEmail.Text); SetStatusMessage("تم إرسال رسالة استعادة كلمة المرور إن كان البريد مسجلاً.", true); }
            catch (Exception ex) { SetStatusMessage("تعذّر إكمال العملية. راجع البيانات المدخلة وحاول مرة أخرى."); Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تسجيل الدخول", ex, txtError.Text); }
            finally { SetBusy(false); }
        }
        private void SetStatusMessage(string message, bool isSuccess = false)
        {
            txtError.Foreground = isSuccess ? System.Windows.Media.Brushes.DarkGreen : System.Windows.Media.Brushes.Firebrick;
            txtError.Text = message ?? String.Empty;
        }

        private void SetBusy(bool value)
        {
            _busy = value; btnSubmit.IsEnabled = !value; btnForgot.IsEnabled = !value; btnToggle.IsEnabled = !value; btnLocal.IsEnabled = !value; btnGmail.IsEnabled = !value;
            btnSubmit.Content = value ? "جارٍ الاتصال بـ Firebase..." : (_signup ? "إنشاء الحساب وربط الغرفة" : "تسجيل الدخول");
        }
        private void OpenMain(FirebaseSession session)
        {
            // Keep each Firebase owner room in its own local SQLite cache/outbox to prevent cross-account data mixing.
            var roomLocal = new LocalStore("room-" + (session.OwnerRoomKey ?? session.OwnerUid ?? session.Uid) + "-user-" + session.Uid);
            var roomSessions = _sessions.ForLocalStore(roomLocal);
            var sync = new CloudSyncService(_db, roomSessions, roomLocal);
            if (PinLockWindow.IsPinEnabled(roomLocal))
            {
                var gate = new PinLockWindow(roomLocal, false, true) { Owner = this };
                if (gate.ShowDialog() != true) return;
            }
            var win = new MainWindow(session, roomSessions, sync, roomLocal, _db); win.Show(); Close();
        }
    }
}
