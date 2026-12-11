using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Input;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Microsoft.Win32;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Models;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class AccountDetailWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly JObject _account;
        private readonly FirebaseSession _session;
        private readonly Action _changed;
        private readonly Action<JObject, Window> _createInvoice;
        private readonly Action<string, Window> _openInvoice;
        private List<LedgerRow> _rows = new List<LedgerRow>();

        public AccountDetailWindow(AccountingWorkspaceService workspace, JObject account, FirebaseSession session, Action changed, Action<JObject, Window> createInvoice = null, Action<string, Window> openInvoice = null)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _account = account == null ? throw new ArgumentNullException("account") : (JObject)account.DeepClone();
            _session = session ?? throw new ArgumentNullException("session");
            _changed = changed;
            _createInvoice = createInvoice;
            _openInvoice = openInvoice;
            InitializeComponent();
            BuildLedgerContextMenu();
            LoadStatement();
        }

        private void LoadStatement()
        {
            var accounts = _workspace.ReadCollection("accounts");
            var accountsById = accounts.Where(a => !String.IsNullOrWhiteSpace((string)a["id"]))
                .GroupBy(a => (string)a["id"], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var invoiceStatus = _workspace.ReadCollection("invoices")
                .Where(i => !String.IsNullOrWhiteSpace((string)i["id"]))
                .GroupBy(i => (string)i["id"], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var transactions = _workspace.ReadCollection("transactions")
                .Where(t => !MoneyMath.B(t, "isDeleted") && (MoneyMath.B(_account, "isArchived") || !MoneyMath.B(t, "isArchived")) &&
                    String.IsNullOrWhiteSpace((string)t["annualClosingId"]) && !MoneyMath.B(t, "openingBalanceAlreadyCarriedForward"))
                .Where(t =>
                {
                    var invoiceId = (string)t["invoiceId"] ?? "";
                    if (invoiceId.Length == 0) return true;
                    JObject invoice;
                    return !invoiceStatus.TryGetValue(invoiceId, out invoice) || (!MoneyMath.B(invoice, "isDeleted") && (MoneyMath.B(_account, "isArchived") || !MoneyMath.B(invoice, "isArchived")));
                })
                .OrderBy(TransactionSortKey).ToList();
            var id = (string)_account["id"] ?? "";
            var explicitOpening = transactions.Any(tx => IsOpeningForAccount(tx, id));
            var running = explicitOpening ? 0d : MoneyMath.D(_account, "openingBalance");
            var fromDate = NormalizeDateFilter(txtFromDate.Text);
            var toDate = NormalizeDateFilter(txtToDate.Text);
            if (fromDate.Length > 0 && toDate.Length > 0 && String.CompareOrdinal(fromDate, toDate) > 0)
            {
                var swap = fromDate; fromDate = toDate; toDate = swap;
                txtFromDate.Text = fromDate; txtToDate.Text = toDate;
            }
            var periodOpening = running;
            var visibleRows = new List<LedgerRow>();
            double debitTotal = 0d, creditTotal = 0d;
            foreach (var tx in transactions)
            {
                var date = ServiceDailyInvoiceEngine.NormalizeDate((string)tx["date"]);
                if (String.IsNullOrWhiteSpace(date)) date = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var lines = (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(line => String.Equals((string)line["accountId"], id, StringComparison.Ordinal)).ToList();
                if (lines.Count == 0) continue;
                var inverted = DoubleEntryAndBalanceEngine.IsInvertedDebitPartyTransaction(tx, accountsById);
                var txDebit = lines.Sum(line => MoneyMath.D(line, "debit"));
                var txCredit = lines.Sum(line => MoneyMath.D(line, "credit"));
                var delta = lines.Sum(line => DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(_account, tx, MoneyMath.D(line, "debit"), MoneyMath.D(line, "credit"), inverted));
                if (fromDate.Length > 0 && String.CompareOrdinal(date, fromDate) < 0)
                {
                    running += delta;
                    periodOpening = running;
                    continue;
                }
                if (toDate.Length > 0 && String.CompareOrdinal(date, toDate) > 0) continue;
                running += delta;
                var txType = First(tx, "type", "typeLabel");
                var txReference = First(tx, "docRef", "reference", "id");
                var description = First(tx, "description", "notes");
                var invoiceId = (string)tx["invoiceId"] ?? "";
                var counterpartIds = (tx["lines"] as JArray ?? new JArray()).OfType<JObject>()
                    .Where(line => !String.Equals((string)line["accountId"], id, StringComparison.Ordinal))
                    .Select(line => (string)line["accountId"] ?? String.Empty).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
                var counterpartNames = String.Join("، ", counterpartIds.Select(counterId =>
                {
                    JObject counterpart;
                    return accountsById.TryGetValue(counterId, out counterpart) ? ((string)counterpart["name"] ?? counterId) : counterId;
                }));
                var userName = First(tx, "createdBy", "user", "updatedBy");
                if (!MatchesLedgerType(tx, txType, invoiceId, invoiceStatus, txDebit, txCredit)) continue;
                var searchText = String.Join(" ", new[] { txReference, txType, description, date, invoiceId, userName, counterpartNames });
                if (!String.IsNullOrWhiteSpace(txtLedgerSearch.Text) && searchText.IndexOf(txtLedgerSearch.Text.Trim(), StringComparison.OrdinalIgnoreCase) < 0) continue;
                debitTotal += txDebit;
                creditTotal += txCredit;
                visibleRows.Add(new LedgerRow
                {
                    Id = (string)tx["id"] ?? "",
                    InvoiceId = invoiceId,
                    TransactionType = (string)tx["type"] ?? "",
                    Date = date + " " + ((string)tx["time"] ?? ""),
                    Reference = txReference,
                    Type = String.IsNullOrWhiteSpace((string)tx["typeLabel"]) ? txType : (string)tx["typeLabel"],
                    Description = description,
                    Counterpart = String.IsNullOrWhiteSpace(counterpartNames) ? "—" : counterpartNames,
                    UserName = userName,
                    Debit = Format(txDebit), Credit = Format(txCredit), Balance = Format(running),
                    SortValue = TransactionSortKey(tx)
                });
            }
            _rows = new List<LedgerRow>();
            if (fromDate.Length > 0)
            {
                _rows.Add(new LedgerRow { Id = "__previous__", Date = "قبل " + fromDate, Reference = "—", Type = "رصيد سابق / منقول", Description = "الرصيد المرحّل من جميع الحركات السابقة للفترة", Debit = "—", Credit = "—", Balance = Format(periodOpening), SortValue = 0 });
            }
            else if (!explicitOpening && Math.Abs(MoneyMath.D(_account, "openingBalance")) > 0.005d)
            {
                _rows.Add(new LedgerRow { Id = "__opening__", Date = "—", Reference = "OPENING", Type = "رصيد افتتاحي", Description = "الرصيد الافتتاحي المسجل على الحساب", Debit = "—", Credit = "—", Balance = Format(periodOpening), SortValue = 0 });
            }
            _rows.AddRange(visibleRows);
            var currentBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, transactions, MoneyMath.B(_account, "isArchived"));
            double fullBalance;
            if (!currentBalances.TryGetValue(id, out fullBalance)) fullBalance = running;
            gridLedger.ItemsSource = _rows;
            txtAccountName.Text = (string)_account["name"] ?? "حساب";
            txtAccountMeta.Text = "الفئة: " + First(_account, "category") + "  •  الكود: " + First(_account, "code") + "  •  رقم الحساب: " + First(_account, "accountNumber") + "  •  الهاتف: " + First(_account, "phone") + "  •  البريد: " + First(_account, "email") + "  •  العنوان: " + First(_account, "address");
            txtCurrentBalance.Text = Format(fullBalance);
            txtBalanceStatus.Text = AccountBalanceStatus(_account, fullBalance);
            txtDebitTotal.Text = Format(debitTotal);
            txtCreditTotal.Text = Format(creditTotal);
            txtCreditLimit.Text = Format(MoneyMath.D(_account, "creditLimit"));
            txtDueDays.Text = MoneyMath.D(_account, "dueDays").ToString("0", CultureInfo.InvariantCulture) + " يوم";
            var isCustomer = String.Equals((string)_account["category"], "customer", StringComparison.OrdinalIgnoreCase);
            var creditLimit = MoneyMath.D(_account, "creditLimit");
            var creditLimitEnabled = MoneyMath.B(_account, "creditLimitEnabled") || creditLimit > 0.005d;
            var customerDebt = Math.Max(0d, -fullBalance);
            var exceededCreditLimit = isCustomer && creditLimitEnabled && creditLimit > 0.005d && customerDebt > creditLimit + 0.005d;
            txtCreditWarning.Visibility = exceededCreditLimit ? Visibility.Visible : Visibility.Collapsed;
            if (exceededCreditLimit) txtCreditWarning.Text = "تنبيه ائتماني: مديونية العميل " + Format(customerDebt) + " تجاوزت الحد المحدد " + Format(creditLimit) + " بمقدار " + Format(customerDebt - creditLimit) + ".";
            txtPreviousBalance.Text = "الرصيد السابق: " + Format(periodOpening);
            txtPeriodSummary.Text = "الحركات المعروضة: " + visibleRows.Count.ToString("N0", CultureInfo.InvariantCulture) + " • مدين: " + Format(debitTotal) + " • دائن: " + Format(creditTotal);
            var isArchived = MoneyMath.B(_account, "isArchived");
            btnArchiveAccount.Visibility = isArchived ? Visibility.Collapsed : Visibility.Visible;
            btnRestoreAccount.Visibility = isArchived ? Visibility.Visible : Visibility.Collapsed;
            var canManage = _session.Can("manage_accounts") || (new[] { "cashbox", "bank", "wallet" }.Contains((string)_account["category"]) && _session.Can("manage_cashboxes"));
            btnArchiveAccount.IsEnabled = canManage;
            btnRestoreAccount.IsEnabled = canManage;
            btnDeleteAccount.IsEnabled = CanManageAccount();
            btnDeleteAccount.Visibility = isArchived ? Visibility.Collapsed : Visibility.Visible;
            var category = (string)_account["category"] ?? "";
            btnAccountInvoice.Visibility = category == "customer" || category == "supplier" ? Visibility.Visible : Visibility.Collapsed;
            btnAccountInvoice.IsEnabled = _createInvoice != null && !isArchived && (category == "customer" ? _session.Can("create_sales") : _session.Can("create_purchases"));
            btnVoucher.IsEnabled = CanAddTransactionForAccount(category);
            btnManualJournal.IsEnabled = _session.Can("manage_accounts");
            btnEditAccount.IsEnabled = (_session.Can("manage_accounts") || ((category == "cashbox" || category == "bank" || category == "wallet") && _session.Can("manage_cashboxes"))) && !isArchived;
            btnWhatsApp.IsEnabled = _session.Can("send_whatsapp") && (!String.IsNullOrWhiteSpace((string)_account["phone"]) || !String.IsNullOrWhiteSpace((string)_account["whatsapp"]));
            btnPrintLedger.IsEnabled = _session.Can("export_share_pdf");
            btnExportPdf.IsEnabled = _session.Can("export_share_pdf");
        }

        private static bool IsOpeningForAccount(JObject tx, string accountId)
        {
            var type = (string)tx["type"] ?? "";
            if (type != "opening" && type != "opening_balance") return false;
            var partyId = (string)tx["partyId"] ?? "";
            if (partyId.Length > 0) return partyId == accountId;
            var counterId = (string)tx["counterAccountId"] ?? "";
            return (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Any(line => (string)line["accountId"] == accountId && accountId != counterId);
        }

        private static string NormalizeDateFilter(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return "";
            DateTime parsed;
            if (!DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                throw new InvalidOperationException("أدخل التاريخ بصيغة YYYY-MM-DD أو اتركه فارغاً.");
            return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        private bool MatchesLedgerType(JObject tx, string type, string invoiceId, IDictionary<string, JObject> invoices, double debit, double credit)
        {
            var selectedItem = cmbLedgerType.SelectedItem as ComboBoxItem;
            var selected = selectedItem == null || selectedItem.Tag == null ? "all" : selectedItem.Tag.ToString();
            if (selected == "all") return true;
            var normalized = (type ?? "").ToLowerInvariant();
            if (selected == "debit_only") return debit > 0.005d;
            if (selected == "credit_only") return credit > 0.005d;
            if (selected == "invoices_only") return invoiceId.Length > 0 || normalized.Contains("invoice") || normalized.Contains("فاتورة");
            if (selected == "vouchers_only") return invoiceId.Length == 0 && (normalized.Contains("voucher") || normalized.Contains("receipt") || normalized.Contains("payment") || normalized.Contains("قبض") || normalized.Contains("صرف") || normalized.Contains("سند"));
            JObject invoice;
            if (invoiceId.Length > 0 && invoices.TryGetValue(invoiceId, out invoice))
            {
                var kind = (string)invoice["kind"] ?? "";
                if (selected == "sales") return kind == "sale";
                if (selected == "purchases") return kind == "purchase";
            }
            if (selected == "sales") return normalized.Contains("sale") || normalized.Contains("مبيع") || normalized.Contains("بيع");
            if (selected == "purchases") return normalized.Contains("purchase") || normalized.Contains("مشتري") || normalized.Contains("شراء");
            if (selected == "payments_in") return normalized.Contains("receipt") || normalized.Contains("payment_received") || normalized.Contains("قبض") || normalized.Contains("استلام") || normalized.Contains("customer_payout");
            if (selected == "payments_out") return normalized.Contains("voucher_payment") || normalized.Contains("supplier_payment") || normalized.Contains("صرف") || normalized.Contains("دفع");
            if (selected == "expenses") return normalized.Contains("expense") || normalized.Contains("مصروف") || normalized.Contains("نقل") || normalized.Contains("إيجار");
            return true;
        }

        private static string AccountBalanceStatus(JObject account, double balance)
        {
            var category = (string)account["category"] ?? "";
            if (category == "bank" || category == "wallet")
                return Math.Abs(balance) < 0.005d ? "متزن" : balance > 0 ? "رصيد متاح" : "رصيد سالب";
            return DoubleEntryAndBalanceEngine.BalanceStatus(balance);
        }
        private void BuildLedgerContextMenu()
        {
            var menu = new ContextMenu();
            var openInvoice = new MenuItem { Header = "فتح الفاتورة المرتبطة", Tag = "open", IsEnabled = false };
            var edit = new MenuItem { Header = "تعديل القيد اليدوي", Tag = "edit", IsEnabled = false };
            var remove = new MenuItem { Header = "حذف القيد اليدوي", Tag = "delete", IsEnabled = false };
            openInvoice.Click += LedgerAction_Click;
            edit.Click += LedgerAction_Click;
            remove.Click += LedgerAction_Click;
            menu.Items.Add(openInvoice);
            menu.Items.Add(new Separator());
            menu.Items.Add(edit);
            menu.Items.Add(remove);
            menu.Opened += (s, e) =>
            {
                var row = gridLedger.SelectedItem as LedgerRow;
                openInvoice.IsEnabled = row != null && !String.IsNullOrWhiteSpace(row.InvoiceId) && _openInvoice != null;
                var transaction = row == null || row.Id.StartsWith("__", StringComparison.Ordinal) ? null : _workspace.ReadCollection("transactions").FirstOrDefault(t => String.Equals((string)t["id"], row.Id, StringComparison.Ordinal));
                var lineCount = transaction == null ? 0 : (transaction["lines"] as JArray ?? new JArray()).Count;
                var manual = transaction != null && String.Equals((string)transaction["type"], "manual_journal", StringComparison.OrdinalIgnoreCase) && String.IsNullOrWhiteSpace((string)transaction["invoiceId"]) && String.IsNullOrWhiteSpace((string)transaction["dailyClosingId"]) && lineCount >= 2;
                var partyAccount = FindEditablePartyAccount(transaction);
                var partyVoucher = partyAccount != null && lineCount == 2;
                var canManualEdit = manual && lineCount == 2 && _session.Can("manage_accounts");
                var canManualDelete = manual && _session.Can("manage_accounts");
                var canPartyEdit = partyVoucher && CanAddTransactionForAccount((string)partyAccount["category"]);
                edit.IsEnabled = canManualEdit || canPartyEdit;
                remove.IsEnabled = canManualDelete || canPartyEdit;
            };
            gridLedger.ContextMenu = menu;
        }

        private void GridLedger_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var row = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
            if (row != null) { row.IsSelected = true; row.Focus(); }
        }

        private static T FindVisualParent<T>(DependencyObject child) where T : DependencyObject
        {
            while (child != null)
            {
                var item = child as T;
                if (item != null) return item;
                child = child is Visual || child is Visual3D ? VisualTreeHelper.GetParent(child) : LogicalTreeHelper.GetParent(child);
            }
            return null;
        }

        private void GridLedger_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            var row = gridLedger.SelectedItem as LedgerRow;
            if (row == null || String.IsNullOrWhiteSpace(row.InvoiceId) || _openInvoice == null) return;
            _openInvoice(row.InvoiceId, this);
        }

        private void LedgerAction_Click(object sender, RoutedEventArgs e)
        {
            var item = sender as MenuItem;
            var row = gridLedger.SelectedItem as LedgerRow;
            if (item == null || row == null || row.Id.StartsWith("__", StringComparison.Ordinal)) return;
            if (!String.IsNullOrWhiteSpace(row.InvoiceId))
            {
                if (String.Equals(Convert.ToString(item.Tag), "open", StringComparison.Ordinal) && _openInvoice != null)
                {
                    _openInvoice(row.InvoiceId, this);
                    return;
                }
                MessageBox.Show("هذه الحركة ناتجة عن فاتورة رقم " + row.InvoiceId + ". يمكن معاينتها مباشرة، ويجب تعديلها أو حذفها من شاشة الفاتورة حتى ينعكس أثر المخزون والأرصدة بشكل صحيح.", "حركة مرتبطة بفاتورة", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (row.TransactionType == "opening" || row.TransactionType == "opening_balance")
            {
                MessageBox.Show("قيد الرصيد الافتتاحي محمي. استخدم قيد تسوية جديداً بدلاً من تعديل أصل الرصيد.", "قيد محمي", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var transaction = _workspace.ReadCollection("transactions").FirstOrDefault(t => String.Equals((string)t["id"], row.Id, StringComparison.Ordinal));
            if (transaction == null) return;
            var isManual = String.Equals((string)transaction["type"], "manual_journal", StringComparison.OrdinalIgnoreCase);
            var partyAccount = FindEditablePartyAccount(transaction);
            var isPartyVoucher = partyAccount != null && (transaction["lines"] as JArray ?? new JArray()).Count == 2;
            if (!isManual && !isPartyVoucher)
            {
                MessageBox.Show("هذه الحركة مرتبطة بمصدر آخر أو لا تتوفر بيانات طرفيها؛ يجب تعديلها من شاشة المصدر.", "حركة محمية", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (isManual && !_session.Can("manage_accounts")) { MessageBox.Show("لا تملك صلاحية تعديل أو حذف القيود."); return; }
            if (isPartyVoucher && !CanAddTransactionForAccount((string)partyAccount["category"])) { MessageBox.Show("لا تملك صلاحية تعديل أو حذف سند هذا الحساب."); return; }
            if (String.Equals(Convert.ToString(item.Tag), "edit", StringComparison.Ordinal))
            {
                if (isManual && (transaction["lines"] as JArray ?? new JArray()).Count != 2)
                {
                    MessageBox.Show("هذا قيد مركب متعدد الأطراف. محرر الحسابات الحالي يدعم تعديل القيد البسيط ذي الطرفين فقط؛ لم تُجرَ أي تغييرات.", "قيد مركب", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                try
                {
                    Window editor;
                    if (isManual) editor = new ManualJournalWindow(_workspace, _session, transaction) { Owner = this };
                    else editor = new PartyVoucherWindow(_workspace, partyAccount, _session.Name, _session.Uid, transaction) { Owner = this };
                    if (editor.ShowDialog() == true) { LoadStatement(); if (_changed != null) _changed(); }
                }
                catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر تعديل الحركة", MessageBoxButton.OK, MessageBoxImage.Warning); }
            }
            else
            {
                if (MessageBox.Show("سيتم حذف طرفي القيد المزدوج منطقياً وإعادة احتساب أرصدة الحسابات. هل تريد المتابعة؟", "حذف حركة مالية", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try { _workspace.DeleteManualTransaction(row.Id); LoadStatement(); if (_changed != null) _changed(); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حذف الحركة", MessageBoxButton.OK, MessageBoxImage.Warning); }
            }
        }

        private void ApplyFilters_Click(object sender, RoutedEventArgs e)
        {
            try { LoadStatement(); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تحقق من نطاق التاريخ", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        private void ClearFilters_Click(object sender, RoutedEventArgs e)
        {
            txtFromDate.Text = String.Empty;
            txtToDate.Text = String.Empty;
            txtLedgerSearch.Text = String.Empty;
            cmbLedgerType.SelectedIndex = 0;
            LoadStatement();
        }

        private void ArchiveAccount_Click(object sender, RoutedEventArgs e)
        {
            if (!CanManageAccount()) { MessageBox.Show("لا تملك صلاحية أرشفة هذا الحساب."); return; }
            var balanceText = txtCurrentBalance.Text ?? "0.00";
            if (MessageBox.Show("الحساب: " + (string)_account["name"] + "\nالرقم: " + ((string)_account["accountNumber"] ?? (string)_account["code"] ?? "—") + "\nالرصيد الحالي: " + balanceText + "\nسيُخفى من القوائم النشطة مع الاحتفاظ بكشفه وفواتيره التاريخية. هل تريد الأرشفة؟", "أرشفة الحساب", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try { _workspace.ArchiveAccount((string)_account["id"]); if (_changed != null) _changed(); Close(); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر أرشفة الحساب", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        private void RestoreAccount_Click(object sender, RoutedEventArgs e)
        {
            if (!CanManageAccount()) { MessageBox.Show("لا تملك صلاحية استعادة هذا الحساب."); return; }
            try { _workspace.RestoreAccount((string)_account["id"]); if (_changed != null) _changed(); Close(); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر استعادة الحساب", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        private void DeleteAccount_Click(object sender, RoutedEventArgs e)
        {
            if (!CanManageAccount()) { MessageBox.Show("لا تملك صلاحية حذف هذا الحساب."); return; }
            if (MessageBox.Show("الحساب: " + (string)_account["name"] + "\nالرقم: " + ((string)_account["accountNumber"] ?? (string)_account["code"] ?? "—") + "\nالرصيد: " + txtCurrentBalance.Text + "\nلن يُحذف إلا إذا كان بلا حركات أو فواتير ورصيده صفري. سيبقى الحذف منطقياً فقط. هل تريد المتابعة؟", "حذف الحساب", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try { _workspace.DeleteUnusedAccount((string)_account["id"]); if (_changed != null) _changed(); Close(); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حذف الحساب", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        private bool CanManageAccount()
        {
            var category = (string)_account["category"] ?? "";
            return _session.Can("manage_accounts") || ((category == "cashbox" || category == "bank" || category == "wallet") && _session.Can("manage_cashboxes"));
        }

        private static long TransactionSortKey(JObject tx)
        {
            var stamp = tx["timestamp"] == null ? 0L : MoneyMath.Safe(tx["timestamp"]);
            if (stamp > 0) return (long)stamp;
            DateTime parsed;
            var dateText = tx["date"] == null ? "" : tx["date"].ToString();
            var timeText = tx["time"] == null ? "00:00:00" : tx["time"].ToString();
            if (DateTime.TryParse(dateText + " " + timeText, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                return new DateTimeOffset(parsed).ToUnixTimeMilliseconds();
            return 0L;
        }
        private static string First(JObject o, params string[] names)
        {
            foreach (var name in names) if (o[name] != null && o[name].Type != JTokenType.Null && o[name].ToString().Length > 0) return o[name].ToString();
            return "—";
        }
        private static string Format(double value) { return value.ToString("N2", CultureInfo.InvariantCulture); }

        private JObject FindEditablePartyAccount(JObject transaction)
        {
            if (transaction == null || !new[] { "voucher_receipt", "voucher_payment", "customer_payout", "customer_payment", "supplier_credit_lahu", "supplier_payment", "capital_add", "capital_withdraw", "expense", "daily_expense", "expense_refund" }.Contains((string)transaction["type"] ?? String.Empty, StringComparer.OrdinalIgnoreCase) ||
                !String.IsNullOrWhiteSpace((string)transaction["invoiceId"]) ||
                !String.IsNullOrWhiteSpace((string)transaction["dailyClosingId"]) ||
                String.Equals((string)transaction["type"], "opening", StringComparison.OrdinalIgnoreCase) ||
                String.Equals((string)transaction["type"], "opening_balance", StringComparison.OrdinalIgnoreCase) ||
                MoneyMath.B(transaction, "isDeleted") || MoneyMath.B(transaction, "isArchived")) return null;
            var partyId = (string)transaction["partyId"] ?? String.Empty;
            var counterId = (string)transaction["counterAccountId"] ?? String.Empty;
            if (String.IsNullOrWhiteSpace(partyId) || String.IsNullOrWhiteSpace(counterId) ||
                String.Equals(partyId, counterId, StringComparison.Ordinal)) return null;
            return _workspace.ReadCollection("accounts").FirstOrDefault(a =>
                String.Equals((string)a["id"], partyId, StringComparison.Ordinal) &&
                !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") &&
                (a["active"] == null || MoneyMath.B(a, "active")));
        }

        private bool CanAddTransactionForAccount(string category)
        {
            category = (category ?? String.Empty).Trim().ToLowerInvariant();
            if (category == "cashbox" || category == "bank" || category == "wallet") return _session.Can("manage_cashboxes");
            if (category == "capital" || category == "drawings") return _session.Can("view_capital_report") && _session.Can("manage_accounts");
            if (category == "expense" || category == "daily_expense") return _session.Can("manage_expenses");
            return _session.Can("add_payments") || _session.Can("manage_accounts");
        }

        private void Voucher_Click(object sender, RoutedEventArgs e)
        {
            var category = (string)_account["category"] ?? "";
            if (!CanAddTransactionForAccount(category))
            { MessageBox.Show("لا تملك صلاحية تسجيل سند لهذا الحساب."); return; }
            try
            {
                var editor = new PartyVoucherWindow(_workspace, _account, _session.Name, _session.Uid) { Owner = this };
                if (editor.ShowDialog() == true) { LoadStatement(); if (_changed != null) _changed(); }
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر فتح السند", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        private void ManualJournal_Click(object sender, RoutedEventArgs e)
        {
            if (!_session.Can("manage_accounts")) { MessageBox.Show("لا تملك صلاحية إنشاء القيود."); return; }
            try
            {
                var editor = new ManualJournalWindow(_workspace, _session) { Owner = this };
                if (editor.ShowDialog() == true) { LoadStatement(); if (_changed != null) _changed(); }
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر فتح القيد المزدوج", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        private void Edit_Click(object sender, RoutedEventArgs e)
        {
            var category = (string)_account["category"] ?? "";
            if (!_session.Can("manage_accounts") && !((category == "cashbox" || category == "bank" || category == "wallet") && _session.Can("manage_cashboxes")))
            { MessageBox.Show("لا تملك صلاحية تعديل هذا الحساب."); return; }
            var editor = new AccountEditorWindow(_workspace, _account) { Owner = this };
            if (editor.ShowDialog() != true || editor.Account == null) return;
            try
            {
                _account.RemoveAll();
                foreach (var property in editor.Account.Properties()) _account.Add(property.Name, property.Value == null ? JValue.CreateNull() : property.Value.DeepClone());
                LoadStatement();
                if (_changed != null) _changed();
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر تحديث الحساب", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }


        private void ExportPdf_Click(object sender, RoutedEventArgs e)
        {
            if (!_session.Can("export_share_pdf")) { MessageBox.Show("لا تملك صلاحية تصدير كشف الحساب إلى PDF."); return; }
            try
            {
                var store = _workspace.ReadStore() ?? new JObject();
                var storeName = First(store, "name", "storeName");
                if (String.IsNullOrWhiteSpace(storeName)) storeName = "محاسب الراشدي";
                var accountName = (string)_account["name"] ?? "حساب";
                var invalid = Path.GetInvalidFileNameChars();
                var safeName = new string(("كشف_حساب_" + accountName).Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
                if (safeName.Length > 90) safeName = safeName.Substring(0, 90);
                var dialog = new SaveFileDialog
                {
                    Title = "تصدير كشف الحساب PDF",
                    Filter = "ملف PDF (*.pdf)|*.pdf",
                    DefaultExt = ".pdf",
                    AddExtension = true,
                    OverwritePrompt = true,
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    FileName = safeName + "_" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".pdf"
                };
                if (dialog.ShowDialog(this) != true) return;

                var pdfRows = _rows.Select(row => new PdfExportService.StatementRow
                {
                    Date = row.Date, Reference = row.Reference, Type = row.Type, Description = row.Description,
                    Counterpart = row.Counterpart, UserName = row.UserName, Debit = row.Debit, Credit = row.Credit, Balance = row.Balance
                }).ToList();
                var currency = First(store, "currencySymbol", "currency", "currencyCode");
                if (String.IsNullOrWhiteSpace(currency)) currency = "ر.ي";
                var periodFrom = String.IsNullOrWhiteSpace(txtFromDate.Text) ? "البداية" : txtFromDate.Text.Trim();
                var periodTo = String.IsNullOrWhiteSpace(txtToDate.Text) ? "حتى الآن" : txtToDate.Text.Trim();
                var periodLabel = "الفترة: من " + periodFrom + " إلى " + periodTo + " • " + txtPeriodSummary.Text;
                PdfExportService.ExportAccountStatement(dialog.FileName, storeName, First(store, "address"), First(store, "phone"),
                    accountName, txtAccountMeta.Text, periodLabel, txtPreviousBalance.Text, txtCurrentBalance.Text,
                    txtBalanceStatus.Text, currency, _session.Name, pdfRows);

                var info = new FileInfo(dialog.FileName);
                if (!info.Exists || info.Length < 1024) throw new InvalidDataException("ملف PDF الناتج غير مكتمل أو فارغ.");
                using (var stream = new FileStream(dialog.FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var signature = new byte[8];
                    if (stream.Read(signature, 0, signature.Length) != signature.Length || Encoding.ASCII.GetString(signature, 0, 8) != "%PDF-1.4")
                        throw new InvalidDataException("توقيع ملف PDF غير صحيح.");
                }
                if (MessageBox.Show("تم تصدير كشف الحساب بنجاح.\nالحجم: " + (info.Length / 1024d).ToString("N0", CultureInfo.InvariantCulture) + " كيلوبايت\nهل تريد فتح الملف الآن؟",
                    "تم تصدير PDF", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                    Process.Start(new ProcessStartInfo(dialog.FileName) { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show("تعذر تصدير كشف الحساب إلى PDF: " + ex.GetBaseException().Message, "تصدير PDF", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private void Print_Click(object sender, RoutedEventArgs e)
        {
            if (!_session.Can("export_share_pdf")) { MessageBox.Show("لا تملك صلاحية تصدير أو طباعة كشف الحساب."); return; }
            try
            {
                var document = new FlowDocument { FlowDirection = FlowDirection.RightToLeft, FontFamily = new FontFamily("Segoe UI"), PagePadding = new Thickness(26), ColumnWidth = 720 };
                document.Blocks.Add(new Paragraph(new Run("كشف حساب: " + _account["name"])) { FontSize = 21, FontWeight = FontWeights.Bold, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 0, 0, 7) });
                document.Blocks.Add(new Paragraph(new Run(txtAccountMeta.Text + " • الرصيد الحالي: " + txtCurrentBalance.Text + " • " + txtBalanceStatus.Text)) { FontSize = 9, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 0, 0, 10) });
                document.Blocks.Add(new Paragraph(new Run(txtPreviousBalance.Text + " • " + txtPeriodSummary.Text)) { FontSize = 9, TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 0, 0, 7) });
                var table = new Table { CellSpacing = 0, BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)), BorderThickness = new Thickness(0.75) };
                foreach (var width in new[] { 74d, 76d, 72d, 125d, 92d, 65d, 65d, 65d, 88d }) table.Columns.Add(new TableColumn { Width = new System.Windows.GridLength(width) });
                var group = new TableRowGroup(); table.RowGroups.Add(group);
                AddPrintRow(group, new[] { "التاريخ", "المرجع", "النوع", "البيان", "الحساب المقابل", "المستخدم", "مدين", "دائن", "الرصيد" }, true);
                foreach (var row in _rows)
                    AddPrintRow(group, new[] { row.Date, row.Reference, row.Type, row.Description, row.Counterpart, row.UserName, row.Debit, row.Credit, row.Balance }, false);
                document.Blocks.Add(table);
                document.Blocks.Add(new Paragraph(new Run("صدر التقرير بتاريخ " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))) { FontSize = 8, Foreground = Brushes.Gray, TextAlignment = TextAlignment.Left, Margin = new Thickness(0, 8, 0, 0) });
                var dialog = new PrintDialog();
                if (dialog.ShowDialog() == true)
                {
                    IDocumentPaginatorSource source = document;
                    dialog.PrintDocument(source.DocumentPaginator, "كشف حساب " + _account["name"]);
                }
            }
            catch (Exception ex) { MessageBox.Show("تعذرت طباعة كشف الحساب: " + ex.Message); }
        }

        private static void AddPrintRow(TableRowGroup group, string[] values, bool header)
        {
            var row = new TableRow { Background = header ? new SolidColorBrush(Color.FromRgb(226, 232, 240)) : Brushes.White };
            group.Rows.Add(row);
            foreach (var value in values)
            {
                var paragraph = new Paragraph(new Run(value ?? "")) { Margin = new Thickness(1), FontSize = header ? 8 : 7, FontWeight = header ? FontWeights.Bold : FontWeights.Normal };
                var cell = new TableCell(paragraph)
                {
                    BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                    BorderThickness = new Thickness(0.35),
                    Padding = new Thickness(3),
                    Background = header ? new SolidColorBrush(Color.FromRgb(226, 232, 240)) : Brushes.White
                };
                row.Cells.Add(cell);
            }
        }
        private void WhatsApp_Click(object sender, RoutedEventArgs e)
        {
            if (!_session.Can("send_whatsapp")) { MessageBox.Show("لا تملك صلاحية الإرسال عبر واتساب."); return; }
            var phone = _account["whatsapp"] == null ? (_account["phone"] == null ? "" : _account["phone"].ToString()) : _account["whatsapp"].ToString();
            var digits = new string(phone.Where(Char.IsDigit).ToArray());
            while (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits.Substring(2);
            var store = _workspace.ReadStore();
            var country = (string)store["whatsappCountryCode"] ?? "967";
            country = new string(country.Where(Char.IsDigit).ToArray());
            if (String.IsNullOrWhiteSpace(country)) country = "967";
            if (digits.StartsWith("0", StringComparison.Ordinal) && digits.Length >= 9) digits = digits.Substring(1);
            if (!digits.StartsWith(country, StringComparison.Ordinal) && digits.Length == 9) digits = country + digits;
            if (digits.Length < 9) { MessageBox.Show("أضف رقم هاتف صحيحاً للحساب أولاً."); return; }
            var storeName = (string)store["storeName"] ?? "المحل";
            var status = txtBalanceStatus.Text;
            var messageText = "كشف حساب من " + storeName + "\n" + (string)_account["name"] + "\n" + status + ": " + txtCurrentBalance.Text + "\nإجمالي المدين: " + txtDebitTotal.Text + "\nإجمالي الدائن: " + txtCreditTotal.Text;
            var message = Uri.EscapeDataString(messageText);
            try { Process.Start(new ProcessStartInfo("https://wa.me/" + digits + "?text=" + message) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show("تعذر فتح واتساب: " + ex.Message); }
        }
        private void AccountInvoice_Click(object sender, RoutedEventArgs e)
        {
            if (_createInvoice == null) { MessageBox.Show("إنشاء الفاتورة غير متاح من هذه النافذة."); return; }
            _createInvoice((JObject)_account.DeepClone(), this);
        }
        private void CopyBalance_Click(object sender, RoutedEventArgs e)
        {
            try { Clipboard.SetText(txtCurrentBalance.Text ?? "0"); MessageBox.Show("تم نسخ الرصيد.", "نسخ", MessageBoxButton.OK, MessageBoxImage.Information); }
            catch (Exception ex) { MessageBox.Show("تعذر نسخ الرصيد: " + ex.Message); }
        }
        private void CopyAccountNumber_Click(object sender, RoutedEventArgs e)
        {
            var value = (string)_account["accountNumber"] ?? (string)_account["code"] ?? "";
            if (String.IsNullOrWhiteSpace(value)) { MessageBox.Show("لا يوجد رقم حساب لنسخه."); return; }
            try { Clipboard.SetText(value); MessageBox.Show("تم نسخ رقم الحساب.", "نسخ", MessageBoxButton.OK, MessageBoxImage.Information); }
            catch (Exception ex) { MessageBox.Show("تعذر نسخ رقم الحساب: " + ex.Message); }
        }
        private void CopyPhone_Click(object sender, RoutedEventArgs e)
        {
            var value = (string)_account["phone"] ?? (string)_account["whatsapp"] ?? String.Empty;
            if (String.IsNullOrWhiteSpace(value)) { MessageBox.Show("لا يوجد رقم هاتف محفوظ لهذا الحساب."); return; }
            try { Clipboard.SetText(value); MessageBox.Show("تم نسخ رقم الهاتف.", "نسخ", MessageBoxButton.OK, MessageBoxImage.Information); }
            catch (Exception ex) { MessageBox.Show("تعذر نسخ رقم الهاتف: " + ex.Message); }
        }

        private void Close_Click(object sender, RoutedEventArgs e) { Close(); }

        private sealed class LedgerRow
        {
            public string Id { get; set; }
            public string InvoiceId { get; set; }
            public string TransactionType { get; set; }
            public string Date { get; set; }
            public string Reference { get; set; }
            public string Type { get; set; }
            public string Description { get; set; }
            public string Counterpart { get; set; }
            public string UserName { get; set; }
            public string Debit { get; set; }
            public string Credit { get; set; }
            public string Balance { get; set; }
            public long SortValue { get; set; }
        }
    }
}
