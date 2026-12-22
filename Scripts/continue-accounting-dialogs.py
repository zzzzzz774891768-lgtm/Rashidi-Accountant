from pathlib import Path
root=Path(__file__).resolve().parents[1]
# Account editor: prevent account list reads and posting work from blocking the UI.
p=root/'Views/AccountEditorWindow.xaml.cs'; s=p.read_text(encoding='utf-8-sig')
s=s.replace('''        private readonly JObject _existing;
        public JObject Account { get; private set; }''','''        private readonly JObject _existing;
        private JObject _storeSnapshot = new JObject();
        private List<JObject> _accountsCache = new List<JObject>();
        private bool _saveRunning;
        public JObject Account { get; private set; }''',1)
s=s.replace('''            var customCategories = _workspace.ReadStore()["customAccountCategories"] as JArray ?? new JArray();''','''            _storeSnapshot = _workspace.ReadStore();
            var customCategories = _storeSnapshot["customAccountCategories"] as JArray ?? new JArray();''',1)
# Load once in the background after WPF controls have loaded; constructors remain cheap.
s=s.replace('''            if (_existing != null) LoadExisting();
            else
            {''','''            Loaded += async (sender, args) =>
            {
                try
                {
                    _accountsCache = await System.Threading.Tasks.Task.Run(() => _workspace.ReadCollection("accounts").ToList());
                    PopulateCounterAccounts();
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تحميل الحسابات المقابلة", ex, "تعذر تحميل الحسابات. يمكنك إغلاق النافذة وإعادة فتحها بعد التحقق من قاعدة البيانات."); }
            };
            if (_existing != null) LoadExisting();
            else
            {''',1)
s=s.replace('''        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {''','''        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_saveRunning) return;
            _saveRunning = true;
            var saveButton = sender as System.Windows.Controls.Button;
            if (saveButton != null) saveButton.IsEnabled = false;
            try
            {
                var validationSnapshot = await System.Threading.Tasks.Task.Run(() => new { Accounts = _workspace.ReadCollection("accounts"), Store = _workspace.ReadStore() });''',1)
s=s.replace('''                var all = _workspace.ReadCollection("accounts");''','''                var all = validationSnapshot.Accounts;''',1)
s=s.replace('''                var customCategory = (_workspace.ReadStore()["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>()''','''                var customCategory = (validationSnapshot.Store["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>()''',1)
s=s.replace('''                    _workspace.SaveAccount(Account);''','''                    await _workspace.SaveAccountAsync(Account);''',1)
s=s.replace('''                    _workspace.SaveAccountWithOpeningTransaction(Account, openingTransaction);''','''                    await _workspace.SaveAccountWithOpeningTransactionAsync(Account, openingTransaction);''',1)
s=s.replace('''            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ الحساب", ex, "تعذر حفظ الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }''','''            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ الحساب", ex, "تعذر حفظ الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            finally { _saveRunning = false; if (saveButton != null) saveButton.IsEnabled = true; }
        }''',1)
# PopulateCounterAccounts now uses cached data and never reads SQLite on UI.
s=s.replace('''            var all = _workspace.ReadCollection("accounts").Where(a => !Flag(a, "isDeleted") && !Flag(a, "isArchived") && (a["active"] == null || Flag(a, "active"))).ToList();''','''            var all = _accountsCache.Where(a => !Flag(a, "isDeleted") && !Flag(a, "isArchived") && (a["active"] == null || Flag(a, "active"))).ToList();''',1)
s=s.replace('''            var store = _workspace.ReadStore();
            var preferred = S(store, "defaultCashboxId");''','''            var preferred = S(_storeSnapshot, "defaultCashboxId");''',1)
p.write_text(s,encoding='utf-8-sig')

# Manual journal: async account picker load + async ledger save.
p=root/'Views/ManualJournalWindow.xaml.cs'; s=p.read_text(encoding='utf-8-sig')
old='''            var accounts = _workspace.ReadCollection("accounts")
                .Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")))
                .OrderBy(a => a["name"] == null ? "" : a["name"].ToString())
                .Select(a => new AccountChoice { Id = (string)a["id"], Name = (string)a["name"] + " • " + (string)a["category"] })
                .ToList();
            cmbDebit.ItemsSource = accounts;
            cmbCredit.ItemsSource = accounts;
            if (accounts.Count > 0) { cmbDebit.SelectedIndex = 0; cmbCredit.SelectedIndex = accounts.Count > 1 ? 1 : 0; }
            dpDate.SelectedDate = DateTime.Today;'''
