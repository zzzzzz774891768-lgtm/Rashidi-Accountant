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
        private IDictionary<string, JObject> _transactionsById = new Dictionary<string, JObject>(StringComparer.Ordinal);
        private IDictionary<string, JObject> _accountsById = new Dictionary<string, JObject>(StringComparer.Ordinal);
        private int _statementGeneration;
        private System.Threading.CancellationTokenSource _statementCancellation;
        private bool _saving;
        private bool _closed;
        private bool _embedded;
        private bool _loaded;
        private Action _backRequested;

        /// <summary>
        /// المالك الآمن للنوافذ الفرعية. عند التضمين لا تكون هذه النافذة معروضة،
        /// وتعيين Owner لنافذة غير معروضة يرفع InvalidOperationException وقت التشغيل.
        /// </summary>
        private Window ChildOwner
        {
            get
            {
                // الشاشة المضمَّنة لا تُعرض ككشف مستقل؛ لذلك أي نافذة فرعية تحتاج أباً حقيقياً ظاهراً.
                // أي محاولة نسبة نافذة إلى نافذة غير معروضة (أو غير محمّلة) تُفشل ShowDialog برسالة إنجليزية.
                if (!_embedded && IsLoaded && IsVisible) return this;
                if (Application.Current == null) return null;
                var main = Application.Current.MainWindow;
                if (main != null && main != this && main.IsLoaded && main.IsVisible) return main;
                foreach (Window candidate in Application.Current.Windows)
                {
                    if (candidate != null && candidate != this && candidate.IsLoaded && candidate.IsVisible) return candidate;
                }
                return null;
            }
        }

        /// <summary>يعرض نافذة فرعية بأمان: يضبط الأب فقط إذا كان صالحاً بلا استثناء.</summary>
        private bool ShowChildDialog(Window dialog)
        {
            if (dialog == null) return false;
            if (!TryAttachOwner(dialog, ChildOwner)) return false;
            return dialog.ShowDialog() == true;
        }

        private static bool TryAttachOwner(Window dialog, Window owner)
        {
            if (dialog == null)
            {
                MessageBox.Show("تعذّر تجهيز النافذة المطلوبة.", "محاسب الراشدي", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            if (owner == null) return true; // تُعرض مستقلة؛ أفضل من رسالة إنجليزية غامضة.
            try { dialog.Owner = owner; return true; }
            catch (Exception) { return true; } // تعيين الأب اختياري: لا نُفشل العملية بسببه.
        }

        /// <summary>
        /// يحوّل نافذة كشف الحساب إلى منطقة كاملة داخل الشاشة الرئيسية بدل نافذة منفصلة.
        /// يُستدعى قبل العرض فقط: Content يصبح الصفحة نفسها وزر «رجوع» يعود للسجل.
        /// </summary>
        public ContentControl ActivateEmbedded(Action backRequested)
        {
            _embedded = true;
            _backRequested = backRequested;
            WindowStyle = WindowStyle.None;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            Background = Brushes.Transparent;
            var host = new ContentControl { Content = Content, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
            Content = null;
            return host;
        }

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
            Closing += (s, e) => { if (_saving) e.Cancel = true; };
            Closed += (s, e) =>
            {
                _closed = true;
                if (_statementCancellation != null) { try { _statementCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            };
            LoadStatement();
            _loaded = true;
        }

        private async void LoadStatement()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(LoadStatement));
                return;
            }
            if (_statementCancellation != null)
            {
                try { _statementCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
            }
            var cancellation = new System.Threading.CancellationTokenSource();
            _statementCancellation = cancellation;
            var generation = ++_statementGeneration;
            var typeItem = cmbLedgerType.SelectedItem as ComboBoxItem;
            var request = new LedgerLoadRequest
            {
                FromDate = SelectedDateFilter(dpFromDate),
                ToDate = SelectedDateFilter(dpToDate),
                Search = (txtLedgerSearch.Text ?? String.Empty).Trim(),
                TypeFilter = typeItem == null || typeItem.Tag == null ? "all" : Convert.ToString(typeItem.Tag),
                // Capture the mutable account on the dispatcher; the worker only reads this clone.
                AccountSnapshot = (JObject)_account.DeepClone()
            };
            try
            {
                var result = await System.Threading.Tasks.Task.Run(
                    () => BuildStatementSnapshot(request, cancellation.Token), cancellation.Token);
                if (_closed || generation != _statementGeneration || cancellation.IsCancellationRequested) return;
                ApplyStatementSnapshot(result);
            }
            catch (OperationCanceledException cancelError) { System.Diagnostics.Trace.TraceInformation("Account detail load cancelled: " + cancelError.Message); }
            catch (Exception ex)
            {
                if (!_closed && generation == _statementGeneration)
                    ErrorReporter.ReportOperational("تعذر تحميل كشف الحساب", ex,
                        "تعذر تحميل حركات الحساب. لم يتم تغيير أي سجل؛ أعد فتح الكشف أو قلل الفترة المحددة.");
            }
            finally
            {
                if (Object.ReferenceEquals(_statementCancellation, cancellation)) _statementCancellation = null;
                cancellation.Dispose();
            }
        }

        private LedgerLoadResult BuildStatementSnapshot(LedgerLoadRequest request, System.Threading.CancellationToken cancellationToken)
        {
            var accountSnapshot = request.AccountSnapshot;
            if (accountSnapshot == null) throw new InvalidOperationException("لقطة الحساب غير متاحة لتحميل كشف الحساب.");
            var workspaceSnapshot = _workspace.ReadWorkspaceSnapshot("accounts", "invoices", "transactions");
            var accounts = workspaceSnapshot.Collections["accounts"];
            var invoices = workspaceSnapshot.Collections["invoices"];
            var storeSnapshot = workspaceSnapshot.Store ?? new JObject();
            var annualClosings = storeSnapshot["annualClosings"] as JArray;
            var accountsById = accounts.Where(a => !String.IsNullOrWhiteSpace((string)a["id"]))
                .GroupBy(a => (string)a["id"], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var invoiceStatus = invoices
                .Where(i => !String.IsNullOrWhiteSpace((string)i["id"]))
                .GroupBy(i => (string)i["id"], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var transactions = workspaceSnapshot.Collections["transactions"]
                .Where(t => !MoneyMath.B(t, "isDeleted") && (MoneyMath.B(accountSnapshot, "isArchived") || !MoneyMath.B(t, "isArchived")) &&
                    String.IsNullOrWhiteSpace((string)t["annualClosingId"]) && !MoneyMath.B(t, "openingBalanceAlreadyCarriedForward") &&
                    !DoubleEntryAndBalanceEngine.IsOpeningBalanceAlreadyCarriedForward(t, storeSnapshot, annualClosings?.OfType<JObject>()))
                .Where(t =>
                {
                    var invoiceId = (string)t["invoiceId"] ?? "";
                    if (invoiceId.Length == 0) return true;
                    JObject invoice;
                    return !invoiceStatus.TryGetValue(invoiceId, out invoice) || (!MoneyMath.B(invoice, "isDeleted") && !String.Equals((string)invoice["status"], "deleted", StringComparison.OrdinalIgnoreCase) && (MoneyMath.B(accountSnapshot, "isArchived") || !MoneyMath.B(invoice, "isArchived")));
                })
                .OrderBy(TransactionSortKey).ToList();
            cancellationToken.ThrowIfCancellationRequested();
            var id = (string)accountSnapshot["id"] ?? "";
            var explicitOpening = transactions.Any(tx => IsOpeningForAccount(tx, id));
            var running = explicitOpening ? 0d : MoneyMath.D(accountSnapshot, "openingBalance");
            var fromDate = request.FromDate ?? String.Empty;
            var toDate = request.ToDate ?? String.Empty;
            if (fromDate.Length > 0 && toDate.Length > 0 && String.CompareOrdinal(fromDate, toDate) > 0)
            {
                var swap = fromDate; fromDate = toDate; toDate = swap;
            }
            var periodOpening = running;
            var visibleRows = new List<LedgerRow>();
            double lahuTotal = 0d, alayhTotal = 0d;
            var processed = 0;
            foreach (var tx in transactions)
            {
                if ((processed++ & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
                var date = ServiceDailyInvoiceEngine.NormalizeDate((string)tx["date"]);
                if (String.IsNullOrWhiteSpace(date))
                {
                    if (fromDate.Length > 0 || toDate.Length > 0) continue;
                    date = "—";
                }
                var lines = (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(line => String.Equals((string)line["accountId"], id, StringComparison.Ordinal)).ToList();
                if (lines.Count == 0) continue;
                var inverted = DoubleEntryAndBalanceEngine.IsInvertedDebitPartyTransaction(tx, accountsById);
                var delta = lines.Sum(line => DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(accountSnapshot, tx, MoneyMath.D(line, "debit"), MoneyMath.D(line, "credit"), inverted));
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
                var acctCatFilter = ((string)accountSnapshot["category"] ?? "").Trim().ToLowerInvariant();
                var invertFilter = acctCatFilter == "bank" || acctCatFilter == "wallet" || acctCatFilter == "expense" || acctCatFilter == "daily_expense";
                if (!MatchesLedgerType(request.TypeFilter, txType, invoiceId, invoiceStatus, invertFilter ? -delta : delta)) continue;
                var searchText = String.Join(" ", new[] { txReference, txType, description, date, invoiceId, userName, counterpartNames });
                if (!String.IsNullOrWhiteSpace(request.Search) && searchText.IndexOf(request.Search, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var acctCat = ((string)accountSnapshot["category"] ?? "").Trim().ToLowerInvariant();
                var invertColumns = acctCat == "bank" || acctCat == "wallet" || acctCat == "expense" || acctCat == "daily_expense";
                var lahuVal = invertColumns ? Math.Max(0d, -delta) : Math.Max(0d, delta);
                var alayhVal = invertColumns ? Math.Max(0d, delta) : Math.Max(0d, -delta);
                lahuTotal += lahuVal;
                alayhTotal += alayhVal;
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
                    Lahu = Format(lahuVal), Alayh = Format(alayhVal), Balance = Format(running),
                    BalanceValue = running, BalanceStatus = AccountBalanceStatus(accountSnapshot, running),
                    SortValue = TransactionSortKey(tx)
                });
            }
            cancellationToken.ThrowIfCancellationRequested();
            var resultRows = new List<LedgerRow>();
            if (fromDate.Length > 0)
            {
                resultRows.Add(new LedgerRow { Id = "__previous__", Date = "قبل " + fromDate, Reference = "—", Type = "رصيد سابق / منقول", Description = "الرصيد المرحّل من جميع الحركات السابقة للفترة", Lahu = "—", Alayh = "—", Balance = Format(periodOpening), BalanceValue = periodOpening, BalanceStatus = AccountBalanceStatus(accountSnapshot, periodOpening), SortValue = 0 });
            }
            else if (!explicitOpening && Math.Abs(MoneyMath.D(accountSnapshot, "openingBalance")) > 0.005d)
            {
                resultRows.Add(new LedgerRow { Id = "__opening__", Date = "—", Reference = "OPENING", Type = "رصيد افتتاحي", Description = "الرصيد الافتتاحي المسجل على الحساب", Lahu = "—", Alayh = "—", Balance = Format(periodOpening), BalanceValue = periodOpening, BalanceStatus = AccountBalanceStatus(accountSnapshot, periodOpening), SortValue = 0 });
            }
            resultRows.AddRange(visibleRows);
            var currentBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, transactions,
                MoneyMath.B(accountSnapshot, "isArchived"), invoices, storeSnapshot, annualClosings?.OfType<JObject>());
            double fullBalance;
            if (!currentBalances.TryGetValue(id, out fullBalance)) fullBalance = running;
            var fullBalanceStatus = AccountBalanceStatus(accountSnapshot, fullBalance);
            cancellationToken.ThrowIfCancellationRequested();
            return new LedgerLoadResult
            {
                Rows = resultRows, VisibleCount = visibleRows.Count, LahuTotal = lahuTotal, AlayhTotal = alayhTotal,
                PeriodOpening = periodOpening, FullBalance = fullBalance, FullBalanceStatus = fullBalanceStatus,
                TransactionsById = transactions.Where(t => !String.IsNullOrWhiteSpace((string)t["id"]))
                    .GroupBy(t => (string)t["id"], StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal),
                AccountsById = accountsById
            };
        }

        private void ApplyStatementSnapshot(LedgerLoadResult result)
        {
            if (result == null) return;
            _rows = result.Rows ?? new List<LedgerRow>();
            _transactionsById = result.TransactionsById ?? new Dictionary<string, JObject>(StringComparer.Ordinal);
            _accountsById = result.AccountsById ?? new Dictionary<string, JObject>(StringComparer.Ordinal);
            gridLedger.ItemsSource = _rows;
            if (txtEmptyLedger != null) txtEmptyLedger.Visibility = result.VisibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
            txtAccountName.Text = (string)_account["name"] ?? "حساب";
            // سطر تعريفي متوسط الطول: المهم فقط، وبيانات الاتصال في لمح البصر.
            var metaParts = new List<string>();
            var categoryLabel = First(_account, "category");
            metaParts.Add(CategoryLabel(categoryLabel));
            if (!String.IsNullOrWhiteSpace(First(_account, "phone"))) metaParts.Add("هاتف " + First(_account, "phone"));
            if (!String.IsNullOrWhiteSpace(First(_account, "accountNumber"))) metaParts.Add("حساب " + First(_account, "accountNumber"));
            if (!String.IsNullOrWhiteSpace(First(_account, "code"))) metaParts.Add("كود " + First(_account, "code"));
            if (!String.IsNullOrWhiteSpace(First(_account, "address"))) metaParts.Add(First(_account, "address"));
            txtAccountMeta.Text = String.Join("   •   ", metaParts);
            txtCurrentBalance.Text = Format(result.FullBalance);
            txtBalanceStatus.Text = result.FullBalanceStatus ?? AccountBalanceStatus(_account, result.FullBalance);
            txtAccountStatusPill.Text = MoneyMath.B(_account, "isArchived") ? "حساب مؤرشف" : "حساب نشط";
            txtPeriodDebit.Text = Format(result.LahuTotal);
            txtPeriodCredit.Text = Format(result.AlayhTotal);
            // الصافي = عليه − له: موجب يعني مبلغاً مستحقاً على الحساب، سالب يعني له.
            var periodNet = result.AlayhTotal - result.LahuTotal;
            txtPeriodNet.Text = Format(Math.Abs(periodNet));
            var netCat = ((string)_account["category"] ?? "").Trim().ToLowerInvariant();
            var isBankWalletNet = netCat == "bank" || netCat == "wallet";
            txtPeriodNet.Foreground = Math.Abs(periodNet) < 0.005d
                ? new SolidColorBrush(Color.FromRgb(0x4A, 0x37, 0x08))
                : isBankWalletNet
                    ? (periodNet > 0 ? new SolidColorBrush(Color.FromRgb(0x0E, 0x7A, 0x54)) : new SolidColorBrush(Color.FromRgb(0xAE, 0x21, 0x18)))
                    : (periodNet > 0 ? new SolidColorBrush(Color.FromRgb(0xAE, 0x21, 0x18)) : new SolidColorBrush(Color.FromRgb(0x0E, 0x7A, 0x54)));
            txtNetStatus.Text = Math.Abs(periodNet) < 0.005d ? "متزن" : isBankWalletNet ? (periodNet > 0 ? "زيادة" : "نقص") : (periodNet > 0 ? "عليه" : "له");
            txtNetStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x1C, 0x14, 0x08));
            txtCreditLimit.Text = Format(MoneyMath.D(_account, "creditLimit"));
            txtDueDays.Text = MoneyMath.D(_account, "dueDays").ToString("0", CultureInfo.InvariantCulture) + " يوم";
            var isCustomer = String.Equals((string)_account["category"], "customer", StringComparison.OrdinalIgnoreCase) || String.Equals((string)_account["category"], "customers", StringComparison.OrdinalIgnoreCase);
            var creditLimit = MoneyMath.D(_account, "creditLimit");
            var creditLimitEnabled = _account["creditLimitEnabled"] == null ? creditLimit > 0.005d : MoneyMath.B(_account, "creditLimitEnabled");
            var customerDebt = Math.Max(0d, -result.FullBalance);
            var exceededCreditLimit = isCustomer && creditLimitEnabled && creditLimit > 0.005d && customerDebt > creditLimit + 0.005d;
            txtCreditWarningBox.Visibility = exceededCreditLimit ? Visibility.Visible : Visibility.Collapsed;
            if (exceededCreditLimit) txtCreditWarning.Text = "تنبيه: المبلغ المستحق لنا على العميل " + Format(customerDebt) + " تجاوز حد التعامل المحدد " + Format(creditLimit) + " بمقدار " + Format(customerDebt - creditLimit) + ".";
            txtPreviousBalance.Text = "الرصيد السابق: " + Format(result.PeriodOpening);
            if (txtRowCount != null) txtRowCount.Text = result.VisibleCount.ToString("N0", CultureInfo.InvariantCulture) + " حركة";
            var endingBalance = result.Rows.Count > 0 ? result.Rows[result.Rows.Count - 1].BalanceValue : result.PeriodOpening;
            txtPeriodSummary.Text = "الحركات: " + result.VisibleCount.ToString("N0", CultureInfo.InvariantCulture) + " • له: " + Format(result.LahuTotal) + " • عليه: " + Format(result.AlayhTotal) + " • الرصيد الختامي: " + Format(endingBalance);
            var isArchived = MoneyMath.B(_account, "isArchived");
            btnArchiveAccount.Visibility = isArchived ? Visibility.Collapsed : Visibility.Visible;
            btnRestoreAccount.Visibility = isArchived ? Visibility.Visible : Visibility.Collapsed;
            var canManage = _session.Can("manage_accounts") || (new[] { "cashbox", "bank", "wallet" }.Contains((string)_account["category"]) && _session.Can("manage_cashboxes"));
            btnArchiveAccount.IsEnabled = canManage;
            btnRestoreAccount.IsEnabled = canManage;
            btnDeleteAccount.IsEnabled = CanManageAccount();
            btnDeleteAccount.Visibility = isArchived ? Visibility.Collapsed : Visibility.Visible;
            var category = (string)_account["category"] ?? "";
            btnAccountInvoice.Visibility = category == "customer" || category == "customers" || category == "supplier" || category == "suppliers" ? Visibility.Visible : Visibility.Collapsed;
            btnAccountInvoice.IsEnabled = _createInvoice != null && !isArchived && ((category == "customer" || category == "customers") ? _session.Can("create_sales") : ((category == "supplier" || category == "suppliers") && _session.Can("create_purchases")));
            btnVoucher.IsEnabled = CanAddTransactionForAccount(category, (string)_account["nature"]);
            btnManualJournal.IsEnabled = _session.Can("manage_accounts");
            btnEditAccount.IsEnabled = (_session.Can("manage_accounts") || ((category == "cashbox" || category == "bank" || category == "wallet") && _session.Can("manage_cashboxes"))) && !isArchived;
            btnWhatsApp.IsEnabled = _session.Can("send_whatsapp") && (!String.IsNullOrWhiteSpace((string)_account["phone"]) || !String.IsNullOrWhiteSpace((string)_account["whatsapp"]));
            btnPrintLedger.IsEnabled = _session.Can("export_share_pdf");
            btnExportPdf.IsEnabled = _session.Can("export_share_pdf");
        }

        private sealed class LedgerLoadRequest
        {
            public string FromDate;
            public string ToDate;
            public string Search;
            public string TypeFilter;
            public JObject AccountSnapshot;
        }

        private sealed class LedgerLoadResult
        {
            public List<LedgerRow> Rows;
            public int VisibleCount;
            public double LahuTotal;
            public double AlayhTotal;
            public double PeriodOpening;
            public double FullBalance;
            public string FullBalanceStatus;
            public IDictionary<string, JObject> TransactionsById;
            public IDictionary<string, JObject> AccountsById;
        }

        /// <summary>اسم التصنيف بالعربية بدل رمزه الإنجليزي.</summary>
        private static string CategoryLabel(string category)
        {
            switch ((category ?? String.Empty).Trim().ToLowerInvariant())
            {
                case "customer": return "عميل";
                case "supplier": return "مورد";
                case "cashbox": return "صندوق نقدي";
                case "bank": return "بنك";
                case "wallet": return "محفظة إلكترونية";
                case "capital": return "رأس المال";
                case "drawings": return "مسحوبات";
                case "expense": return "مصروفات تشغيلية";
                case "daily_expense": return "مصروفات يومية";
                case "revenue": return "إيرادات";
                case "": return "حساب";
                default: return category;
            }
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

        /// <summary>تاريخ مختار من التقويم بصيغة موحّدة، أو فراغ عند عدم الاختيار.</summary>
        private static string SelectedDateFilter(DatePicker picker)
        {
            if (picker == null || picker.SelectedDate == null) return String.Empty;
            return picker.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        /// <summary>تغيير أحد التاريخين يعيد تحميل الكشف مباشرة بلا زر إضافي.</summary>
        private void DateFilter_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded) return;
            try { LoadStatement(); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تصفية كشف الحساب بالتاريخ", ex, "تعذّر تحديث الكشف بالتاريخ المحدد. جرّب تاريخاً آخر."); }
        }

        private static string NormalizeDateFilter(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return "";
            DateTime parsed;
            if (!DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                throw new InvalidOperationException("أدخل التاريخ بصيغة YYYY-MM-DD أو اتركه فارغاً.");
            return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        private static bool MatchesLedgerType(string selected, string type, string invoiceId, IDictionary<string, JObject> invoices, double signedMovement)
        {
            selected = String.IsNullOrWhiteSpace(selected) ? "all" : selected;
            if (selected == "all") return true;
            var normalized = (type ?? "").ToLowerInvariant();
            if (selected == "alayh_only") return signedMovement < -0.005d;
            if (selected == "lahu_only") return signedMovement > 0.005d;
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
            var category = ((string)account["category"] ?? "").Trim().ToLowerInvariant();
            if (category == "bank" || category == "wallet")
                return Math.Abs(balance) < 0.005d ? "متزن" : balance > 0 ? "رصيد متاح" : "رصيد سالب";
            if (category == "expense" || category == "daily_expense")
                return DoubleEntryAndBalanceEngine.BalanceStatus(-balance);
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
                JObject transaction;
                if (row == null || row.Id.StartsWith("__", StringComparison.Ordinal) || !_transactionsById.TryGetValue(row.Id, out transaction)) transaction = null;
                var lineCount = transaction == null ? 0 : (transaction["lines"] as JArray ?? new JArray()).Count;
                var manual = transaction != null && String.Equals((string)transaction["type"], "manual_journal", StringComparison.OrdinalIgnoreCase) && String.IsNullOrWhiteSpace((string)transaction["invoiceId"]) && String.IsNullOrWhiteSpace((string)transaction["dailyClosingId"]) && lineCount >= 2;
                var partyAccount = FindEditablePartyAccount(transaction);
                var partyVoucher = partyAccount != null && lineCount == 2;
                var canManualEdit = manual && lineCount == 2 && _session.Can("manage_accounts");
                var canManualDelete = manual && _session.Can("manage_accounts");
                var canPartyEdit = partyVoucher && CanAddTransactionForAccount((string)partyAccount["category"], (string)partyAccount["nature"]);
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
            _openInvoice(row.InvoiceId, ChildOwner);
        }

        private async void LedgerAction_Click(object sender, RoutedEventArgs e)
        {
            var item = sender as MenuItem;
            var row = gridLedger.SelectedItem as LedgerRow;
            if (item == null || row == null || row.Id.StartsWith("__", StringComparison.Ordinal)) return;
            if (!String.IsNullOrWhiteSpace(row.InvoiceId))
            {
                if (String.Equals(Convert.ToString(item.Tag), "open", StringComparison.Ordinal) && _openInvoice != null)
                {
                    _openInvoice(row.InvoiceId, ChildOwner);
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
            JObject transaction;
            if (!_transactionsById.TryGetValue(row.Id, out transaction) || transaction == null) return;
            var isManual = String.Equals((string)transaction["type"], "manual_journal", StringComparison.OrdinalIgnoreCase);
            var partyAccount = FindEditablePartyAccount(transaction);
            var isPartyVoucher = partyAccount != null && (transaction["lines"] as JArray ?? new JArray()).Count == 2;
            if (!isManual && !isPartyVoucher)
            {
                MessageBox.Show("هذه الحركة مرتبطة بمصدر آخر أو لا تتوفر بيانات طرفيها؛ يجب تعديلها من شاشة المصدر.", "حركة محمية", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (isManual && !_session.Can("manage_accounts")) { MessageBox.Show("لا تملك صلاحية تعديل أو حذف القيود."); return; }
            if (isPartyVoucher && !CanAddTransactionForAccount((string)partyAccount["category"], (string)partyAccount["nature"])) { MessageBox.Show("لا تملك صلاحية تعديل أو حذف سند هذا الحساب."); return; }
            if (String.Equals(Convert.ToString(item.Tag), "edit", StringComparison.Ordinal))
            {
                if (isManual && (transaction["lines"] as JArray ?? new JArray()).Count != 2)
                {
                    MessageBox.Show("هذا قيد مركب متعدد الأطراف. محرر الحسابات الحالي يدعم تعديل القيد البسيط ذي الطرفين فقط؛ لم تُجرَ أي تغييرات.", "قيد مركب", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                try
                {
                    Window editor = isManual
                        ? new ManualJournalWindow(_workspace, _session, transaction)
                        : (Window)new PartyVoucherWindow(_workspace, partyAccount, _session.Name, _session.Uid, transaction);
                    if (ShowChildDialog(editor)) { LoadStatement(); if (_changed != null) _changed(); }
                }
                catch (Exception ex)
                {
                    Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعديل حركة مالية", ex,
                        "تعذّر تعديل هذه الحركة. إن كانت مرتبطة بفاتورة فيجب تعديلها من شاشة الفاتورة.");
                }
            }
            else
            {
                if (_saving || _closed) return;
                if (MessageBox.Show("سيتم حذف طرفي القيد المزدوج منطقياً وإعادة احتساب أرصدة الحسابات. هل تريد المتابعة؟", "حذف حركة مالية", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                _saving = true;
                try { await _workspace.DeleteManualTransactionAsync(row.Id); if (_closed || !IsLoaded) return; LoadStatement(); if (_changed != null) _changed(); }
                catch (Exception ex)
                {
                    Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("حذف حركة مالية", ex,
                        "تعذّر حذف هذه الحركة. لم تُجرَ أي تغييرات على بياناتك.");
                }
                finally { _saving = false; }
            }
        }

        private void ApplyFilters_Click(object sender, RoutedEventArgs e)
        {
            try { LoadStatement(); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تحقق من نطاق التاريخ", ex, "تعذّرت العملية: تحقق من نطاق التاريخ. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void ArchiveAccount_Click(object sender, RoutedEventArgs e)
        {
            if (_saving || _closed) return;
            if (!CanManageAccount()) { MessageBox.Show("لا تملك صلاحية أرشفة هذا الحساب."); return; }
            var balanceText = txtCurrentBalance.Text ?? "0.00";
            if (MessageBox.Show("الحساب: " + (string)_account["name"] + "\nالرقم: " + ((string)_account["accountNumber"] ?? (string)_account["code"] ?? "—") + "\nالرصيد الحالي: " + balanceText + "\nسيُخفى من القوائم النشطة مع الاحتفاظ بكشفه وفواتيره التاريخية. هل تريد الأرشفة؟", "أرشفة الحساب", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _saving = true;
            try { await _workspace.ArchiveAccountAsync((string)_account["id"]); if (_closed || !IsLoaded) return; if (_changed != null) _changed(); CloseOrBack(); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر أرشفة الحساب", ex, "تعذر أرشفة الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            finally { _saving = false; }
        }

        private async void RestoreAccount_Click(object sender, RoutedEventArgs e)
        {
            if (_saving || _closed) return;
            if (!CanManageAccount()) { MessageBox.Show("لا تملك صلاحية استعادة هذا الحساب."); return; }
            _saving = true;
            try { await _workspace.RestoreAccountAsync((string)_account["id"]); if (_closed || !IsLoaded) return; if (_changed != null) _changed(); CloseOrBack(); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر استعادة الحساب", ex, "تعذر استعادة الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            finally { _saving = false; }
        }

        private async void DeleteAccount_Click(object sender, RoutedEventArgs e)
        {
            if (_saving || _closed) return;
            if (!CanManageAccount()) { MessageBox.Show("لا تملك صلاحية حذف هذا الحساب."); return; }
            if (MessageBox.Show("الحساب: " + (string)_account["name"] + "\nالرقم: " + ((string)_account["accountNumber"] ?? (string)_account["code"] ?? "—") + "\nالرصيد: " + txtCurrentBalance.Text + "\nلن يُحذف إلا إذا كان بلا حركات أو فواتير ورصيده صفري. سيبقى الحذف منطقياً فقط. هل تريد المتابعة؟", "حذف الحساب", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            _saving = true;
            try { await _workspace.DeleteUnusedAccountAsync((string)_account["id"]); if (_closed || !IsLoaded) return; if (_changed != null) _changed(); CloseOrBack(); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف الحساب", ex, "تعذر حذف الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            finally { _saving = false; }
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
            JObject account;
            return _accountsById.TryGetValue(partyId, out account) && account != null &&
                !MoneyMath.B(account, "isDeleted") && !MoneyMath.B(account, "isArchived") &&
                (account["active"] == null || MoneyMath.B(account, "active")) ? account : null;
        }

        private bool CanAddTransactionForAccount(string category, string nature)
        {
            category = (category ?? String.Empty).Trim().ToLowerInvariant();
            // مطابقة الأندرويد (recordPartyLahuAlayhTransaction).
            if (category == "cashbox" || category == "bank" || category == "wallet") return _session.Can("manage_cashboxes") && _session.Can("add_payments");
            if (category == "capital" || category == "drawings" || category == "capital_drawings") return (_session != null && (_session.IsLocal || (_session.IsOwner && !_session.IsSubUser)));
            if (category == "expense" || category == "daily_expense") return _session.Can("manage_expenses");
            if (category == "customer" || category == "customers" || category == "supplier" || category == "suppliers") return _session.Can("add_payments");
            return (_session != null && (_session.IsLocal || (_session.IsOwner && !_session.IsSubUser))) || (!String.Equals(nature, "credit", StringComparison.OrdinalIgnoreCase) && _session.Can("add_payments") && _session.Can("manage_accounts"));
        }

        private void Voucher_Click(object sender, RoutedEventArgs e)
        {
            var category = (string)_account["category"] ?? "";
            if (!CanAddTransactionForAccount(category, (string)_account["nature"]))
            { MessageBox.Show("لا تملك صلاحية تسجيل سند لهذا الحساب."); return; }
            try
            {
                var editor = new PartyVoucherWindow(_workspace, _account, _session.Name, _session.Uid);
                if (ShowChildDialog(editor)) { LoadStatement(); if (_changed != null) _changed(); }
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("سند قبض / صرف", ex,
                    "تعذّر فتح سند القبض/الصرف لهذا الحساب. تأكد من وجود حساب صندوق نشط، ثم أعد المحاولة.");
            }
        }

        private void ManualJournal_Click(object sender, RoutedEventArgs e)
        {
            if (!_session.Can("manage_accounts")) { MessageBox.Show("لا تملك صلاحية إنشاء القيود."); return; }
            try
            {
                var editor = new ManualJournalWindow(_workspace, _session);
                if (ShowChildDialog(editor)) { LoadStatement(); if (_changed != null) _changed(); }
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("قيد محاسبي", ex,
                    "تعذّر فتح نافذة القيد المحاسبي. تحقق من صلاحياتك ثم أعد المحاولة.");
            }
        }

        private void Edit_Click(object sender, RoutedEventArgs e)
        {
            var category = (string)_account["category"] ?? "";
            if (!_session.Can("manage_accounts") && !((category == "cashbox" || category == "bank" || category == "wallet") && _session.Can("manage_cashboxes")))
            { MessageBox.Show("لا تملك صلاحية تعديل هذا الحساب."); return; }
            try
            {
                var editor = new AccountEditorWindow(_workspace, _account);
                if (!ShowChildDialog(editor) || editor.Account == null) return;
                _account.RemoveAll();
                foreach (var property in editor.Account.Properties()) _account.Add(property.Name, property.Value == null ? JValue.CreateNull() : property.Value.DeepClone());
                LoadStatement();
                if (_changed != null) _changed();
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعديل حساب", ex,
                    "تعذّر فتح أو حفظ تعديل الحساب. لم يتغيّر أي شيء في بياناتك.");
            }
        }


        private void ExportPdf_Click(object sender, RoutedEventArgs e)
        {
            if (!_session.Can("export_share_pdf")) { MessageBox.Show("لا تملك صلاحية تصدير كشف الحساب إلى PDF."); return; }
            ShowLedgerDocumentPreview();
        }

        private void Print_Click(object sender, RoutedEventArgs e)
        {
            if (!_session.Can("export_share_pdf")) { MessageBox.Show("لا تملك صلاحية تصدير أو طباعة كشف الحساب."); return; }
            ShowLedgerDocumentPreview();
        }

        private void ShowLedgerDocumentPreview()
        {
            try
            {
                var store = _workspace.ReadStore() ?? new JObject();
                var storeName = First(store, "name", "storeName");
                if (String.IsNullOrWhiteSpace(storeName)) storeName = "محاسب الراشدي";
                var accountName = (string)_account["name"] ?? "حساب";
                var invalid = Path.GetInvalidFileNameChars();
                var safeName = new string(("كشف_حساب_" + accountName).Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
                if (safeName.Length > 90) safeName = safeName.Substring(0, 90);
                var accountCategory = (string)_account["category"] ?? String.Empty;
                var isBankWallet = String.Equals(accountCategory, "bank", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(accountCategory, "wallet", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(accountCategory, "expense", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(accountCategory, "daily_expense", StringComparison.OrdinalIgnoreCase);
                var pdfRows = _rows.Select((row, index) => new PdfExportService.StatementRow
                {
                    Number = (index + 1).ToString(CultureInfo.InvariantCulture),
                    Date = row.Date, Reference = row.Reference, Type = row.Type, Description = row.Description,
                    Counterpart = row.Counterpart, UserName = row.UserName, Lahu = row.Lahu, Alayh = row.Alayh,
                    Balance = Format(Math.Abs(row.BalanceValue)), BalanceStatus = row.BalanceStatus
                }).ToList();
                var headers = new List<string> { "م", "التاريخ", "البيان / التفاصيل", isBankWallet ? "لـه (-)" : "لـه (+)", isBankWallet ? "عليـه (+)" : "عليـه (-)", "الرصيد" };
                var previewRows = pdfRows.Select(row => (IList<string>)new List<string>
                {
                    row.Number, row.Date, row.Description, row.Lahu, row.Alayh,
                    row.Balance + (String.IsNullOrWhiteSpace(row.BalanceStatus) ? String.Empty : " (" + row.BalanceStatus + ")")
                }).ToList();
                var currency = First(store, "currencySymbol", "currency", "currencyCode");
                if (String.IsNullOrWhiteSpace(currency)) currency = "ر.ي";
                var periodFrom = dpFromDate == null || dpFromDate.SelectedDate == null ? "البداية" : dpFromDate.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var periodTo = dpToDate == null || dpToDate.SelectedDate == null ? "حتى الآن" : dpToDate.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var showBalanceOnPrint = store["showRemainingBalanceOnPrint"] == null || MoneyMath.B(store, "showRemainingBalanceOnPrint");
                var safeSummaryText = txtPeriodSummary.Text ?? String.Empty;
                if (!showBalanceOnPrint)
                {
                    var cut = safeSummaryText.IndexOf(" • الرصيد الختامي:", StringComparison.Ordinal);
                    if (cut >= 0) safeSummaryText = safeSummaryText.Substring(0, cut);
                }
                var periodLabel = "الفترة: من " + periodFrom + " إلى " + periodTo + " • " + safeSummaryText;
                var summary = showBalanceOnPrint
                    ? txtPreviousBalance.Text + " • " + periodLabel + " • الرصيد الحالي: " + txtCurrentBalance.Text + " " + currency + " • " + txtBalanceStatus.Text
                    : periodLabel;
                // تُنسخ نصوص الشاشة هنا: الحفظ يعمل على خيط آخر ولا يُسمح له بقراءة عناصر الواجهة.
                var accountMeta = txtAccountMeta.Text;
                var previousBalance = txtPreviousBalance.Text;
                var currentBalance = txtCurrentBalance.Text;
                var balanceStatus = txtBalanceStatus.Text;
                var userName = _session.Name;
                PdfDocumentPreviewWindow.ShowPreview(this, "كشف حساب: " + accountName, txtAccountMeta.Text, summary, headers, previewRows,
                    safeName + "_" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".pdf", path =>
                    {
                        PdfExportService.ExportAccountStatement(path, storeName, First(store, "address"), First(store, "phone"),
                            accountName, accountCategory, accountMeta, periodLabel, previousBalance, currentBalance,
                            balanceStatus, currency, userName, pdfRows, store);
                    }, store);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تجهيز معاينة كشف الحساب", ex, "تعذر تجهيز معاينة كشف الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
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
            var messageText = "كشف حساب من " + storeName + "\n" + (string)_account["name"] + "\n" + status + ": " + txtCurrentBalance.Text + "\nإجمالي له: " + txtPeriodDebit.Text + "\nإجمالي عليه: " + txtPeriodCredit.Text;
            var message = Uri.EscapeDataString(messageText);
            try { using (var launched = Process.Start(new ProcessStartInfo("https://wa.me/" + digits + "?text=" + message) { UseShellExecute = true })) { if (launched == null) throw new InvalidOperationException("تعذر فتح رابط واتساب."); } }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر فتح واتساب", ex, "تعذر فتح واتساب. لم يتغيّر أي شيء في بياناتك."); }
        }
        private void AccountInvoice_Click(object sender, RoutedEventArgs e)
        {
            if (!btnAccountInvoice.IsEnabled) return;
            if (_createInvoice == null) { MessageBox.Show("إنشاء الفاتورة غير متاح من هذه النافذة."); return; }
            _createInvoice((JObject)_account.DeepClone(), ChildOwner);
        }
        private void CopyBalance_Click(object sender, RoutedEventArgs e)
        {
            try { Clipboard.SetText(txtCurrentBalance.Text ?? "0"); MessageBox.Show("تم نسخ الرصيد.", "نسخ", MessageBoxButton.OK, MessageBoxImage.Information); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر نسخ الرصيد", ex, "تعذر نسخ الرصيد. لم يتغيّر أي شيء في بياناتك."); }
        }
        private void CopyAccountNumber_Click(object sender, RoutedEventArgs e)
        {
            var value = (string)_account["accountNumber"] ?? (string)_account["code"] ?? "";
            if (String.IsNullOrWhiteSpace(value)) { MessageBox.Show("لا يوجد رقم حساب لنسخه."); return; }
            try { Clipboard.SetText(value); MessageBox.Show("تم نسخ رقم الحساب.", "نسخ", MessageBoxButton.OK, MessageBoxImage.Information); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر نسخ رقم الحساب", ex, "تعذر نسخ رقم الحساب. لم يتغيّر أي شيء في بياناتك."); }
        }
        private void CopyPhone_Click(object sender, RoutedEventArgs e)
        {
            var value = (string)_account["phone"] ?? (string)_account["whatsapp"] ?? String.Empty;
            if (String.IsNullOrWhiteSpace(value)) { MessageBox.Show("لا يوجد رقم هاتف محفوظ لهذا الحساب."); return; }
            try { Clipboard.SetText(value); MessageBox.Show("تم نسخ رقم الهاتف.", "نسخ", MessageBoxButton.OK, MessageBoxImage.Information); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر نسخ رقم الهاتف", ex, "تعذر نسخ رقم الهاتف. لم يتغيّر أي شيء في بياناتك."); }
        }

        private void CloseOrBack()
        {
            if (_statementCancellation != null) { try { _statementCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            if (_embedded)
            {
                if (_backRequested != null) _backRequested();
                return;
            }
            if (!_closed) Close();
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            CloseOrBack();
        }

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
            public string Lahu { get; set; }
            public string Alayh { get; set; }
            public string Balance { get; set; }
            public double BalanceValue { get; set; }
            public string BalanceStatus { get; set; }
            public long SortValue { get; set; }
        }
    }
}
