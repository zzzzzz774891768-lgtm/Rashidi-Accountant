using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;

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

        private void LoadExisting()
        {
            txtNumber.Text = (string)_existing["number"] ?? "";
            txtCustomer.Text = (string)_existing["custName"] ?? "";
            txtPhone.Text = (string)_existing["custPhone"] ?? "";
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
        private static double MoneyValue(JToken token) { double value; return Double.TryParse(token == null ? "0" : token.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out value) ? value : 0d; }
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
                MoneyMath.TryParseDoubleInput(txtQty.Text, out qty))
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
                while (current != null && !(current is Button)) current = System.Windows.Media.VisualTreeHelper.GetParent(current);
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
                if (!MoneyMath.TryParseDoubleInput(txtPrice.Text, out price) || price < 0) throw new InvalidOperationException("أدخل سعراً صحيحاً غير سالب.");
                if (!MoneyMath.TryParseIntInput(txtQty.Text, out qty) || qty < 1) throw new InvalidOperationException("الكمية يجب أن تكون واحداً أو أكثر.");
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
                Order["custPhone"] = txtPhone.Text.Trim(); Order["category"] = SelectedCategory(); Order["title"] = txtTitle.Text.Trim();
                Order["price"] = price; Order["qty"] = qty; Order["total"] = Math.Round(price * qty, 2, MidpointRounding.AwayFromZero);
                Order["lockType"] = lockType; Order["lockPattern"] = lockType == "pattern" ? new JArray(_pattern) : new JArray();
                Order["lockPin"] = lockType == "pin" ? txtPin.Password : String.Empty; Order["status"] = status;
                if (status == "delivered" && String.IsNullOrWhiteSpace((string)Order["deliveredDate"])) Order["deliveredDate"] = date;
                Order["notes"] = txtNotes.Text.Trim(); Order["isArchived"] = false; Order["isDeleted"] = false; Order["updatedAt"] = now;
                DialogResult = true;
            }
            catch (Exception ex) { txtError.Text = "تعذّر حفظ البيانات: تحقّق من الحقول المطلوبة ثم حاول مرة أخرى."; Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("حفظ بيانات", ex, txtError.Text); }
        }
        /// <summary>
        /// فحص وصلة USB: يقرأ أجهزة المنافذ التسلسلية المتصلة ويعرض نتيجتها بالعربية.
        /// ⚠ لا يقفل الجهاز ولا يفكّه ولا يمحو بياناته: مجرّد تشخيص للوصلة قبل تسجيل الطلب.
        /// </summary>
        private void CheckPcLink_Click(object sender, RoutedEventArgs e)
        {
            if (btnCheckPcLink != null) btnCheckPcLink.IsEnabled = false;
            try
            {
                var ports = new List<string>();
                try
                {
                    // SerialPort موجود داخل System.dll في .NET Framework (لا حزمة System.IO.Ports هنا)،
                    // وقد يُرفض على أجهزة بلا منافذ؛ نكمل بفحص أجهزة USB.
                    foreach (var name in System.IO.Ports.SerialPort.GetPortNames())
                        if (!String.IsNullOrWhiteSpace(name) && !ports.Contains(name)) ports.Add(name);
                }
                catch { /* لا منافذ تسلسلية على هذا الجهاز */ }
                ports = ports.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();
                var usbDevices = new List<string>();
                try
                {
                    using (var searcher = new System.Management.ManagementObjectSearcher(
                        "SELECT Name, Status FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'USB%' AND (Name LIKE '%USB%' OR Name LIKE '%Android%' OR Name LIKE '%Phone%' OR Name LIKE '%MTP%')"))
                    {
                        // ManagementObjectCollection ليست عامة: يجب التحويل الصريح وإلا لا يوجد فهرس للأسماء.
                        foreach (System.Management.ManagementObject device in searcher.Get())
                        {
                            var name = Convert.ToString(device["Name"], CultureInfo.InvariantCulture);
                            if (!String.IsNullOrWhiteSpace(name)) usbDevices.Add(name.Trim());
                        }
                    }
                }
                catch { /* استعلام الجهاز قد يُمنع بالصلاحيات؛ المنافذ التسلسلية تكفي للنتيجة. */ }

                if (ports.Count == 0 && usbDevices.Count == 0)
                {
                    txtPcLinkStatus.Text = "لا يوجد جهاز متصل حالياً. تأكد من الكابل، ومن اختيار وضع «نقل الملفات» أو «USB» في الهاتف، ثم أعد الفحص.";
                    txtPcLinkStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xAE, 0x21, 0x18));
                }
                else
                {
                    var summary = new StringBuilder();
                    if (ports.Count > 0) summary.Append("منافذ متاحة: " + String.Join("، ", ports.Take(4)));
                    if (usbDevices.Count > 0)
                    {
                        if (summary.Length > 0) summary.Append("  •  ");
                        summary.Append("أجهزة USB: " + String.Join("، ", usbDevices.Take(3)));
                    }
                    txtPcLinkStatus.Text = "الوصلة تعمل ✓  " + summary;
                    txtPcLinkStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x0B, 0x63, 0x44));
                }
            }
            catch (Exception ex)
            {
                txtPcLinkStatus.Text = "تعذّر إتمام فحص الوصلة.";
                txtPcLinkStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xAE, 0x21, 0x18));
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("فحص وصلة USB", ex, txtPcLinkStatus.Text);
            }
            finally { if (btnCheckPcLink != null) btnCheckPcLink.IsEnabled = true; }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
    }
}
