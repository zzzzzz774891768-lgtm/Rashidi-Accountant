#!/usr/bin/env python3
"""Static acceptance checks for the dedicated Windows accounts stage (not a compiler)."""
from pathlib import Path
import re
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]

def read(rel):
    return (ROOT / rel).read_text(encoding='utf-8-sig', errors='replace')

def check(condition, message):
    if not condition:
        raise SystemExit('FAIL: ' + message)
    print('PASS: ' + message)

accounts_xaml = read('Views/Pages/AccountsView.xaml')
accounts_cs = read('Views/Pages/AccountsView.xaml.cs')
main_cs = read('Views/MainWindow.xaml.cs')
editor_xaml = read('Views/AccountEditorWindow.xaml')
editor_cs = read('Views/AccountEditorWindow.xaml.cs')
ledger_xaml = read('Views/AccountDetailWindow.xaml')
ledger_cs = read('Views/AccountDetailWindow.xaml.cs')
engine = read('Domain/AccountingEngines.cs')
invoice_preview = read('Views/InvoiceDetailsWindow.cs')
project = read('Rashidi.Accountant.Windows.csproj')
workspace = read('Services/AccountingWorkspaceService.cs')

ET.parse(ROOT / 'Views/Pages/AccountsView.xaml')
ET.parse(ROOT / 'Views/AccountEditorWindow.xaml')
ET.parse(ROOT / 'Views/AccountDetailWindow.xaml')

for token in ['BuildCoreCategoryCards', 'SetCategorySummaries', 'SetCustomCategories', 'SetTableSummary', 'SortAccounts_SelectionChanged']:
    check(token in accounts_cs, 'Accounts page implements ' + token)
for token in ['customer', 'supplier', 'cashbox', 'bank', 'wallet', 'capital_drawings', 'expense', 'daily_expense', 'revenue']:
    check(token in accounts_cs, 'Core account category ' + token)
check(len(re.findall(r'AddCategoryCard\(new AccountCategoryCardData', accounts_cs)) >= 10,
      'All accounts card plus nine category cards are defined')
check('customCategoriesPanel' in accounts_xaml and 'archivedCustomCategoriesPanel' in accounts_xaml,
      'Custom and archived custom categories have separate visual areas')
check('RestoreCustomCategoryRequested' in accounts_cs and 'SetCustomAccountCategoryArchived' in main_cs,
      'Custom category archive and restore handlers are connected')
for token in ['cmbSortAccounts', 'gridRecords', 'txtTableSummary', 'customCategoriesPanel', 'archivedCustomCategoriesPanel']:
    check(token in accounts_xaml, 'Accounts workspace control ' + token)

for token in ['txtName', 'cmbCategory', 'txtCode', 'txtAccountNumber', 'txtPhone', 'txtEmail', 'txtAddress', 'txtCreditLimit', 'txtDueDays', 'txtNotes', 'txtOpening', 'cmbOpeningMode', 'cmbOpeningCounter']:
    check(token in editor_xaml, 'Account editor field ' + token)
for token in ['SaveAccountWithOpeningTransaction', 'PartyTransactionEngine.Build', 'StringComparison.OrdinalIgnoreCase', 'S(a, "code")', 'accountNumber']:
    check(token in editor_cs or token in workspace, 'Account editor validation/posting ' + token)
check('SaveAccountWithOpeningTransaction' in workspace and 'CommitBatch(mutations)' in workspace,
      'New account and opening journal are committed atomically')
for token in ['openingType != "opening"', 'partyId, id', 'accountLine == null', 'ValidateJournalLinesBalanced', 'archivedPreviousActive']:
    check(token in workspace, 'Opening validation/archive preservation ' + token)

for token in ['dpFromDate', 'dpToDate', 'cmbLedgerType', 'txtLedgerSearch', 'txtFooterPrevious', 'txtPeriodSummary', 'Counterpart', 'UserName', 'btnAccountInvoice', 'btnArchiveAccount', 'btnRestoreAccount', 'btnDeleteAccount', 'txtCreditWarning', 'btnPrintLedger']:
    check(token in ledger_xaml + ledger_cs, 'Account ledger component ' + token)
