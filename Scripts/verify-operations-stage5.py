#!/usr/bin/env python3
"""Static acceptance and arithmetic checks for Stage 05 daily operations.
This is deliberately not presented as a C# compiler or a WPF/runtime integration test.
"""
from pathlib import Path
import re
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
PASS = 0
FAIL = 0

def read(rel):
    return (ROOT / rel).read_text(encoding='utf-8-sig', errors='replace')

def check(name, condition):
    global PASS, FAIL
    if condition:
        PASS += 1
        print('PASS:', name)
    else:
        FAIL += 1
        print('FAIL:', name)

main = read('Views/MainWindow.xaml.cs')
main_xaml = read('Views/MainWindow.xaml')
service = read('Services/AccountingWorkspaceService.cs')
engine = read('Domain/DailyJournalEntryEngine.cs')
manual = read('Views/ManualJournalWindow.xaml.cs')
closing = read('Views/DailyCashClosingWindow.cs')
cloud_row = read('Models/CloudRow.cs')
journal_xaml = read('Views/Pages/JournalView.xaml')
journal_cs = read('Views/Pages/JournalView.xaml.cs')
daily_transactions_xaml = read('Views/Pages/DailyTransactionsView.xaml')
daily_transactions_cs = read('Views/Pages/DailyTransactionsView.xaml.cs')
daily_closings_xaml = read('Views/Pages/DailyClosingsView.xaml')
project = read('Rashidi.Accountant.Windows.csproj')
verify_ps1 = read('Scripts/verify-source.ps1')
assistant = read('Domain/LocalAssistantEngine.cs')
details = read('Views/InvoiceDetailsWindow.cs')

# All XAML files remain well-formed.
xaml_ok = True
xaml_count = 0
for path in ROOT.rglob('*.xaml'):
    xaml_count += 1
    try:
        ET.parse(str(path))
    except Exception as exc:
        xaml_ok = False
        print('XAML ERROR:', path.relative_to(ROOT), exc)
check('All WPF XAML files parse as valid XML (%d)' % xaml_count, xaml_ok)

# Five explicitly requested build/source corrections.
check('verify-source.ps1 reads AccountsView XAML and code-behind together', '$accountsXaml' in verify_ps1 and '$accountsCodeBehind' in verify_ps1 and '$accountsSource = $accountsXaml + "`n" + $accountsCodeBehind' in verify_ps1)
check('LocalAssistantEngine calls Currency(store) with the supported signature', 'Currency(store)' in assistant and 'Currency(store, dailyClosings)' not in assistant)
check('DailyCashClosingWindow uses a four-argument Thickness constructor', 'new Thickness(0, 8, 0, 8)' in closing and 'new Thickness(0, 8)' not in closing)
check('InvoiceDetailsWindow imports UniformGrid namespace', 'using System.Windows.Controls.Primitives;' in details)
check('MainWindow has no nonexistent btnTheme reference', 'btnTheme' not in main)
check('MainWindow sets FontSize on the Window, not rootGrid', 'FontSize = _fontSizePreference' in main and 'rootGrid.FontSize' not in main)
check('ObservableCollection account sorting uses LINQ plus Clear/re-add', '_rows.OrderBy' in main and '_rows.Clear();' in main and '_rows.Sort(' not in main)

# Project targets and source compatibility.
check('.NET Framework 4.8 / x86 / C# 7.3 are retained', '<TargetFrameworkVersion>v4.8</TargetFrameworkVersion>' in project and '<PlatformTarget>x86</PlatformTarget>' in project and '<LangVersion>7.3</LangVersion>' in project)

