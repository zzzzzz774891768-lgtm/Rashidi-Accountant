using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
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
        private List<LedgerRow> _rows = new List<LedgerRow>();

        public AccountDetailWindow(AccountingWorkspaceService workspace, JObject account, FirebaseSession session, Action changed)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _account = account == null ? throw new ArgumentNullException("account") : (JObject)account.DeepClone();
            _session = session ?? throw new ArgumentNullException("session");
            _changed = changed;
            InitializeComponent();
            LoadStatement();
        }

        private void LoadStatement()
        {
            var accounts = _workspace.ReadCollection("accounts");
            var transactions = _workspace.ReadCollection("transactions")
                .Where(t => !MoneyMath.B(t, "isDeleted") && !MoneyMath.B(t, "isArchived"))
                .OrderBy(TransactionSortKey).ToList();
            var id = _account["id"] == null ? "" : _account["id"].ToString();
            var running = MoneyMath.D(_account, "openingBalance");
            double debitTotal = 0d, creditTotal = 0d;
            _rows = new List<LedgerRow>();
            foreach (var tx in transactions)
            {
                var lines = tx["lines"] as JArray;
                if (lines == null) continue;
                var hasCustomer = lines.OfType<JObject>().Any(line =>
                {
                    var lineId = line["accountId"] == null ? "" : line["accountId"].ToString();
                    var lineAccount = accounts.FirstOrDefault(a => (string)a["id"] == lineId);
                    return lineAccount != null && ((string)lineAccount["category"] == "customer" || (string)lineAccount["category"] == "customers");
                });
                foreach (var line in lines.OfType<JObject>().Where(l => (string)l["accountId"] == id))
                {
                    var debit = MoneyMath.D(line, "debit");
                    var credit = MoneyMath.D(line, "credit");
                    var delta = DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(_account, tx, debit, credit, hasCustomer);
                    running += delta;
                    debitTotal += debit;
                    creditTotal += credit;
                    _rows.Add(new LedgerRow
                    {
                        Date = (tx["date"] == null ? "—" : tx["date"].ToString()) + " " + (tx["time"] == null ? "" : tx["time"].ToString()),
                        Reference = First(tx, "docRef", "reference", "id"),
                        Type = First(tx, "typeLabel", "type"),
                        Description = First(tx, "description", "notes"),
                        Debit = Format(debit), Credit = Format(credit), Balance = Format(running),
                        SortValue = TransactionSortKey(tx)
                    });
                }
            }
            gridLedger.ItemsSource = _rows;
            txtAccountName.Text = _account["name"] == null ? "حساب" : _account["name"].ToString();
            txtAccountMeta.Text = "الفئة: " + First(_account, "category") + "  •  الكود: " + First(_account, "code") + "  •  الهاتف: " + First(_account, "phone");
            txtCurrentBalance.Text = Format(running);
            txtBalanceStatus.Text = DoubleEntryAndBalanceEngine.BalanceStatus(running);
            txtDebitTotal.Text = Format(debitTotal);
            txtCreditTotal.Text = Format(creditTotal);
            txtCreditLimit.Text = Format(MoneyMath.D(_account, "creditLimit"));
            txtDueDays.Text = MoneyMath.D(_account, "dueDays").ToString("0", CultureInfo.InvariantCulture) + " يوم";
        }

        private static long TransactionSortKey(JObject tx)
        {
            var stamp = tx["timestamp"] == null ? 0L : MoneyMath.Safe(tx["timestamp"]);
            if (stamp > 0) return (long)stamp;
            DateTime parsed;
            if (DateTime.TryParse(tx["date"] == null ? "" : tx["date"].ToString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                return new DateTimeOffset(parsed).ToUnixTimeMilliseconds();
            return 0L;
        }
        private static string First(JObject o, params string[] names)
        {
            foreach (var name in names) if (o[name] != null && o[name].Type != JTokenType.Null && o[name].ToString().Length > 0) return o[name].ToString();
            return "—";
        }
        private static string Format(double value) { return value.ToString("N2", CultureInfo.InvariantCulture); }

        private void Voucher_Click(object sender, RoutedEventArgs e)
        {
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
            if (!_session.Can("manage_accounts"))
            { MessageBox.Show("لا تملك صلاحية تعديل الحسابات."); return; }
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

        private void Print_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var document = new FlowDocument { FlowDirection = FlowDirection.RightToLeft, FontFamily = new FontFamily("Segoe UI"), PagePadding = new Thickness(30), ColumnWidth = 720 };
                document.Blocks.Add(new Paragraph(new Run("كشف حساب: " + _account["name"])) { FontSize = 21, FontWeight = FontWeights.Bold, TextAlignment = TextAlignment.Center });
                document.Blocks.Add(new Paragraph(new Run(txtAccountMeta.Text + " • الرصيد الحالي: " + txtCurrentBalance.Text)) { FontSize = 11, TextAlignment = TextAlignment.Center });
                var table = new Table();
                foreach (var width in new[] { 105d, 110d, 90d, 190d, 70d, 70d, 90d }) table.Columns.Add(new TableColumn { Width = new System.Windows.GridLength(width) });
                var group = new TableRowGroup(); table.RowGroups.Add(group);
                AddPrintRow(group, "التاريخ", "المرجع", "النوع", "البيان", "مدين", "دائن", "الرصيد", true);
                foreach (var row in _rows) AddPrintRow(group, row.Date, row.Reference, row.Type, row.Description, row.Debit, row.Credit, row.Balance, false);
                document.Blocks.Add(table);
                var dialog = new PrintDialog(); if (dialog.ShowDialog() == true) { IDocumentPaginatorSource source = document; dialog.PrintDocument(source.DocumentPaginator, "كشف حساب " + _account["name"]); }
            }
            catch (Exception ex) { MessageBox.Show("تعذرت طباعة كشف الحساب: " + ex.Message); }
        }
        private static void AddPrintRow(TableRowGroup group, string a, string b, string c, string d, string e, string f, string g, bool header)
        {
            var row = new TableRow(); group.Rows.Add(row);
            foreach (var value in new[] { a, b, c, d, e, f, g })
            {
                var paragraph = new Paragraph(new Run(value ?? "")) { Margin = new Thickness(2), FontSize = header ? 9 : 8, FontWeight = header ? FontWeights.Bold : FontWeights.Normal };
                row.Cells.Add(new TableCell(paragraph));
            }
        }
        private void WhatsApp_Click(object sender, RoutedEventArgs e)
        {
            var phone = _account["whatsapp"] == null ? (_account["phone"] == null ? "" : _account["phone"].ToString()) : _account["whatsapp"].ToString();
            var digits = new string(phone.Where(Char.IsDigit).ToArray());
            if (digits.Length < 7) { MessageBox.Show("أضف رقم هاتف صحيحاً للحساب أولاً."); return; }
            var message = Uri.EscapeDataString("كشف حساب " + _account["name"] + " • الرصيد الحالي: " + txtCurrentBalance.Text);
            try { Process.Start(new ProcessStartInfo("https://wa.me/" + digits + "?text=" + message) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show("تعذر فتح واتساب: " + ex.Message); }
        }
        private void Close_Click(object sender, RoutedEventArgs e) { Close(); }

        private sealed class LedgerRow
        {
            public string Date { get; set; }
            public string Reference { get; set; }
            public string Type { get; set; }
            public string Description { get; set; }
            public string Debit { get; set; }
            public string Credit { get; set; }
            public string Balance { get; set; }
            public long SortValue { get; set; }
        }
    }
}
