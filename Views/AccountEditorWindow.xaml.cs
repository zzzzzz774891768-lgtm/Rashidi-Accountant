using System;
using System.Globalization;
using System.Collections.Generic;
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
        private JObject _storeSnapshot = new JObject();
        private List<JObject> _accountsCache = new List<JObject>();
        private bool _saveRunning;
        private bool _closed;
        public JObject Account { get; private set; }

        public AccountEditorWindow(AccountingWorkspaceService workspace, JObject existing = null, string initialCategory = null)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _existing = existing == null ? null : (JObject)existing.DeepClone();
            InitializeComponent();
            Closing += (sender, args) => { if (_saveRunning) args.Cancel = true; };
            Closed += (sender, args) => { _closed = true; };
            _storeSnapshot = _workspace.ReadStore();
            var customCategories = _storeSnapshot["customAccountCategories"] as JArray ?? new JArray();
            foreach (var categoryNode in customCategories.OfType<JObject>().Where(x => !Flag(x, "isArchived") && !Flag(x, "isDeleted")))
            {
                var categoryId = S(categoryNode, "id");
                if (String.IsNullOrWhiteSpace(categoryId)) continue;
                cmbCategory.Items.Add(new ComboBoxItem { Content = (S(categoryNode, "emoji").Length > 0 ? App.SafeGlyph(S(categoryNode, "emoji")) + " " : "★ ") + S(categoryNode, "name"), Tag = categoryId });
            }
            if (btnSave != null) btnSave.IsEnabled = false;
            Loaded += async (sender, args) =>
            {
                try
                {
                    var loadedAccounts = await System.Threading.Tasks.Task.Run(() => _workspace.ReadCollection("accounts").ToList());
                    if (_closed || !IsLoaded) return;
                    _accountsCache = loadedAccounts;
                    PopulateCounterAccounts();
                    if (btnSave != null) btnSave.IsEnabled = true;
                }
                catch (Exception ex) { if (IsLoaded && btnSave != null) btnSave.IsEnabled = _existing != null; Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تحميل الحسابات المقابلة", ex, "تعذر تحميل الحسابات. يمكنك إغلاق النافذة وإعادة فتحها بعد التحقق من قاعدة البيانات."); }
            };
            if (_existing != null) LoadExisting();
            else
            {
                if (!String.IsNullOrWhiteSpace(initialCategory))
                    foreach (var item in cmbCategory.Items.OfType<ComboBoxItem>()) if (String.Equals(Convert.ToString(item.Tag), initialCategory, StringComparison.Ordinal)) { item.IsSelected = true; break; }
                if (cmbCategory.SelectedItem == null && cmbCategory.Items.Count > 0) cmbCategory.SelectedIndex = 0;
                cmbCategory.SelectionChanged += Category_SelectionChanged;
                PopulateCounterAccounts();
            }
        }

        private void LoadExisting()
        {
            Title = "تعديل حساب";
            txtHeader.Text = "تعديل بيانات الحساب";
            txtName.Text = S(_existing, "name");
            txtCode.Text = S(_existing, "code");
            txtPhone.Text = S(_existing, "phone");
            txtEmail.Text = S(_existing, "email");
            txtAddress.Text = S(_existing, "address");
            txtAccountNumber.Text = S(_existing, "accountNumber");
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
            cmbOpeningMode.IsEnabled = false;
            cmbOpeningCounter.IsEnabled = false;
            txtAccountNumber.IsEnabled = true;
            PopulateCounterAccounts();
        }

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_saveRunning) return;
            _saveRunning = true;
            var saveButton = sender as System.Windows.Controls.Button;
            if (saveButton != null) saveButton.IsEnabled = false;
            try
            {
                var validationSnapshot = await System.Threading.Tasks.Task.Run(() => new { Accounts = _workspace.ReadCollection("accounts"), Store = _workspace.ReadStore() });
                if (_closed || !IsLoaded) return;
                var name = txtName.Text.Trim();
                if (name.Length == 0) throw new InvalidOperationException("اسم الحساب مطلوب.");
                var category = _existing == null
                    ? ((cmbCategory.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "customer")
                    : S(_existing, "category");
                var opening = _existing == null ? Parse(txtOpening.Text) : 0d;
                var creditLimit = Parse(txtCreditLimit.Text);
                int dueDays;
                if (!MoneyMath.TryParseIntInput(txtDueDays.Text, out dueDays) || dueDays < 0 || dueDays > 3650)
                    throw new InvalidOperationException("مدة الاستحقاق يجب أن تكون بين صفر و3650 يوماً.");
                if (creditLimit < 0 || creditLimit > 1000000000000d || opening < 0 || opening > 1000000000000d)
                    throw new InvalidOperationException("سقف الدين والرصيد الافتتاحي يجب ألا يكونا سالبين، وتحقق من الحد الأعلى.");
                var all = validationSnapshot.Accounts;
                var currentId = _existing == null ? "" : S(_existing, "id");
                if (all.Any(a => S(a, "id") != currentId && String.Equals(S(a, "name"), name, StringComparison.OrdinalIgnoreCase) && !Flag(a, "isDeleted")))
                    throw new InvalidOperationException("يوجد حساب بالاسم نفسه.");
                var code = txtCode.Text.Trim();
                if (String.IsNullOrWhiteSpace(code)) code = _existing == null ? GenerateSequentialCode(category, all) : S(_existing, "code");
                if (all.Any(a => S(a, "id") != currentId && String.Equals(S(a, "code"), code, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("الكود المحاسبي مستخدم بالفعل، حتى لو كان الحساب مؤرشفاً أو محذوفاً منطقياً.");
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
                var customCategory = (validationSnapshot.Store["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>().FirstOrDefault(x => S(x, "id") == category && !Flag(x, "isArchived"));
                // Editing descriptive fields must never silently change an existing ledger's normal balance.
                // For new built-in accounts, use the chart's natural debit/credit side.
                var defaultNature = (category == "supplier" || category == "suppliers" || category == "capital" || category == "revenue" || category == "liability") ? "credit" : "debit";
                if (_existing != null) Account["nature"] = String.IsNullOrWhiteSpace(S(_existing, "nature")) ? defaultNature : S(_existing, "nature");
                else
                {
                    var customNature = customCategory == null ? "" : S(customCategory, "nature");
                    Account["nature"] = String.IsNullOrWhiteSpace(customNature) ? defaultNature : customNature;
                }
                Account["phone"] = txtPhone.Text.Trim();
                Account["whatsapp"] = txtPhone.Text.Trim();
                Account["email"] = txtEmail.Text.Trim();
                Account["address"] = txtAddress.Text.Trim();
                var accountNumber = txtAccountNumber.Text.Trim();
                Account["accountNumber"] = String.IsNullOrWhiteSpace(accountNumber) ? code : accountNumber;
                Account["creditLimitEnabled"] = creditLimit > 0;
                Account["creditLimit"] = creditLimit;
                Account["dueDays"] = dueDays;
                Account["expType"] = txtExpenseType.Text.Trim();
                Account["notes"] = txtNotes.Text.Trim();
                Account["updatedAt"] = now;

                if (_existing != null)
                {
                    await _workspace.SaveAccountAsync(Account);
                    if (_closed || !IsLoaded) return;
                }
                else
                {
                    JObject openingTransaction = null;
                    if (opening > 0.000001d)
                    {
                        var accountsForPosting = all.Where(a => !Flag(a, "isDeleted") && !Flag(a, "isArchived") && (a["active"] == null || Flag(a, "active"))).ToList();
                        accountsForPosting.Add(Account);
                        var modeItem = cmbOpeningMode.SelectedItem as ComboBoxItem;
                        var openingMode = modeItem == null || modeItem.Tag == null ? "alayh" : modeItem.Tag.ToString();
                        var counterItem = cmbOpeningCounter.SelectedItem as ComboBoxItem;
                        var counterId = counterItem == null || counterItem.Tag == null ? "" : counterItem.Tag.ToString();
                        if (String.IsNullOrWhiteSpace(counterId)) throw new InvalidOperationException("اختر الحساب المقابل للرصيد الافتتاحي.");
                        if (category == "cashbox" || category == "bank" || category == "wallet") openingMode = "lahu";
                        openingTransaction = PartyTransactionEngine.Build(accountsForPosting, S(Account, "id"), openingMode, opening,
                            counterId, DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "رصيد افتتاحي للحساب " + name,
                            "Windows", "", true);
                    }
                    await _workspace.SaveAccountWithOpeningTransactionAsync(Account, openingTransaction);
                    if (_closed || !IsLoaded) return;
                }
                _saveRunning = false;
                if (!_closed && IsLoaded && System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = true;
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ الحساب", ex, "تعذر حفظ الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            finally { _saveRunning = false; if (saveButton != null) saveButton.IsEnabled = true; }
        }

        private void Category_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_existing != null || cmbCategory == null || !IsLoaded) return;
            PopulateCounterAccounts();
        }

        private void OpeningMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateOpeningModeOptions();
        }

        private void UpdateOpeningModeOptions()
        {
            if (txtOpeningHint == null) return;
            var category = SelectedCategory();
            if (category == "cashbox" || category == "bank" || category == "wallet")
            {
                foreach (var item in cmbOpeningMode.Items.OfType<ComboBoxItem>()) item.IsSelected = String.Equals(Convert.ToString(item.Tag), "lahu", StringComparison.Ordinal);
                cmbOpeningMode.IsEnabled = false;
                txtOpeningHint.Text = "يُسجّل الرصيد النقدي في خانة (له)، ويقابله قيد افتتاحي متوازن في حساب الأرباح المحتجزة والأرصدة الافتتاحية (3104).";
            }
            else
            {
                cmbOpeningMode.IsEnabled = _existing == null;
                txtOpeningHint.Text = "اختر هل الرصيد الافتتاحي له أم عليه. الطرف المقابل ثابت على الأرباح المحتجزة والأرصدة الافتتاحية (3104)، ويُحفظ الطرفان بقيد مزدوج متوازن.";
            }
        }

        private void PopulateCounterAccounts()
        {
            if (cmbOpeningCounter == null) return;
            var all = _accountsCache.Where(a => !Flag(a, "isDeleted") && !Flag(a, "isArchived") && (a["active"] == null || Flag(a, "active"))).ToList();
            // All newly entered opening balances are offset against retained earnings (3104).
            // This keeps the opening journal balanced and follows the explicit Windows-stage rule.
            var retained = all.FirstOrDefault(a => String.Equals(S(a, "id"), "ACC-CAP-RETAINED", StringComparison.Ordinal));
            var choices = retained == null ? new List<JObject>() : new List<JObject> { retained };
            cmbOpeningCounter.Items.Clear();
            cmbOpeningCounter.IsEnabled = choices.Count > 1;
            foreach (var account in choices)
                cmbOpeningCounter.Items.Add(new ComboBoxItem { Content = S(account, "name") + " • " + S(account, "code"), Tag = S(account, "id") });
            var preferred = S(_storeSnapshot, "defaultCashboxId");
            var preferredAccount = choices.FirstOrDefault(a => S(a, "id") == preferred) ?? choices.FirstOrDefault();
            if (preferredAccount != null)
            {
                foreach (var item in cmbOpeningCounter.Items.OfType<ComboBoxItem>())
                    if (String.Equals(Convert.ToString(item.Tag), S(preferredAccount, "id"), StringComparison.Ordinal)) { item.IsSelected = true; break; }
            }
            UpdateOpeningModeOptions();
        }

        private string SelectedCategory()
        {
            var item = cmbCategory == null ? null : cmbCategory.SelectedItem as ComboBoxItem;
            return item == null || item.Tag == null ? "customer" : item.Tag.ToString();
        }

        private static string GenerateSequentialCode(string category, System.Collections.Generic.IList<JObject> accounts)
        {
            var prefix = category == "cashbox" ? "11" : (category == "customer" || category == "customers") ? "12" : category == "bank" ? "14" : category == "wallet" ? "15" : (category == "supplier" || category == "suppliers") ? "21" : category == "capital" || category == "drawings" ? "31" : category == "revenue" ? "41" : category == "expense" || category == "daily_expense" ? "52" : "90";
            var used = new System.Collections.Generic.HashSet<string>((accounts ?? new System.Collections.Generic.List<JObject>()).Select(a => S(a, "code")).Where(x => x.Length > 0), StringComparer.OrdinalIgnoreCase);
            var max = 0;
            foreach (var code in used)
            {
                int number;
                if (code.StartsWith(prefix, StringComparison.Ordinal) && Int32.TryParse(code, NumberStyles.Integer, CultureInfo.InvariantCulture, out number) && number > max) max = number;
            }
            var next = Math.Max(Int32.Parse(prefix, CultureInfo.InvariantCulture) * 100 + 1, max + 1);
            while (used.Contains(next.ToString(CultureInfo.InvariantCulture))) next++;
            return next.ToString(CultureInfo.InvariantCulture);
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) { if (_saveRunning || _closed) return; DialogResult = false; }
        private static double Parse(string s)
        {
            double n;
            if (MoneyMath.TryParseDoubleInput(s, out n))
            {
                if (Double.IsNaN(n) || Double.IsInfinity(n) || n < 0d || n > 1000000000000d)
                    throw new InvalidOperationException("المبلغ خارج النطاق المسموح. الحد الأعلى تريليون ريال.");
                return n;
            }
            if (String.IsNullOrWhiteSpace(s)) return 0d;
            throw new InvalidOperationException("أدخل مبلغاً رقمياً صحيحاً.");
        }
        private static string S(JObject o, string key) { return o == null || o[key] == null || o[key].Type == JTokenType.Null ? "" : o[key].ToString(); }
        private static bool Flag(JObject o, string key) { return o[key] != null && (o[key].Type == JTokenType.Boolean ? o[key].Value<bool>() : o[key].ToString() == "true"); }
    }
}