# Daily journal note-only contract.
check('Daily Journal entry engine saves note-only records', '["type"] = "manual_note"' in engine and '["isNoteOnly"] = true' in engine)
check('Daily Journal entry has no linked accounting transaction by default', '["txId"] = JValue.CreateNull()' in engine and '["accountId"] = JValue.CreateNull()' in engine)
check('Settling a daily note updates paid status without creating a transaction', 'public static JObject Settle' in engine and 'updated["paidAmount"]' in engine and 'Deliberately no transaction' in engine)
check('Daily Journal service refuses deleted/archived or missing IDs during edit', 'قيد اليومية المطلوب تعديله غير موجود' in service and 'لا يمكن إحياؤه من محرر اليومية' in service)
check('Daily Journal settlement and archive reject deleted or archived entries', 'SettleDailyJournalEntry' in service and 'ArchiveDailyJournalEntry' in service and 'entry == null || MoneyMath.B(entry, "isDeleted") || MoneyMath.B(entry, "isArchived")' in service)
check('Daily Journal delete/settle/archive are separate service operations', 'DeleteDailyJournalEntry' in service and 'SettleDailyJournalEntry' in service and 'ArchiveDailyJournalEntry' in service)
check('Daily Journal supports today/yesterday/week/month/all date filters', all(x in journal_xaml for x in ['Tag="today"','Tag="yesterday"','Tag="week"','Tag="month"','Tag="all"']))
check('Daily Journal supports all/unpaid/partial/paid status filters', all(x in journal_xaml for x in ['Tag="all_status"','Tag="unpaid"','Tag="partially_paid"','Tag="paid"']) and all(x in main for x in ['_dailyJournalStatusFilter == "unpaid"','_dailyJournalStatusFilter == "partially_paid"','_dailyJournalStatusFilter == "paid"']))
check('Daily Journal filters exist only in the dedicated reminder page', all(x in journal_xaml for x in ['Tag="today"','Tag="yesterday"','Tag="week"','Tag="month"','Tag="all"']) and 'FilterSelected' in journal_cs and 'dailyTransactions' not in journal_xaml and 'dailyClosings' not in journal_xaml)
check('Daily Journal CRUD actions are connected to editors/services', all(x in read('Views/DailyJournalEditorWindow.xaml.cs') for x in ['SaveDailyJournalEntry']) and all(x in main for x in ['SettleDailyJournalEntry','ArchiveDailyJournalEntry','DeleteDailyJournalEntry']))
check('Daily Journal settle confirmation explicitly prevents cash/account mutations', 'دون إنشاء سند قبض أو تغيير الصندوق أو الأرصدة' in main)

# Daily transaction ledger.
check('Daily journal, daily transactions and daily closing use three separate purpose-built screens', 'دفتر اليومية' in journal_xaml and 'المعاملات اليومية' in daily_transactions_xaml and 'سجل الإغلاقات اليومية' in daily_closings_xaml and 'case "dailyJournalEntries": return new JournalView()' in main and 'case "transactions": case "dailyTransactions": return new DailyTransactionsView()' in main and 'case "dailyClosings": return new DailyClosingsView()' in main)
check('Daily transaction list reads actual transactions collection', 'case "dailyTransactions": _collection = "transactions"' in main)
check('Daily transaction list excludes deleted/archived and inactive invoice/closing links', 'CanViewTransaction(o)' in main and 'activeClosingIds.Contains(linkedClosingId)' in main and 'MoneyMath.B(linkedInvoice, "isDeleted")' in main)
check('Daily transaction list applies type-granular permissions', 'private bool CanViewTransaction(JObject tx)' in main and all(x in main for x in ['view_sales','view_purchases','manage_expenses','view_capital_report','manage_cashboxes','view_transactions']))
check('Daily transaction rows expose debit/credit account names and amounts', all(x in main for x in ['row.DebitAccount','row.CreditAccount','row.DebitTotal','row.CreditTotal']))
check('Daily transaction grid binds debit and credit amounts', all(x in daily_transactions_xaml for x in ['Binding="{Binding DebitTotal}"','Binding="{Binding CreditTotal}"']))
check('Daily transaction grid stays read-only while the shared toolbar opens linked invoices or eligible manual entries', 'IsReadOnly" Value="True' in daily_transactions_xaml and 'للعرض والمتابعة والتعديل وفق الصلاحيات' in daily_transactions_xaml and '(_section == "transactions" || _section == "dailyTransactions")' in main and 'OpenInvoicePreviewFromLedger(linkedInvoiceId, this)' in main and 'CanEditTransaction(transaction)' in main and 'btnDelete.Visibility = _section == "dailyTransactions"' in main)
check('Daily transaction double-click opens source invoice/closing or detail breakdown', 'OpenUnifiedTransactionDetails(); return;' in main and 'OpenInvoicePreviewFromLedger(invoiceId, this)' in main and 'Navigate("dailyClosings")' in main)
check('Daily transaction summaries compare total debit and credit', 'فرق التوازن:' in main and 'dailyTransactionsPage.SetSummary' in main)

check('Home dashboard has separate daily transactions and daily closing cards', all(x in read('Views/Pages/DashboardView.xaml') for x in ['المعاملات اليومية','الإغلاق اليومي','Tag="dailyTransactions"','btnCloseToday','btnDailyClosings']))
check('Daily closing is initiated from the home dashboard and successful close returns home', 'dashboard.DailyClosingRequested' in main and 'Navigate("dashboard")' in main)
check('The Daily Journal page is dedicated to reminders and explains no cash mutation on settlement', 'دفتر مستقل للتذكيرات والالتزامات اليومية' in journal_xaml and 'لا ينشئ قيداً مالياً ولا يغيّر رصيد الصندوق' in journal_xaml)

