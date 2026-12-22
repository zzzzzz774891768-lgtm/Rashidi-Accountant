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

        /// <summary>تاريخ مخزَّن → تقويم (أداة موحّدة في DatePickerHelper).</summary>
        private static DateTime? ParseStoredDate(string storedValue)
        {
            return Rashidi.Accountant.Windows.Services.DatePickerHelper.Parse(storedValue);
        }

        /// <summary>التاريخ المختار → نص yyyy-MM-dd للتخزين.</summary>
        private string SelectedDateText()
        {
            return Rashidi.Accountant.Windows.Services.DatePickerHelper.ToStoredText(dpDate);
        }
        private readonly AccountingWorkspaceService _workspace;
        private readonly FirebaseSession _session;
        private readonly JObject _existing;
        private bool _closed;

        public ManualJournalWindow(AccountingWorkspaceService workspace, FirebaseSession session, JObject existing = null)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _session = session ?? throw new ArgumentNullException("session");
            _existing = existing == null ? null : (JObject)existing.DeepClone();
            InitializeComponent();
            Closing += (sender, args) => { if (_saving) args.Cancel = true; };
            Closed += (sender, args) => { _closed = true; };
            dpDate.SelectedDate = DateTime.Today;
            btnSave.IsEnabled = false;
            Loaded += async (sender, args) =>
            {
                try
                {
                    var accounts = await System.Threading.Tasks.Task.Run(() => _workspace.ReadCollection("accounts")
                        .Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")))
                        .OrderBy(a => a["name"] == null ? "" : a["name"].ToString())
                        .Select(a => new AccountChoice { Id = (string)a["id"], Name = (string)a["name"] + " • " + (string)a["category"] }).ToList());
                    if (_closed || !IsLoaded) return;
                    cmbDebit.ItemsSource = accounts; cmbCredit.ItemsSource = accounts;
                    if (accounts.Count > 0) { cmbDebit.SelectedIndex = 0; cmbCredit.SelectedIndex = accounts.Count > 1 ? 1 : 0; }
                    if (accounts.Count < 2) MessageBox.Show("يلزم وجود حسابين نشطين مختلفين على الأقل لإنشاء قيد مزدوج.", "الحسابات", MessageBoxButton.OK, MessageBoxImage.Information);
                    if (_existing != null) LoadExisting();
                    btnSave.IsEnabled = accounts.Count > 1;
                }
                catch (Exception ex) { if (btnSave != null) btnSave.IsEnabled = false; Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تحميل حسابات القيد", ex, "تعذر تحميل الحسابات. لم يتم حفظ أي قيد."); }
            };
        }

        private void LoadExisting()
        {
            if (!String.Equals((string)_existing["type"], "manual_journal", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("يمكن تعديل القيود اليدوية البسيطة فقط من كشف الحساب.");
            var lines = (_existing["lines"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            if (lines.Count != 2) throw new InvalidOperationException("هذا القيد مركب أو متعدد الأطراف؛ لا يمكن تحريره في محرر القيد البسيط.");
            var debitLine = lines.FirstOrDefault(x => MoneyMath.D(x, "debit") > 0.005d);
            var creditLine = lines.FirstOrDefault(x => MoneyMath.D(x, "credit") > 0.005d);
            if (debitLine == null || creditLine == null) throw new InvalidOperationException("تركيب القيد غير صالح للتحرير.");
            cmbDebit.SelectedValue = (string)debitLine["accountId"];
            cmbCredit.SelectedValue = (string)creditLine["accountId"];
            txtAmount.Text = MoneyMath.D(debitLine, "debit").ToString("0.##", CultureInfo.InvariantCulture);
            dpDate.SelectedDate = ParseStoredDate((string)_existing["date"]) ?? DateTime.Today;
            txtDescription.Text = (string)_existing["description"] ?? String.Empty;
            txtJournalHeader.Text = "تعديل القيد اليدوي";
            Title = "تعديل قيد مزدوج";
        }

        private bool _saving;
        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_saving || _closed || !IsLoaded) return;
            if (!btnSave.IsEnabled) return;
            _saving = true;
            btnSave.IsEnabled = false;
            try
            {
                var debit = cmbDebit.SelectedValue == null ? "" : cmbDebit.SelectedValue.ToString();
                var credit = cmbCredit.SelectedValue == null ? "" : cmbCredit.SelectedValue.ToString();
                if (String.IsNullOrWhiteSpace(debit) || String.IsNullOrWhiteSpace(credit)) throw new InvalidOperationException("اختر الحساب الأول والحساب المقابل.");
                if (debit == credit) throw new InvalidOperationException("يجب أن يكون الحساب الأول مختلفاً عن الحساب المقابل.");
                double amount;
                if (!MoneyMath.TryParseDoubleInput(txtAmount.Text, out amount))
                    throw new InvalidOperationException("أدخل مبلغاً رقمياً صحيحاً.");
                if (amount <= 0 || Double.IsNaN(amount) || Double.IsInfinity(amount) || amount > 1000000000000d)
                    throw new InvalidOperationException("المبلغ يجب أن يكون أكبر من صفر وضمن الحد المسموح.");
                DateTime date;
                if (dpDate.SelectedDate == null) throw new InvalidOperationException("اختر تاريخ القيد من التقويم أولاً.");
                date = dpDate.SelectedDate.Value;
                var description = txtDescription.Text.Trim();
                if (description.Length == 0) throw new InvalidOperationException("بيان القيد مطلوب.");
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var suffix = Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
                var roundedAmount = (double)MoneyMath.Round(amount);
                var lines = new JArray
                {
                    new JObject { ["accountId"] = debit, ["debit"] = roundedAmount, ["credit"] = 0d, ["memo"] = description },
                    new JObject { ["accountId"] = credit, ["debit"] = 0d, ["credit"] = roundedAmount, ["memo"] = description }
                };
                if (!DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines))
                    throw new InvalidOperationException("القيد غير متوازن؛ تم إلغاء الحفظ.");
                var tx = _existing == null ? new JObject() : (JObject)_existing.DeepClone();
                if (_existing == null)
                {
                    tx["id"] = "TX-MANUAL-" + now + "-" + suffix;
                    tx["type"] = "manual_journal";
                    tx["typeLabel"] = "قيد مزدوج يدوي";
                    tx["user"] = _session.Name ?? _session.Email ?? "";
                    tx["createdByUid"] = _session.Uid ?? "";
                    tx["docRef"] = "JRN-" + suffix;
                    tx["invoiceId"] = JValue.CreateNull();
                    tx["dailyClosingId"] = JValue.CreateNull();
                    tx["djEntryId"] = JValue.CreateNull();
                    tx["isArchived"] = false;
                    tx["isDeleted"] = false;
                    tx["annualClosingId"] = JValue.CreateNull();
                    tx["closedFiscalYear"] = JValue.CreateNull();
                }
                tx["date"] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                tx["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                tx["timestamp"] = now;
                tx["fromAccountId"] = debit;
                tx["toAccountId"] = credit;
                tx["partyId"] = JValue.CreateNull();
                tx["counterAccountId"] = credit;
                tx["amount"] = roundedAmount;
                tx["description"] = description;
                tx["lahuAlayhMode"] = JValue.CreateNull();
                tx["supplierCashLahuAlayhV39"] = false;
                tx["syncStatus"] = "pending";
                tx["lines"] = lines;
                tx["updatedAt"] = now;
                await _workspace.SaveTransactionAsync(tx);
                if (_closed || !IsLoaded) return;
                _saving = false;
                if (!_closed && IsLoaded && System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = true;
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ القيد", ex, "تعذر حفظ القيد. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            finally { _saving = false; if (btnSave != null) btnSave.IsEnabled = true; }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) { if (_saving) return; DialogResult = false; }

        private sealed class AccountChoice
        {
            public string Id { get; set; }
            public string Name { get; set; }
        }
    }
}
