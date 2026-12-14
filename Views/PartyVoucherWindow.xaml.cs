using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class PartyVoucherWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly string _targetId;
        private readonly string _user;
        private readonly string _uid;
        private readonly JObject _existingTransaction;
        private readonly string _targetCategory;
        public PartyVoucherWindow(AccountingWorkspaceService workspace, JObject target, string user, string uid, JObject existingTransaction = null, string initialNotes = null)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            if (target == null) throw new ArgumentNullException("target");
            _targetId = (string)target["id"] ?? ""; _user = user ?? ""; _uid = uid ?? "";
            _existingTransaction = existingTransaction == null ? null : (JObject)existingTransaction.DeepClone();
            InitializeComponent();
            txtTarget.Text = (string)target["name"] + " • " + _targetId;
            var category = (string)target["category"] ?? "";
            _targetCategory = category;
            var accounts = workspace.ReadCollection("accounts").Where(a => !String.Equals((string)a["id"], _targetId, StringComparison.Ordinal) && !Flag(a, "isDeleted") && !Flag(a, "isArchived") && (a["active"] == null || Flag(a, "active"))).ToList();
            if (category == "bank" || category == "wallet")
            {
                var onlyCashboxes = accounts.Where(a => (string)a["category"] == "cashbox").ToList();
                // سند بنكي بلا صندوق نشط: نعرض كل الحسابات النشطة بدل قائمة فارغة لا يمكن الحفظ معها.
                accounts = onlyCashboxes.Count > 0 ? onlyCashboxes : accounts;
            }
            if (category == "cashbox") accounts = accounts.Where(a => new[] { "cashbox", "bank", "wallet", "capital" }.Contains((string)a["category"])).ToList();
            var counterChoices = accounts.Select(a => new CounterPick((string)a["id"], (string)a["name"], (string)a["category"])).ToList();
            cmbCounter.ItemsSource = counterChoices;
            var store = workspace.ReadStore();
            var preferredCashboxId = (string)store["defaultCashboxId"] ?? "ACC-CASH-MAIN";
            var preferredCounter = counterChoices.FirstOrDefault(x => String.Equals(x.Id, preferredCashboxId, StringComparison.Ordinal) && x.Category == "cashbox")
                ?? counterChoices.FirstOrDefault(x => String.Equals(x.Id, "ACC-CASH-MAIN", StringComparison.Ordinal) && x.Category == "cashbox")
                ?? counterChoices.FirstOrDefault(x => x.Category == "cashbox")
                ?? counterChoices.FirstOrDefault();
            if (preferredCounter != null) cmbCounter.SelectedItem = preferredCounter;
            if (counterChoices.Count == 0)
            {
                btnSave.IsEnabled = false;
                ShowStatus("لا يوجد حساب مقابل نشط. أضف صندوقاً أو حساباً نشطاً أولاً ثم أعد فتح السند.", true);
            }
            dpDate.SelectedDate = DateTime.Today;
            txtNotes.Text = initialNotes ?? String.Empty;
            if (category == "expense" || category == "daily_expense")
            {
                foreach (var item in cmbMode.Items.OfType<ComboBoxItem>())
                    item.IsSelected = String.Equals(Convert.ToString(item.Tag), "alayh", StringComparison.OrdinalIgnoreCase);
            }
            if (_existingTransaction != null)
            {
                var existingCounterId = (string)_existingTransaction["counterAccountId"] ?? String.Empty;
                var existingCounter = counterChoices.FirstOrDefault(x => String.Equals(x.Id, existingCounterId, StringComparison.Ordinal));
                if (existingCounter == null) throw new InvalidOperationException("لا يمكن تعديل السند لأن الحساب المقابل لم يعد نشطاً أو غير متاح.");
                cmbCounter.SelectedItem = existingCounter;
                txtAmount.Text = MoneyMath.D(_existingTransaction, "amount").ToString("0.##", CultureInfo.InvariantCulture);
                DateTime existingDate;
                if (DateTime.TryParse((string)_existingTransaction["date"], CultureInfo.InvariantCulture, DateTimeStyles.None, out existingDate))
                    dpDate.SelectedDate = existingDate;
                txtNotes.Text = (string)_existingTransaction["description"] ?? String.Empty;
                var mode = (string)_existingTransaction["lahuAlayhMode"] ?? "lahu";
                foreach (var item in cmbMode.Items.OfType<ComboBoxItem>())
                    item.IsSelected = String.Equals(Convert.ToString(item.Tag), mode, StringComparison.OrdinalIgnoreCase);
                txtWindowHeader.Text = "تعديل السند المالي";
                btnSave.Content = "حفظ التعديلات";
                Title = "تعديل سند قبض / صرف";
            }
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var amount = Parse(txtAmount.Text);
                var counter = cmbCounter.SelectedItem as CounterPick;
                var mode = (cmbMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "lahu";
                if (counter == null)
                {
                    ShowStatus("اختر الحساب المقابل أولاً. لا يوجد حساب مقابل نشط متاح الآن.", true);
                    return;
                }
                if (_targetCategory == "drawings" && MessageBox.Show("المسحوبات الشخصية تخصم من حقوق الملكية ولا تُسجّل كمصروف تشغيلي، ولا تخفض صافي ربح النشاط. هل تريد تسجيل هذه الحركة؟", "تنبيه محاسبي: مسحوبات شخصية", MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes) return;
                if (dpDate.SelectedDate == null) { ShowStatus("اختر تاريخ الحركة من التقويم أولاً.", true); return; }
                var tx = PartyTransactionEngine.Build(_workspace.ReadCollection("accounts"), _targetId, mode, amount, counter.Id,
                    dpDate.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), txtNotes.Text.Trim(), _user, _uid);
                if (_existingTransaction != null)
                {
                    if (_existingTransaction["id"] != null) tx["id"] = _existingTransaction["id"].DeepClone();
                    if (_existingTransaction["docRef"] != null) tx["docRef"] = _existingTransaction["docRef"].DeepClone();
                    if (_existingTransaction["user"] != null) tx["user"] = _existingTransaction["user"].DeepClone();
                    if (_existingTransaction["createdByUid"] != null) tx["createdByUid"] = _existingTransaction["createdByUid"].DeepClone();
                    if (_existingTransaction["createdAt"] != null) tx["createdAt"] = _existingTransaction["createdAt"].DeepClone();
                    tx["updatedBy"] = _user;
                    tx["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }
                _workspace.SaveTransaction(tx);
                MessageBox.Show(_existingTransaction == null
                    ? "تم ترحيل السند بقيد مزدوج متوازن إلى قاعدة البيانات المحلية وطابور المزامنة."
                    : "تم تعديل السند وإعادة ترحيله بقيد مزدوج متوازن.", "تم الحفظ", MessageBoxButton.OK, MessageBoxImage.Information);
                DialogResult = true;
            }
            catch (Exception ex)
            {
                ShowStatus("لم يُرحَّل السند. راجع المبلغ والحساب المقابل ثم أعد المحاولة. لم يتغيّر أي رصيد.", true);
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("ترحيل سند قبض/صرف", ex,
                    "لم يُرحَّل السند. راجع المبلغ والحساب المقابل ثم أعد المحاولة. لم يتغيّر أي رصيد.");
            }
        }
        /// <summary>رسالة عربية واضحة داخل النافذة بدل استثناء أو نص إنجليزي.</summary>
        private void ShowStatus(string message, bool isError)
        {
            if (txtStatus == null) return;
            var band = txtStatus.Parent as Border;
            if (band != null)
            {
                band.Visibility = Visibility.Visible;
                band.Background = isError
                    ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFC, 0xE9, 0xE8))
                    : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0xF5, 0xEE));
                band.BorderBrush = isError
                    ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF2, 0xC9, 0xC4))
                    : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC6, 0xE5, 0xD3));
            }
            txtStatus.Text = message;
            txtStatus.Foreground = new System.Windows.Media.SolidColorBrush(isError
                ? System.Windows.Media.Color.FromRgb(0xAE, 0x21, 0x18)
                : System.Windows.Media.Color.FromRgb(0x0B, 0x63, 0x44));
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; } }
        private static double Parse(string s) { double n; return MoneyMath.TryParseDoubleInput(s, out n) ? n : 0; }
        private static bool Flag(JObject o, string key) { return o[key] != null && (o[key].Type == JTokenType.Boolean ? o[key].Value<bool>() : o[key].ToString() == "true"); }
        public sealed class CounterPick { public string Id { get; private set; } public string Name { get; private set; } public string Category { get; private set; } public CounterPick(string id, string name, string category) { Id = id; Name = name; Category = category; } }
    }
}