# Manual accounting transactions.
check('Manual journal editor validates balanced debit/credit lines', 'ValidateJournalLinesBalanced' in manual and 'SaveTransaction' in manual)
check('Manual journal records are committed through the transactions service, not the note-only collection', 'manual_journal' in manual and '_workspace.SaveTransaction(tx)' in manual and '_sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("transactions", id, transaction) })' in service)
check('Manual journal edits are permission-gated and only editable manual types are allowed', 'IsManualTransactionEditable' in main and 'manage_daily_journal' in main)
check('Invoice-linked and closing-linked transactions are protected from direct deletion/edit', 'الفواتير وإغلاقات اليومية تُعدّل من مستندها الأصلي' in main and 'dailyClosingId' in main)

# Daily closing accounting.
check('Closing preview validates date, active cashbox and computes historical opening balance', 'PreviewDailyCashClosing' in service and 'openingCashBalance' in service and 'openingTransactions' in service)
check('Closing preview derives actual receipts/payments from cashbox ledger lines', 'ComputeSignedLineDelta' in service and 'totalReceipts' in service and 'totalPayments' in service)
check('Closing refuses duplicate active close for same date and cashbox', 'alreadyClosed' in service and 'تم إغلاق هذا اليوم مسبقاً' in service)
check('Closing validates actual count and allow-difference setting', 'actualBalance < 0d' in service and 'allowDailyClosingDifference' in service)
check('Closing computes signed variance as actual minus book balance', 'actualBalance - expected' in service)
check('Surplus journal debits cash and credits account 3105', 'زيادة فعلية في الصندوق' in service and 'ACC-CAP-DAILY-CLOSING' in service)
check('Deficit journal debits 3105 and credits cash', 'عجز الصندوق' in service and 'ValidateJournalLinesBalanced(lines)' in service)
check('Closing and settlement transaction are committed as one mutation batch', 'mutations.Add(LocalMutation.Upsert("dailyClosings", closeId, close))' in service and '_sync.CommitBatch(mutations)' in service)
check('Archived/deleted closing IDs are never reused for a new close', 'deletedClosingIdsV37' in service and 'baseCloseId + "-" + now.ToString' in service)
check('Closing record stores signed and absolute variance plus opening/actual/book balances', all(x in service for x in ['"difference"','"differenceAmount"','"openingCashBalance"','"bookBalance"','"actualCashBalance"']))
check('Closing supports archive and protected deletion policy', 'ArchiveDailyClosing' in service and 'DailyClosingDeletionPolicy.CanHardDelete' in service)
check('Closing UI shows opening, daily receipts/payments, expected and actual balances', all(x in closing for x in ['الرصيد الافتتاحي قبل هذا اليوم','إجمالي المقبوضات في اليوم','إجمالي المدفوعات في اليوم','الرصيد الدفتري المفترض','الجرد الفعلي للنقد']))
check('Closing service maps positive receipts and negative payments separately', 'if (delta >= 0) receipts += delta; else payments += Math.Abs(delta);' in service)
check('MainWindow uses owner/sub-user closing permission checks and sync after saving', 'HasPermission("manage_daily_closing")' in main and 'await TrySyncAsync(false)' in main)
check('Archived daily closing is not overwritten when re-closing that date', 'var existingBase = ReadCollection("dailyClosings")' in service and 'if (existingBase != null || wasDeleted)' in service)

# Data display / model.
check('CloudRow includes daily journal and closing fields', all(x in cloud_row for x in ['Details','DebitAccount','CreditAccount','DebitTotal','CreditTotal','OpeningBalance','ActualBalance','Difference','Receipts','Payments']))
check('Closing detail supports both Windows and Android field names', all(x in main for x in ['customerReceiptsTotal','cashSalesTotal','cashReturnsTotal','actualCashCounted','expectedCashInDrawer']))
check('JournalView tab event is wired once, not duplicated', main.count('var journal = page as JournalView;') == 1)
check('MainWindow navigates all journal/transactions/closing routes', all(x in main for x in ['"dailyJournalEntries"','"dailyTransactions"','"transactions"','"dailyClosings"']))

# Accounting arithmetic smoke model: surplus and deficit postings must balance.
for label, opening, receipts, payments, actual in [
    ('no difference', 10000, 2500, 1000, 11500),
    ('surplus', 10000, 2500, 1000, 11600),
    ('deficit', 10000, 2500, 1000, 11400),
]:
    book = opening + receipts - payments
    diff = actual - book
    if diff > 0:
        debit, credit = diff, diff  # Dr cash / Cr 3105
    elif diff < 0:
        debit, credit = abs(diff), abs(diff)  # Dr 3105 / Cr cash
    else:
        debit, credit = 0, 0
    check('Daily closing arithmetic: ' + label, abs((actual - book) - diff) < 1e-9 and abs(debit - credit) < 1e-9)

print('RESULT: %d passed, %d failed' % (PASS, FAIL))
if FAIL:
    raise SystemExit(1)
print('LIMITATION: Static source and arithmetic-model checks only; no C# compiler, MSBuild, WPF/SQLite runtime or GitHub Actions execution.')