check('SelectedDateChanged="DateFilter_Changed"' in ledger_xaml and 'private void DateFilter_Changed' in ledger_cs, 'Account ledger uses immediate DatePicker filtering')
for token in ['ComputeSignedLineDelta', 'TransactionSortKey', 'periodOpening', 'رصيد سابق / منقول', 'IsOpeningForAccount', 'ComputeAccountBalances', 'MatchesLedgerType', 'alayh_only', 'lahu_only', 'invoices_only', 'vouchers_only', 'CopyBalance_Click', 'CopyPhone_Click', 'WhatsApp_Click']:
    check(token in ledger_cs, 'Account ledger calculation/action ' + token)
check('if (category == "bank" || category == "wallet")' in ledger_cs,
      'Only bank and wallet ledgers use available/negative balance wording (Android parity)')
check('if (category == "bank" || category == "wallet" || category == "cashbox")' not in ledger_cs,
      'Cashbox account balance wording is not incorrectly grouped with bank/wallet')

for token in ['IsInvertedDebitPartyTransaction', 'ComputeSignedLineDelta', 'ComputeAccountBalances', 'explicitOpeningTargets']:
    check(token in engine, 'Central balance engine invariant ' + token)
for token in ['ArchiveAccount', 'RestoreAccount', 'DeleteUnusedAccount', 'CoreProtectedAccountIds', 'SaveAccountWithOpeningTransaction']:
    check(token in workspace, 'Safe account lifecycle ' + token)
for token in ['SortAccountRows', 'AccountDebtSortValue', 'CanViewAccountCategory', 'OpenInvoiceForAccount', 'AccountMatchesBalanceFilter', 'LastActivityAt']:
    check(token in main_cs, 'Account list operation ' + token)
for token in ['name', 'debt_desc', 'transactions_desc', 'recent']:
    check('"' + token + '"' in main_cs, 'Account sort mode ' + token)
check('page.RecordsGrid.IsReadOnly = true' in main_cs,
      'Account list prevents unpersisted inline edits')
check('!HasPermission("view_statements")' in main_cs and 'export_share_pdf' in ledger_cs and 'send_whatsapp' in ledger_cs,
      'Statement, printing/export and WhatsApp actions honor granular permissions')
check('إجمالي الأرصدة (له)' in accounts_xaml and 'إجمالي الأرصدة (عليه)' in accounts_xaml,
      'Account balance KPI labels use له / عليه instead of debit / credit terms')
check('رأس المال: ' in main_cs and 'المسحوبات: ' in main_cs and 'الصافي: ' in main_cs,
      'Capital and drawings category shows split totals and net amount')

check('MouseDoubleClick="GridLedger_MouseDoubleClick"' in ledger_xaml and '_openInvoice' in ledger_cs and 'InvoiceDetailsWindow' in invoice_preview and 'Views\\InvoiceDetailsWindow.cs' in project,
      'Linked invoice opens a permission-checked read-only preview from the ledger')

# Account statements route through the shared PDF/print preview before any output.
check('ShowLedgerDocumentPreview' in ledger_cs and 'PrintDocument' in (ROOT / 'Views/PdfDocumentPreviewWindow.cs').read_text(encoding='utf-8-sig'),
      'Account statement previews before PDF export and printer dispatch')
check('PdfExportService.ExportAccountStatement' in ledger_cs and 'ExportPdf_Click' in ledger_cs and 'btnExportPdf' in ledger_xaml and 'GridLinesVisibility="All"' in ledger_xaml,
      'Account statement has a full-gridline PDF export action backed by the PDF service')

print('RESULT: ACCOUNTS STAGE 2 STATIC ACCEPTANCE CHECKS PASSED.')
print('LIMITATION: This script does not compile C#, run WPF, verify real SQLite/Firebase data, or test actual printer/PDF output.')
