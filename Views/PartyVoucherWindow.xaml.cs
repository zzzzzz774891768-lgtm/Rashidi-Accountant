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
        public PartyVoucherWindow(AccountingWorkspaceService workspace, JObject target, string user, string uid)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            if (target == null) throw new ArgumentNullException("target");
            _targetId = (string)target["id"] ?? ""; _user = user ?? ""; _uid = uid ?? "";
            InitializeComponent();
            txtTarget.Text = (string)target["name"] + " • " + _targetId;
            var category = (string)target["category"] ?? "";
            var accounts = workspace.ReadCollection("accounts").Where(a => !String.Equals((string)a["id"], _targetId, StringComparison.Ordinal) && !Flag(a, "isDeleted") && !Flag(a, "isArchived") && (a["active"] == null || Flag(a, "active"))).ToList();
            if (category == "bank" || category == "wallet") accounts = accounts.Where(a => (string)a["category"] == "cashbox").ToList();
            if (category == "cashbox") accounts = accounts.Where(a => new[] { "cashbox", "bank", "wallet", "capital" }.Contains((string)a["category"])).ToList();
            cmbCounter.ItemsSource = accounts.Select(a => new CounterPick((string)a["id"], (string)a["name"], (string)a["category"])).ToList();
            cmbCounter.SelectedIndex = 0;
            txtDate.Text = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var amount = Parse(txtAmount.Text);
                var counter = cmbCounter.SelectedItem as CounterPick;
                var mode = (cmbMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "lahu";
                if (counter == null) throw new InvalidOperationException("اختر الحساب المقابل.");
                var tx = PartyTransactionEngine.Build(_workspace.ReadCollection("accounts"), _targetId, mode, amount, counter.Id, txtDate.Text.Trim(), txtNotes.Text.Trim(), _user, _uid);
                _workspace.SaveTransaction(tx);
                MessageBox.Show("تم ترحيل السند بقيد مزدوج متوازن إلى قاعدة البيانات المحلية وطابور Firebase.", "تم الترحيل", MessageBoxButton.OK, MessageBoxImage.Information);
                DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر ترحيل السند", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; } }
        private static double Parse(string s) { double n; return Double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out n) || Double.TryParse(s, NumberStyles.Any, CultureInfo.CurrentCulture, out n) ? n : 0; }
        private static bool Flag(JObject o, string key) { return o[key] != null && (o[key].Type == JTokenType.Boolean ? o[key].Value<bool>() : o[key].ToString() == "true"); }
        public sealed class CounterPick { public string Id { get; private set; } public string Name { get; private set; } public string Category { get; private set; } public CounterPick(string id, string name, string category) { Id = id; Name = name; Category = category; } }
    }
}