new='''            dpDate.SelectedDate = DateTime.Today;
            btnSave.IsEnabled = false;
            Loaded += async (sender, args) =>
            {
                try
                {
                    var accounts = await System.Threading.Tasks.Task.Run(() => _workspace.ReadCollection("accounts")
                        .Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")))
                        .OrderBy(a => a["name"] == null ? "" : a["name"].ToString())
                        .Select(a => new AccountChoice { Id = (string)a["id"], Name = (string)a["name"] + " • " + (string)a["category"] }).ToList());
                    cmbDebit.ItemsSource = accounts; cmbCredit.ItemsSource = accounts;
                    if (accounts.Count > 0) { cmbDebit.SelectedIndex = 0; cmbCredit.SelectedIndex = accounts.Count > 1 ? 1 : 0; }
                    btnSave.IsEnabled = accounts.Count > 1;
                    if (accounts.Count < 2) MessageBox.Show("يلزم وجود حسابين نشطين مختلفين على الأقل لإنشاء قيد مزدوج.", "الحسابات", MessageBoxButton.OK, MessageBoxImage.Information);
                    if (_existing != null) LoadExisting();
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تحميل حسابات القيد", ex, "تعذر تحميل الحسابات. لم يتم حفظ أي قيد."); }
            };'''
assert old in s
s=s.replace(old,new,1)
# prevent duplicate LoadExisting call in constructor after the Loaded callback is registered
s=s.replace('''            if (_existing != null) LoadExisting();
        }

        private void LoadExisting()''','''        }

        private void LoadExisting()''',1)
s=s.replace('''        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {''','''        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (!btnSave.IsEnabled) return;
            btnSave.IsEnabled = false;
            try
            {''',1)
s=s.replace('''                _workspace.SaveTransaction(tx);
                DialogResult = true;
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ القيد", ex, "تعذر حفظ القيد. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }''','''                await _workspace.SaveTransactionAsync(tx);
                DialogResult = true;
            }
            catch (Exception ex) { btnSave.IsEnabled = true; Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ القيد", ex, "تعذر حفظ القيد. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }''',1)
p.write_text(s,encoding='utf-8-sig')

# Party voucher: background picker load, background transaction build, and background atomic save.
p=root/'Views/PartyVoucherWindow.xaml.cs'; s=p.read_text(encoding='utf-8-sig')
s=s.replace('''        private readonly string _targetCategory;
''','''        private readonly string _targetCategory;
        private bool _accountsReady;
        private bool _saveRunning;
''',1)
start=s.index('            var accounts = workspace.ReadCollection("accounts")')
end=s.index('            if (counterChoices.Count == 0)',start)
old=s[start:end]
new='''            btnSave.IsEnabled = false;
            Loaded += async (sender, args) =>
            {
                try
                {
                    var data = await System.Threading.Tasks.Task.Run(() => new { Accounts = _workspace.ReadCollection("accounts"), Store = _workspace.ReadStore() });
                    var accounts = data.Accounts.Where(a => !String.Equals((string)a["id"], _targetId, StringComparison.Ordinal) && !Flag(a, "isDeleted") && !Flag(a, "isArchived") && (a["active"] == null || Flag(a, "active"))).ToList();
                    if (category == "bank" || category == "wallet")
                    {
                        var onlyCashboxes = accounts.Where(a => (string)a["category"] == "cashbox").ToList();
                        accounts = onlyCashboxes.Count > 0 ? onlyCashboxes : accounts;
                    }
                    if (category == "cashbox") accounts = accounts.Where(a => new[] { "cashbox", "bank", "wallet", "capital" }.Contains((string)a["category"])).ToList();
                    var counterChoices = accounts.Select(a => new CounterPick((string)a["id"], (string)a["name"], (string)a["category"])).ToList();
                    cmbCounter.ItemsSource = counterChoices;
                    var preferredCashboxId = (string)data.Store["defaultCashboxId"] ?? "ACC-CASH-MAIN";
                    var preferredCounter = counterChoices.FirstOrDefault(x => String.Equals(x.Id, preferredCashboxId, StringComparison.Ordinal) && x.Category == "cashbox")
                        ?? counterChoices.FirstOrDefault(x => String.Equals(x.Id, "ACC-CASH-MAIN", StringComparison.Ordinal) && x.Category == "cashbox")
                        ?? counterChoices.FirstOrDefault(x => x.Category == "cashbox")
                        ?? counterChoices.FirstOrDefault();
                    if (preferredCounter != null) cmbCounter.SelectedItem = preferredCounter;
                    _accountsReady = true;
                    btnSave.IsEnabled = counterChoices.Count > 0;
                    if (counterChoices.Count == 0) ShowStatus("لا يوجد حساب مقابل نشط. أضف صندوقاً أو حساباً نشطاً أولاً ثم أعد فتح السند.", true);
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تحميل حسابات السند", ex, "تعذر تحميل الحسابات المقابلة. لم يتم حفظ أي حركة."); }
            };
'''
s=s[:start]+new+s[end:]
# Remove old duplicate no-counter handling block left from former segment.
old='''            if (counterChoices.Count == 0)
            {
                btnSave.IsEnabled = false;
                ShowStatus("لا يوجد حساب مقابل نشط. أضف صندوقاً أو حساباً نشطاً أولاً ثم أعد فتح السند.", true);
            }
'''
s=s.replace(old,'',1)
s=s.replace('''        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {''','''        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (!_accountsReady || _saveRunning) return;
            _saveRunning = true; btnSave.IsEnabled = false;
            try
            {''',1)
