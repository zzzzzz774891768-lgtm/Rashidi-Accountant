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
            if (category == "bank" || category == "wallet") accounts = accounts.Where(a => (string)a["category"] == "cashbox").ToList();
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
            txtDate.Text = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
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
                txtDate.Text = (string)_existingTransaction["date"] ?? txtDate.Text;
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
                if (counter == null) throw new InvalidOperationException("اختر الحساب المقابل.");
                if (_targetCategory == "drawings" && MessageBox.Show("المسحوبات الشخصية تخصم من حقوق الملكية ولا تُسجّل كمصروف تشغيلي، ولا تخفض صافي ربح النشاط. هل تريد تسجيل هذه الحركة؟", "تنبيه محاسبي: مسحوبات شخصية", MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes) return;
                var tx = PartyTransactionEngine.Build(_workspace.ReadCollection("accounts"), _targetId, mode, amount, counter.Id, txtDate.Text.Trim(), txtNotes.Text.Trim(), _user, _uid);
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
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر ترحيل السند", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; } }
        private static double Parse(string s) { double n; return MoneyMath.TryParseDoubleInput(s, out n) ? n : 0; }
        private static bool Flag(JObject o, string key) { return o[key] != null && (o[key].Type == JTokenType.Boolean ? o[key].Value<bool>() : o[key].ToString() == "true"); }
        public sealed class CounterPick { public string Id { get; private set; } public string Name { get; private set; } public string Category { get; private set; } public CounterPick(string id, string name, string category) { Id = id; Name = name; Category = category; } }
    }
}
