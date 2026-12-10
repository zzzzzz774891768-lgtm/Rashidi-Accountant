using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Models;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class ManualJournalWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly FirebaseSession _session;

        public ManualJournalWindow(AccountingWorkspaceService workspace, FirebaseSession session)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _session = session ?? throw new ArgumentNullException("session");
            InitializeComponent();
            var accounts = _workspace.ReadCollection("accounts")
                .Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")))
                .OrderBy(a => a["name"] == null ? "" : a["name"].ToString())
                .Select(a => new AccountChoice { Id = (string)a["id"], Name = (string)a["name"] + " • " + (string)a["category"] })
                .ToList();
            cmbDebit.ItemsSource = accounts;
            cmbCredit.ItemsSource = accounts;
            if (accounts.Count > 0) { cmbDebit.SelectedIndex = 0; cmbCredit.SelectedIndex = accounts.Count > 1 ? 1 : 0; }
            txtDate.Text = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var debit = cmbDebit.SelectedValue == null ? "" : cmbDebit.SelectedValue.ToString();
                var credit = cmbCredit.SelectedValue == null ? "" : cmbCredit.SelectedValue.ToString();
                if (String.IsNullOrWhiteSpace(debit) || String.IsNullOrWhiteSpace(credit)) throw new InvalidOperationException("اختر الحساب المدين والحساب الدائن.");
                if (debit == credit) throw new InvalidOperationException("يجب أن يكون الحساب المدين مختلفاً عن الحساب الدائن.");
                double amount;
                if (!Double.TryParse(txtAmount.Text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out amount) &&
                    !Double.TryParse(txtAmount.Text.Trim(), NumberStyles.Any, CultureInfo.CurrentCulture, out amount))
                    throw new InvalidOperationException("أدخل مبلغاً رقمياً صحيحاً.");
                if (amount <= 0 || Double.IsNaN(amount) || Double.IsInfinity(amount) || amount > 1000000000000d)
                    throw new InvalidOperationException("المبلغ يجب أن يكون أكبر من صفر وضمن الحد المسموح.");
                DateTime date;
                if (!DateTime.TryParseExact(txtDate.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                    throw new InvalidOperationException("التاريخ يجب أن يكون بصيغة YYYY-MM-DD.");
                var description = txtDescription.Text.Trim();
                if (description.Length == 0) throw new InvalidOperationException("بيان القيد مطلوب.");
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var suffix = Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
                var lines = new JArray
                {
                    new JObject { ["accountId"] = debit, ["debit"] = amount, ["credit"] = 0d, ["memo"] = description },
                    new JObject { ["accountId"] = credit, ["debit"] = 0d, ["credit"] = amount, ["memo"] = description }
                };
                if (!DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines))
                    throw new InvalidOperationException("القيد غير متوازن؛ تم إلغاء الحفظ.");
                var tx = new JObject
                {
                    ["id"] = "TX-MANUAL-" + now + "-" + suffix,
                    ["date"] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    ["timestamp"] = now,
                    ["type"] = "manual_journal",
                    ["typeLabel"] = "قيد مزدوج يدوي",
                    ["fromAccountId"] = debit,
                    ["toAccountId"] = credit,
                    ["partyId"] = JValue.CreateNull(),
                    ["counterAccountId"] = credit,
                    ["amount"] = MoneyMath.Round((decimal)amount),
                    ["description"] = description,
                    ["user"] = _session.Name ?? _session.Email ?? "",
                    ["createdByUid"] = _session.Uid ?? "",
                    ["docRef"] = "JRN-" + suffix,
                    ["invoiceId"] = JValue.CreateNull(),
                    ["dailyClosingId"] = JValue.CreateNull(),
                    ["djEntryId"] = JValue.CreateNull(),
                    ["lahuAlayhMode"] = JValue.CreateNull(),
                    ["supplierCashLahuAlayhV39"] = false,
                    ["syncStatus"] = "pending",
                    ["lines"] = lines,
                    ["isArchived"] = false,
                    ["isDeleted"] = false,
                    ["annualClosingId"] = JValue.CreateNull(),
                    ["closedFiscalYear"] = JValue.CreateNull(),
                    ["updatedAt"] = now
                };
                _workspace.SaveTransaction(tx);
                DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حفظ القيد", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }

        private sealed class AccountChoice
        {
            public string Id { get; set; }
            public string Name { get; set; }
        }
    }
}
