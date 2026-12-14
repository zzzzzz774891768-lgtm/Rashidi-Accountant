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
            catch (Exception ex) { txtError.Text = "تعذّر التحقق من بيانات الدخول. تحقق من الاتصال بالإنترنت وحاول مرة أخرى."; Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تسجيل الدخول", ex, txtError.Text); btnSubmit.IsEnabled = false; }
        }
        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (_sessions == null) return;
            try
            {
                var restored = await _sessions.RestoreSessionAsync();
                if (restored != null) OpenMain(restored);
            }
            catch { /* إعادة تسجيل الدخول مطلوبة عند انتهاء/إبطال جلسة Firebase. */ }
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
            try
            {
                // Clear any previously cached cloud session locally so returning from this trial
                // opens the sign-in screen and lets the user explicitly switch to another cloud account.
                // This does not perform a Firebase request or register a device.
                if (_local != null) _local.SaveProtectedSession(null);
                else new LocalStore().SaveProtectedSession(null);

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
                    var gate = new PinLockWindow(localStore) { Owner = this };
                    if (gate.ShowDialog() != true) return;
                }
                var win = new MainWindow(session, null, localSync, localStore, null);
                win.Show();
                Close();
            }
            catch (Exception ex) { txtError.Text = "تعذّر فتح قاعدة البيانات المحلية على هذا الجهاز. تحقق من مساحة القرص والصلاحيات."; Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("وضع التجربة المحلي", ex, txtError.Text); }
        }

        private void Toggle_Click(object sender, RoutedEventArgs e)
        {
            _signup = !_signup;
            signupFields.Visibility = _signup ? Visibility.Visible : Visibility.Collapsed;
            txtTitle.Text = _signup ? "إنشاء حساب مالك جديد" : "تسجيل الدخول إلى حسابك";
            btnSubmit.Content = _signup ? "إنشاء الحساب وربط الغرفة" : "تسجيل الدخول";
            btnToggle.Content = _signup ? "العودة إلى تسجيل الدخول" : "إنشاء حساب مالك جديد برمز دعوة";
            btnForgot.Visibility = _signup ? Visibility.Collapsed : Visibility.Visible;
            txtError.Text = "";
        }
        private async void Submit_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _sessions == null) return;
            if (String.IsNullOrWhiteSpace(txtEmail.Text) || String.IsNullOrWhiteSpace(txtPassword.Password)) { txtError.Text = "أدخل البريد الإلكتروني وكلمة المرور."; return; }
            SetBusy(true);
            try
            {
                FirebaseSession session = _signup
                    ? await _sessions.SignUpOwnerAsync(txtOwnerName.Text, txtStoreName.Text, txtEmail.Text, txtPassword.Password, txtInvitation.Text)
                    : await _sessions.SignInAsync(txtEmail.Text, txtPassword.Password);
                OpenMain(session);
            }
            catch (Exception ex) { txtError.Text = "تعذّر إكمال العملية. راجع البيانات المدخلة وحاول مرة أخرى."; Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تسجيل الدخول", ex, txtError.Text); }
            finally { SetBusy(false); }
        }
        private async void Forgot_Click(object sender, RoutedEventArgs e)
        {
            if (_sessions == null) return;
            if (String.IsNullOrWhiteSpace(txtEmail.Text)) { txtError.Text = "أدخل البريد الإلكتروني أولاً."; return; }
            SetBusy(true);
            try { await _sessions.SendPasswordResetAsync(txtEmail.Text); txtError.Foreground = System.Windows.Media.Brushes.DarkGreen; txtError.Text = "تم إرسال رسالة استعادة كلمة المرور إن كان البريد مسجلاً."; }
            catch (Exception ex) { txtError.Text = "تعذّر إكمال العملية. راجع البيانات المدخلة وحاول مرة أخرى."; Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تسجيل الدخول", ex, txtError.Text); }
            finally { SetBusy(false); }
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
            var sync = new CloudSyncService(_db, _sessions, roomLocal);
            if (PinLockWindow.IsPinEnabled(roomLocal))
            {
                var gate = new PinLockWindow(roomLocal) { Owner = this };
                if (gate.ShowDialog() != true) return;
            }
            var win = new MainWindow(session, _sessions, sync, roomLocal, _db); win.Show(); Close();
        }
    }
}