old='''                var tx = PartyTransactionEngine.Build(_workspace.ReadCollection("accounts"), _targetId, mode, amount, counter.Id,
                    dpDate.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), txtNotes.Text.Trim(), _user, _uid);'''
new='''                var tx = await System.Threading.Tasks.Task.Run(() => PartyTransactionEngine.Build(_workspace.ReadCollection("accounts"), _targetId, mode, amount, counter.Id,
                    dpDate.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), txtNotes.Text.Trim(), _user, _uid));'''
assert old in s
s=s.replace(old,new,1)
s=s.replace('''                _workspace.SaveTransaction(tx);
                MessageBox.Show(_existingTransaction == null''','''                await _workspace.SaveTransactionAsync(tx);
                MessageBox.Show(_existingTransaction == null''',1)
s=s.replace('''            catch (Exception ex)
            {
                ShowStatus("لم يُرحَّل السند. راجع المبلغ والحساب المقابل ثم أعد المحاولة. لم يتغيّر أي رصيد.", true);''','''            catch (Exception ex)
            {
                _saveRunning = false; btnSave.IsEnabled = _accountsReady;
                ShowStatus("لم يُرحَّل السند. راجع المبلغ والحساب المقابل ثم أعد المحاولة. لم يتغيّر أي رصيد.", true);''',1)
p.write_text(s,encoding='utf-8-sig')

# Daily journal write path is asynchronous.
p=root/'Views/DailyJournalEditorWindow.xaml.cs'; s=p.read_text(encoding='utf-8-sig')
s=s.replace('''        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try { double amount; if (!MoneyMath.TryParseDoubleInput(txtAmount.Text, out amount)) throw new InvalidOperationException("أدخل مبلغاً رقمياً صحيحاً."); _workspace.SaveDailyJournalEntry(_id, txtName.Text, amount, SelectedDateText(), txtTime.Text.Trim(), txtDetails.Text); DialogResult = true; Close(); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ قيد اليومية", ex, "تعذر حفظ قيد اليومية. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }''','''        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button; if (button != null) button.IsEnabled = false;
            try { double amount; if (!MoneyMath.TryParseDoubleInput(txtAmount.Text, out amount)) throw new InvalidOperationException("أدخل مبلغاً رقمياً صحيحاً."); await _workspace.SaveDailyJournalEntryAsync(_id, txtName.Text, amount, SelectedDateText(), txtTime.Text.Trim(), txtDetails.Text); DialogResult = true; Close(); }
            catch (Exception ex) { if (button != null) button.IsEnabled = true; Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ قيد اليومية", ex, "تعذر حفظ قيد اليومية. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }''',1)
p.write_text(s,encoding='utf-8-sig')
print('patched account/journal/voucher dialogs')
