using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class AccountEditorWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        public JObject Account { get; private set; }
        public AccountEditorWindow(AccountingWorkspaceService workspace)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace"); InitializeComponent();
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var name = txtName.Text.Trim(); if (name.Length == 0) throw new InvalidOperationException("اسم الحساب مطلوب.");
                var category = (cmbCategory.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "customer";
                var opening = Parse(txtOpening.Text);
                if (Math.Abs(opening) > 0.000001) throw new InvalidOperationException("الرصيد الافتتاحي المباشر غير متاح في هذه الشاشة حتى لا يُسجل دون حساب مقابل. احفظ الحساب بصفر ثم أضف الرصيد كسند متوازن.");
                var all = _workspace.ReadCollection("accounts");
                if (all.Any(a => String.Equals((string)a["name"], name, StringComparison.OrdinalIgnoreCase) && !Flag(a, "isDeleted"))) throw new InvalidOperationException("يوجد حساب بالاسم نفسه.");
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var id = "ACC-WIN-" + Guid.NewGuid().ToString("N").Substring(0, 16).ToUpperInvariant();
                Account = new JObject {
                    ["id"] = id, ["code"] = id, ["name"] = name, ["category"] = category,
                    ["nature"] = category == "supplier" ? "credit" : "debit", ["phone"] = txtPhone.Text.Trim(),
                    ["whatsapp"] = txtWhatsapp.Text.Trim(), ["email"] = txtEmail.Text.Trim(), ["address"] = txtAddress.Text.Trim(),
                    ["accountNumber"] = "", ["creditLimitEnabled"] = false, ["creditLimit"] = 0, ["dueDays"] = 30,
                    ["openingBalance"] = 0, ["expType"] = category == "cashbox" || category == "bank" || category == "wallet" ? "cash" : "",
                    ["createdAt"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["active"] = true,
                    ["isArchived"] = false, ["isDeleted"] = false, ["notes"] = txtNotes.Text.Trim(), ["userEditedV38"] = false, ["updatedAt"] = now
                };
                _workspace.SaveAccount(Account);
                DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حفظ الحساب", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
        private static double Parse(string s) { double n; return Double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out n) || Double.TryParse(s, NumberStyles.Any, CultureInfo.CurrentCulture, out n) ? n : 0; }
        private static bool Flag(JObject o, string key) { return o[key] != null && (o[key].Type == JTokenType.Boolean ? o[key].Value<bool>() : o[key].ToString() == "true"); }
    }
}
