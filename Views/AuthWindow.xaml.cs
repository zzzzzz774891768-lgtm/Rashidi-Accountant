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
            catch (Exception ex) { txtError.Text = ex.Message; btnSubmit.IsEnabled = false; }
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
            catch (Exception ex) { txtError.Text = ex.Message; }
            finally { SetBusy(false); }
        }
        private async void Forgot_Click(object sender, RoutedEventArgs e)
        {
            if (_sessions == null) return;
            if (String.IsNullOrWhiteSpace(txtEmail.Text)) { txtError.Text = "أدخل البريد الإلكتروني أولاً."; return; }
            SetBusy(true);
            try { await _sessions.SendPasswordResetAsync(txtEmail.Text); txtError.Foreground = System.Windows.Media.Brushes.DarkGreen; txtError.Text = "تم إرسال رسالة استعادة كلمة المرور إن كان البريد مسجلاً."; }
            catch (Exception ex) { txtError.Text = ex.Message; }
            finally { SetBusy(false); }
        }
        private void SetBusy(bool value)
        {
            _busy = value; btnSubmit.IsEnabled = !value; btnForgot.IsEnabled = !value; btnToggle.IsEnabled = !value;
            btnSubmit.Content = value ? "جارٍ الاتصال بـ Firebase..." : (_signup ? "إنشاء الحساب وربط الغرفة" : "تسجيل الدخول");
        }
        private void OpenMain(FirebaseSession session)
        {
            // Keep each Firebase owner room in its own local SQLite cache/outbox to prevent cross-account data mixing.
            var roomLocal = new LocalStore("room-" + (session.OwnerRoomKey ?? session.OwnerUid ?? session.Uid) + "-user-" + session.Uid);
            var sync = new CloudSyncService(_db, _sessions, roomLocal);
            var win = new MainWindow(session, _sessions, sync, roomLocal, _db); win.Show(); Close();
        }
    }
}
