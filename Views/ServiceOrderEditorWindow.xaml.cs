using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class ServiceOrderEditorWindow : Window
    {
        private readonly JObject _existing;
        private readonly List<int> _pattern = new List<int>();
        private bool _isDrawingPattern;
        public JObject Order { get; private set; }

        public ServiceOrderEditorWindow(JObject existing = null)
        {
            InitializeComponent();
            _existing = existing == null ? null : (JObject)existing.DeepClone();
            dpDate.SelectedDate = DateTime.Today;
            txtTime.Text = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            cmbCategory.SelectedIndex = 0;
            cmbStatus.SelectedIndex = 0;
            if (_existing != null) LoadExisting();
            UpdateTotal();
        }

        public void ApplyServiceRequest(string title, string notes)
        {
            if (!String.IsNullOrWhiteSpace(title) &&
                (String.IsNullOrWhiteSpace(txtTitle.Text) || title.IndexOf("استعادة", StringComparison.OrdinalIgnoreCase) >= 0))
                txtTitle.Text = title.Trim();
            if (!String.IsNullOrWhiteSpace(notes))
            {
                if (String.IsNullOrWhiteSpace(txtNotes.Text)) txtNotes.Text = notes.Trim();
                else if (txtNotes.Text.IndexOf(notes.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                    txtNotes.Text = txtNotes.Text.Trim() + Environment.NewLine + notes.Trim();
            }
        }

        public void ApplyDetectedDevice(AndroidDeviceInfo info)
        {
            if (info == null) return;
            txtDeviceModel.Text = info.Model ?? String.Empty;
            txtDeviceSerial.Text = info.SerialNumber ?? String.Empty;
            if (String.IsNullOrWhiteSpace(txtTitle.Text))
                txtTitle.Text = "فحص / صيانة جهاز " + (String.IsNullOrWhiteSpace(info.Model) ? "Android" : info.Model);
            var deviceNote = "بيانات USB المكتشفة: " + (info.Manufacturer ?? String.Empty) + " " + (info.Model ?? String.Empty) +
                "؛ Device: " + (info.DeviceName ?? String.Empty) + "؛ Android: " + (info.AndroidVersion ?? String.Empty) +
                "؛ Processor: " + (info.ProcessorFamily ?? String.Empty);
            if (String.IsNullOrWhiteSpace(txtNotes.Text)) txtNotes.Text = deviceNote;
            else if (txtNotes.Text.IndexOf(info.SerialNumber ?? "", StringComparison.OrdinalIgnoreCase) < 0 && !String.IsNullOrWhiteSpace(info.SerialNumber))
                txtNotes.Text = txtNotes.Text.Trim() + Environment.NewLine + deviceNote;
        }

        private void LoadExisting()
        {
            txtNumber.Text = (string)_existing["number"] ?? "";
            txtCustomer.Text = (string)_existing["custName"] ?? "";
            txtPhone.Text = (string)_existing["custPhone"] ?? "";
            txtDeviceModel.Text = (string)_existing["deviceModel"] ?? "";
            txtDeviceSerial.Text = (string)_existing["deviceSerial"] ?? "";
            txtTitle.Text = (string)_existing["title"] ?? "";
            txtPrice.Text = Money(_existing["price"]);
            txtQty.Text = Math.Max(1, (int?)_existing["qty"] ?? 1).ToString(CultureInfo.InvariantCulture);
            txtTime.Text = (string)_existing["time"] ?? txtTime.Text;
            txtNotes.Text = (string)_existing["notes"] ?? "";
            DateTime date; if (DateTime.TryParse((string)_existing["date"], CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) dpDate.SelectedDate = date;
            SelectComboByContent(cmbCategory, (string)_existing["category"]);
            var status = (string)_existing["status"] ?? "pending";
            foreach (ComboBoxItem item in cmbStatus.Items) if ((string)item.Tag == status) { cmbStatus.SelectedItem = item; break; }
            var lockType = (string)_existing["lockType"] ?? "none";
            rbPin.IsChecked = lockType == "pin"; rbPattern.IsChecked = lockType == "pattern"; rbNoLock.IsChecked = lockType != "pin" && lockType != "pattern";
            txtPin.Password = (string)_existing["lockPin"] ?? "";
            var saved = _existing["lockPattern"] as JArray;
            if (saved != null) foreach (var value in saved) { var n = (int?)value ?? 0; if (n >= 1 && n <= 9 && !_pattern.Contains(n)) _pattern.Add(n); }
            UpdatePatternPreview();
            UpdateLockPanels();
        }

        private static string Money(JToken token) { return MoneyValue(token).ToString("0.##", CultureInfo.InvariantCulture); }
        private static double MoneyValue(JToken token) { return MoneyMath.Safe(token); }
        private static void SelectComboByContent(ComboBox combo, string value)
        {
            foreach (ComboBoxItem item in combo.Items) if (String.Equals(item.Content == null ? "" : item.Content.ToString(), value ?? "", StringComparison.OrdinalIgnoreCase)) { combo.SelectedItem = item; return; }
        }
        private string SelectedStatus()
        {
            var item = cmbStatus.SelectedItem as ComboBoxItem;
            return item == null ? "pending" : (string)item.Tag ?? "pending";
        }
        private string SelectedCategory()
        {
            var item = cmbCategory.SelectedItem as ComboBoxItem;
            return item == null ? "أخرى" : item.Content.ToString();
        }
        private void PriceOrQty_Changed(object sender, TextChangedEventArgs e) { UpdateTotal(); }
        private void UpdateTotal()
        {
            if (txtPrice == null || txtQty == null || txtTotal == null) return;
            double price, qty;
            if (MoneyMath.TryParseDoubleInput(txtPrice.Text, out price) &&
                MoneyMath.TryParseDoubleInput(txtQty.Text, out qty) &&
                !Double.IsNaN(price) && !Double.IsInfinity(price) && !Double.IsNaN(qty) && !Double.IsInfinity(qty) && !Double.IsInfinity(price * qty))
                txtTotal.Text = Math.Round(price * qty, 2, MidpointRounding.AwayFromZero).ToString("N2", CultureInfo.InvariantCulture);
            else txtTotal.Text = "0.00";
        }
        private void LockType_Changed(object sender, RoutedEventArgs e) { UpdateLockPanels(); }
        private void UpdateLockPanels()
        {
            if (pinPanel == null || patternPanel == null) return;
            pinPanel.Visibility = rbPin.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            patternPanel.Visibility = rbPattern.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
        private void PatternPoint_Click(object sender, RoutedEventArgs e)
        {
            AddPatternPoint(sender);
        }
        private void PatternGrid_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            _isDrawingPattern = true;
            AddPatternPoint(e.OriginalSource as DependencyObject);
        }
        private void PatternGrid_MouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            _isDrawingPattern = false;
        }
        private void PatternPoint_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (_isDrawingPattern && e.LeftButton == System.Windows.Input.MouseButtonState.Pressed) AddPatternPoint(sender);
        }
        private void AddPatternPoint(object source)
        {
            var button = source as Button;
            if (button == null)
            {
                var current = source as DependencyObject;
                while (current != null && !(current is Button) && (current is System.Windows.Media.Visual || current is System.Windows.Media.Media3D.Visual3D)) current = System.Windows.Media.VisualTreeHelper.GetParent(current);
                button = current as Button;
            }
            if (button == null) return;
            int point; if (!Int32.TryParse(Convert.ToString(button.Tag, CultureInfo.InvariantCulture), out point)) return;
            if (!_pattern.Contains(point)) _pattern.Add(point);
            UpdatePatternPreview();
        }
        private void ClearPattern_Click(object sender, RoutedEventArgs e) { _pattern.Clear(); UpdatePatternPreview(); }
        private void UpdatePatternPreview() { txtPatternPreview.Text = _pattern.Count == 0 ? "النمط: —" : "النمط: " + String.Join(" - ", _pattern.Select(x => x.ToString(CultureInfo.InvariantCulture))); }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                double price; int qty;
                if (!MoneyMath.TryParseDoubleInput(txtPrice.Text, out price) || Double.IsNaN(price) || Double.IsInfinity(price) || price < 0) throw new InvalidOperationException("أدخل سعراً صحيحاً غير سالب.");
                if (!MoneyMath.TryParseIntInput(txtQty.Text, out qty) || qty < 1) throw new InvalidOperationException("الكمية يجب أن تكون واحداً أو أكثر.");
                if (Double.IsNaN(price * qty) || Double.IsInfinity(price * qty)) throw new InvalidOperationException("إجمالي الطلب خارج النطاق الرقمي الصالح.");
                if (String.IsNullOrWhiteSpace(txtCustomer.Text) || String.IsNullOrWhiteSpace(txtTitle.Text)) throw new InvalidOperationException("اسم العميل ووصف الخدمة مطلوبان.");
                var lockType = rbPin.IsChecked == true ? "pin" : rbPattern.IsChecked == true ? "pattern" : "none";
                if (lockType == "pin" && String.IsNullOrWhiteSpace(txtPin.Password)) throw new InvalidOperationException("أدخل رمز PIN أو اختر بدون قفل.");
                if (lockType == "pattern" && _pattern.Count < 3) throw new InvalidOperationException("النمط يجب أن يحتوي على ثلاث نقاط مختلفة على الأقل.");
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var id = _existing == null ? "SRV-" + now.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) : (string)_existing["id"];
                var date = (dpDate.SelectedDate ?? DateTime.Today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var status = SelectedStatus();
                Order = _existing == null ? new JObject() : (JObject)_existing.DeepClone();
                Order["id"] = id; Order["number"] = String.IsNullOrWhiteSpace(txtNumber.Text) ? id : txtNumber.Text;
                Order["date"] = date; Order["time"] = txtTime.Text.Trim(); Order["custName"] = txtCustomer.Text.Trim();
                Order["custPhone"] = txtPhone.Text.Trim(); Order["deviceModel"] = txtDeviceModel.Text.Trim(); Order["deviceSerial"] = txtDeviceSerial.Text.Trim(); Order["category"] = SelectedCategory(); Order["title"] = txtTitle.Text.Trim();
                Order["price"] = price; Order["qty"] = qty; Order["total"] = Math.Round(price * qty, 2, MidpointRounding.AwayFromZero);
                Order["lockType"] = lockType; Order["lockPattern"] = lockType == "pattern" ? new JArray(_pattern) : new JArray();
                Order["lockPin"] = lockType == "pin" ? txtPin.Password : String.Empty; Order["status"] = status;
                if (status == "delivered" && String.IsNullOrWhiteSpace((string)Order["deliveredDate"]))
                    Order["deliveredDate"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                Order["notes"] = txtNotes.Text.Trim(); Order["isArchived"] = false; Order["isDeleted"] = false; Order["updatedAt"] = now;
                DialogResult = true;
            }
            catch (Exception ex) { txtError.Text = "تعذّر حفظ طلب الصيانة: تحقّق من الحقول المطلوبة ثم حاول مرة أخرى."; Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("حفظ طلب صيانة", ex, txtError.Text); }
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
    }
}
