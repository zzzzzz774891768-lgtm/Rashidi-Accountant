using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class AccountEditorWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly JObject _existing;
        public JObject Account { get; private set; }

        public AccountEditorWindow(AccountingWorkspaceService workspace, JObject existing = null)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _existing = existing == null ? null : (JObject)existing.DeepClone();
            InitializeComponent();
            if (_existing != null) LoadExisting();
        }

        private void LoadExisting()
        {
            Title = "تعديل حساب";
            txtHeader.Text = "تعديل بيانات الحساب";
            txtName.Text = S(_existing, "name");
            txtCode.Text = S(_existing, "code");
            txtPhone.Text = S(_existing, "phone");
            txtCreditLimit.Text = MoneyMath.D(_existing, "creditLimit").ToString("0.##", CultureInfo.InvariantCulture);
            txtDueDays.Text = MoneyMath.D(_existing, "dueDays").ToString("0", CultureInfo.InvariantCulture);
            txtExpenseType.Text = S(_existing, "expType");
            txtNotes.Text = S(_existing, "notes");
            txtOpening.Text = "0";
            txtOpening.IsEnabled = false;
            txtOpening.ToolTip = "الرصيد الافتتاحي التاريخي محمي؛ استخدم قيداً مزدوجاً لتسويته.";
            foreach (var item in cmbCategory.Items.OfType<ComboBoxItem>())
                item.IsSelected = String.Equals(item.Tag == null ? "" : item.Tag.ToString(), S(_existing, "category"), StringComparison.OrdinalIgnoreCase);
            cmbCategory.IsEnabled = false;
            txtOpeningHint.Text = "الرصيد الافتتاحي التاريخي محفوظ ولا يمكن تغييره من محرر البيانات. استخدم القيد المزدوج لتعديله.";
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var name = txtName.Text.Trim();
                if (name.Length == 0) throw new InvalidOperationException("اسم الحساب مطلوب.");
                var category = _existing == null
                    ? ((cmbCategory.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "customer")
                    : S(_existing, "category");
                var opening = _existing == null ? Parse(txtOpening.Text) : 0d;
                var creditLimit = Parse(txtCreditLimit.Text);
                int dueDays;
                if (!Int32.TryParse(txtDueDays.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out dueDays) || dueDays < 0 || dueDays > 3650)
                    throw new InvalidOperationException("مدة الاستحقاق يجب أن تكون بين صفر و3650 يوماً.");
                if (creditLimit < 0 || opening > 1000000000000d || opening < -1000000000000d)
                    throw new InvalidOperationException("تحقق من سقف الدين والرصيد الافتتاحي.");
                var all = _workspace.ReadCollection("accounts");
                var currentId = _existing == null ? "" : S(_existing, "id");
                if (all.Any(a => S(a, "id") != currentId && String.Equals(S(a, "name"), name, StringComparison.OrdinalIgnoreCase) && !Flag(a, "isDeleted")))
                    throw new InvalidOperationException("يوجد حساب بالاسم نفسه.");
                var code = txtCode.Text.Trim();
                if (String.IsNullOrWhiteSpace(code)) code = _existing == null ? "ACC-WIN-" + Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant() : currentId;
                if (all.Any(a => S(a, "id") != currentId && String.Equals(S(a, "code"), code, StringComparison.OrdinalIgnoreCase) && !Flag(a, "isDeleted")))
                    throw new InvalidOperationException("الكود المحاسبي مستخدم بالفعل.");
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Account = _existing == null ? new JObject() : (JObject)_existing.DeepClone();
                if (_existing == null)
                {
                    Account["id"] = "ACC-WIN-" + Guid.NewGuid().ToString("N").Substring(0, 16).ToUpperInvariant();
                    Account["createdAt"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    Account["openingBalance"] = 0d;
                    Account["active"] = true; Account["isArchived"] = false; Account["isDeleted"] = false;
                    Account["userEditedV38"] = false;
                }
                Account["code"] = code;
                Account["name"] = name;
                Account["category"] = category;
                Account["nature"] = category == "supplier" || category == "capital" || category == "revenue" ? "credit" : "debit";
                Account["phone"] = txtPhone.Text.Trim();
                Account["whatsapp"] = txtPhone.Text.Trim();
                Account["creditLimitEnabled"] = creditLimit > 0;
                Account["creditLimit"] = creditLimit;
                Account["dueDays"] = dueDays;
                Account["expType"] = txtExpenseType.Text.Trim();
                Account["notes"] = txtNotes.Text.Trim();
                Account["updatedAt"] = now;

                if (_existing != null)
                {
                    _workspace.SaveAccount(Account);
                }
                else
                {
                    JObject openingTransaction = null;
                    if (Math.Abs(opening) > 0.000001d)
                    {
                        var contra = all.FirstOrDefault(a => S(a, "id") == "ACC-CAP-RETAINED" && !Flag(a, "isDeleted") && !Flag(a, "isArchived"));
                        if (contra == null) throw new InvalidOperationException("حساب الأرباح المحتجزة ACC-CAP-RETAINED غير موجود. أعد تهيئة دليل الحسابات قبل تسجيل رصيد افتتاحي.");
                        var accountsForPosting = all.Where(a => !Flag(a, "isDeleted")).ToList();
                        accountsForPosting.Add(Account);
                        var naturalMode = category == "expense" || category == "daily_expense" ? "alayh" : "lahu";
                        if (opening < 0) naturalMode = naturalMode == "lahu" ? "alayh" : "lahu";
                        if (category == "cashbox" || category == "bank" || category == "wallet")
                        {
                            var cashLines = opening > 0
                                ? new JArray
                                {
                                    new JObject { ["accountId"] = S(Account, "id"), ["debit"] = Math.Abs(opening), ["credit"] = 0d, ["memo"] = "رصيد افتتاحي نقدي" },
                                    new JObject { ["accountId"] = "ACC-CAP-RETAINED", ["debit"] = 0d, ["credit"] = Math.Abs(opening), ["memo"] = "مقابل الرصيد الافتتاحي" }
                                }
                                : new JArray
                                {
                                    new JObject { ["accountId"] = "ACC-CAP-RETAINED", ["debit"] = Math.Abs(opening), ["credit"] = 0d, ["memo"] = "مقابل الرصيد الافتتاحي" },
                                    new JObject { ["accountId"] = S(Account, "id"), ["debit"] = 0d, ["credit"] = Math.Abs(opening), ["memo"] = "رصيد افتتاحي دائن" }
                                };
                            openingTransaction = BuildOpeningTransaction(cashLines, S(Account, "id"), "ACC-CAP-RETAINED", Math.Abs(opening), naturalMode, name);
                        }
                        else
                        {
                            openingTransaction = PartyTransactionEngine.Build(accountsForPosting, S(Account, "id"), naturalMode, Math.Abs(opening), "ACC-CAP-RETAINED",
                                DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "رصيد افتتاحي للحساب " + name,
                                "Windows", "", true);
                        }
                    }
                    _workspace.SaveAccountWithOpeningTransaction(Account, openingTransaction);
                }
                DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حفظ الحساب", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        private static JObject BuildOpeningTransaction(JArray lines, string targetId, string contraId, double amount, string mode, string accountName)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var suffix = Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
            return new JObject
            {
                ["id"] = "TX-OPENING-" + now + "-" + suffix,
                ["date"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                ["timestamp"] = now,
                ["type"] = "opening", ["typeLabel"] = "رصيد افتتاحي للصندوق",
                ["fromAccountId"] = mode == "lahu" ? contraId : targetId,
                ["toAccountId"] = mode == "lahu" ? targetId : contraId, ["partyId"] = targetId,
                ["counterAccountId"] = contraId, ["amount"] = MoneyMath.Round((decimal)amount),
                ["description"] = "رصيد افتتاحي للحساب " + accountName,
                ["user"] = "Windows", ["createdByUid"] = "", ["docRef"] = "OPEN-" + suffix,
                ["invoiceId"] = JValue.CreateNull(), ["dailyClosingId"] = JValue.CreateNull(), ["djEntryId"] = JValue.CreateNull(),
                ["lahuAlayhMode"] = mode, ["supplierCashLahuAlayhV39"] = false,
                ["syncStatus"] = "pending", ["lines"] = lines,
                ["isArchived"] = false, ["isDeleted"] = false,
                ["annualClosingId"] = JValue.CreateNull(), ["closedFiscalYear"] = JValue.CreateNull(), ["updatedAt"] = now
            };
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
        private static double Parse(string s)
        {
            double n;
            if (Double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out n) || Double.TryParse(s, NumberStyles.Any, CultureInfo.CurrentCulture, out n))
                return Double.IsNaN(n) || Double.IsInfinity(n) ? 0d : n;
            if (String.IsNullOrWhiteSpace(s)) return 0d;
            throw new InvalidOperationException("أدخل مبلغاً رقمياً صحيحاً.");
        }
        private static string S(JObject o, string key) { return o == null || o[key] == null || o[key].Type == JTokenType.Null ? "" : o[key].ToString(); }
        private static bool Flag(JObject o, string key) { return o[key] != null && (o[key].Type == JTokenType.Boolean ? o[key].Value<bool>() : o[key].ToString() == "true"); }
    }
}
