using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Rashidi.Accountant.Windows.Infrastructure;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>
    /// Local application PIN gate. Only a SHA-256 digest is persisted in the active SQLite scope.
    /// Five consecutive failures trigger a persisted one-minute lockout.
    /// </summary>
    public partial class PinLockWindow : Window
    {
        private readonly LocalStore _local;
        private readonly bool _setupMode;
        private readonly bool _changeMode;
        private readonly DispatcherTimer _countdown;
        private bool _authenticated;

        public PinLockWindow(LocalStore local) : this(local, false) { }

        /// <param name="changePin">When true and a PIN already exists, require the old PIN before replacing it.</param>
        public PinLockWindow(LocalStore local, bool changePin)
        {
            if (local == null) throw new ArgumentNullException("local");
            _local = local;
            var enabled = IsPinEnabled(local);
            _setupMode = !enabled;
            _changeMode = enabled && changePin;
            InitializeComponent();
            currentPanel.Visibility = _changeMode ? Visibility.Visible : Visibility.Collapsed;
            confirmPanel.Visibility = (_setupMode || _changeMode) ? Visibility.Visible : Visibility.Collapsed;
            txtConfirmLabel.Text = _changeMode ? "تأكيد رمز PIN الجديد" : "تأكيد رمز PIN";
            txtTitle.Text = _changeMode ? "تغيير رمز قفل التطبيق" : (_setupMode ? "إنشاء رمز قفل التطبيق" : "التطبيق مقفل");
            txtMessage.Text = _changeMode
                ? "أدخل الرمز الحالي ثم اختر رمزاً جديداً من 4 إلى 6 أرقام."
                : (_setupMode ? "اختر رمزاً من 4 إلى 6 أرقام. سيُحفظ بصمة SHA-256 فقط." : "أدخل رمز PIN للمتابعة.");
            btnCancel.Content = _changeMode ? "إلغاء" : "عودة";
            _countdown = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _countdown.Tick += (s, e) => RefreshLockMessage();
        }

        public static bool IsPinEnabled(LocalStore local)
        {
            return local != null && String.Equals(local.GetMeta("security.pin.enabled"), "1", StringComparison.Ordinal) &&
                   !String.IsNullOrWhiteSpace(local.GetMeta("security.pin.sha256"));
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            RefreshLockMessage();
            if (_changeMode) txtCurrentPin.Focus();
            else txtPin.Focus();
            if (!_setupMode) _countdown.Start();
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // The mandatory lock dialog is not dismissible by the close button, Alt+F4,
            // application shutdown, or a DialogResult=false path until PIN verification.
            if (!_setupMode && !_changeMode && !_authenticated)
            {
                e.Cancel = true;
                txtMessage.Text = "يجب إدخال رمز PIN الصحيح لفتح التطبيق.";
                return;
            }
            _countdown.Stop();
        }

        private void Confirm_Click(object sender, RoutedEventArgs e)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (ReadLong("security.pin.locked_until") > now) { RefreshLockMessage(); return; }

            if (_setupMode)
            {
                var newPin = txtPin.Password ?? String.Empty;
                if (!IsValidPin(newPin)) { txtMessage.Text = "يجب أن يتكون الرمز من 4 إلى 6 أرقام فقط."; return; }
                if (!String.Equals(newPin, txtConfirmPin.Password ?? String.Empty, StringComparison.Ordinal))
                { txtMessage.Text = "رمزا PIN غير متطابقين."; return; }
                SavePin(newPin);
                _authenticated = true;
                DialogResult = true; return;
            }

            var expected = _local.GetMeta("security.pin.sha256") ?? String.Empty;
            var candidate = _changeMode ? (txtCurrentPin.Password ?? String.Empty) : (txtPin.Password ?? String.Empty);
            if (!IsValidPin(candidate) || !FixedTimeEquals(expected, HashPin(candidate)))
            {
                RegisterFailedAttempt(now);
                if (_changeMode) txtCurrentPin.Clear(); else txtPin.Clear();
                if (_changeMode) txtCurrentPin.Focus(); else txtPin.Focus();
                return;
            }

            if (_changeMode)
            {
                var newPin = txtPin.Password ?? String.Empty;
                if (!IsValidPin(newPin)) { txtMessage.Text = "يجب أن يتكون الرمز الجديد من 4 إلى 6 أرقام فقط."; return; }
                if (String.Equals(candidate, newPin, StringComparison.Ordinal)) { txtMessage.Text = "اختر رمزاً جديداً مختلفاً عن الرمز الحالي."; return; }
                if (!String.Equals(newPin, txtConfirmPin.Password ?? String.Empty, StringComparison.Ordinal))
                { txtMessage.Text = "تأكيد رمز PIN الجديد غير مطابق."; return; }
                SavePin(newPin);
                _authenticated = true;
                DialogResult = true; return;
            }

            _local.SetMeta("security.pin.failed", "0");
            _local.SetMeta("security.pin.locked_until", "0");
            _authenticated = true;
            DialogResult = true;
        }

        private void SavePin(string pin)
        {
            _local.SetMeta("security.pin.sha256", HashPin(pin));
            _local.SetMeta("security.pin.enabled", "1");
            _local.SetMeta("security.pin.failed", "0");
            _local.SetMeta("security.pin.locked_until", "0");
        }

        private void RegisterFailedAttempt(long now)
        {
            var failed = (int)Math.Min(100, ReadLong("security.pin.failed") + 1);
            if (failed >= 5)
            {
                _local.SetMeta("security.pin.failed", "0");
                _local.SetMeta("security.pin.locked_until", (now + 60000L).ToString(CultureInfo.InvariantCulture));
                txtMessage.Text = "تم تجاوز خمس محاولات. أُغلق إدخال الرمز لمدة دقيقة.";
            }
            else
            {
                _local.SetMeta("security.pin.failed", failed.ToString(CultureInfo.InvariantCulture));
                txtMessage.Text = "رمز PIN غير صحيح. المحاولات المتبقية: " + (5 - failed) + ".";
            }
        }

        private void RefreshLockMessage()
        {
            var until = ReadLong("security.pin.locked_until");
            var remaining = until - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var enabled = remaining <= 0;
            txtPin.IsEnabled = enabled;
            txtCurrentPin.IsEnabled = enabled;
            txtConfirmPin.IsEnabled = enabled;
            if (!enabled)
            {
                var seconds = (int)Math.Ceiling(remaining / 1000d);
                txtMessage.Text = "القفل المؤقت نشط. أعد المحاولة بعد " + seconds + " ثانية.";
            }
            else if (!_setupMode && !String.IsNullOrEmpty(txtMessage.Text) && txtMessage.Text.StartsWith("القفل المؤقت", StringComparison.Ordinal))
            {
                txtMessage.Text = _changeMode ? "أدخل الرمز الحالي ثم اختر رمزاً جديداً." : "يمكنك المحاولة الآن.";
            }
        }

        private long ReadLong(string key)
        {
            long value; return Int64.TryParse(_local.GetMeta(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : 0L;
        }
        private static bool IsValidPin(string value) { return value != null && value.Length >= 4 && value.Length <= 6 && value.All(c => c >= '0' && c <= '9'); }
        private static string HashPin(string pin)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(pin))).Replace("-", String.Empty).ToLowerInvariant();
        }
        private static bool FixedTimeEquals(string left, string right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            var diff = 0; for (var i = 0; i < left.Length; i++) diff |= left[i] ^ right[i]; return diff == 0;
        }
        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            if (!_setupMode && !_changeMode)
            {
                txtMessage.Text = "لا يمكن تجاوز قفل التطبيق. أدخل رمز PIN الصحيح للمتابعة.";
                txtPin.Focus();
                return;
            }
            DialogResult = false;
        }
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { Confirm_Click(this, new RoutedEventArgs()); e.Handled = true; }
            if (e.Key == Key.Escape)
            {
                if (_setupMode || _changeMode) Cancel_Click(this, new RoutedEventArgs());
                else txtMessage.Text = "لا يمكن تجاوز قفل التطبيق. أدخل رمز PIN الصحيح للمتابعة.";
                e.Handled = true;
            }
        }
    }
}
