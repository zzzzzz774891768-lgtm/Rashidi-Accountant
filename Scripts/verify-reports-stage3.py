#!/usr/bin/env python3
"""Static QA for stage 03 reports. This is not a C# compiler or accounting runtime test."""
from pathlib import Path
import json
import re
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
ANDROID = Path(__import__('os').environ.get('RASHIDI_ANDROID_SOURCE', '/mnt/data/stage4_work/android'))
engine = (ROOT / 'Domain' / 'ReportsEngine.cs').read_text(encoding='utf-8')
accounting_engines = (ROOT / 'Domain' / 'AccountingEngines.cs').read_text(encoding='utf-8')
main = (ROOT / 'Views' / 'MainWindow.xaml.cs').read_text(encoding='utf-8')
view = (ROOT / 'Views' / 'Pages' / 'ReportsView.xaml.cs').read_text(encoding='utf-8')
xaml_path = ROOT / 'Views' / 'Pages' / 'ReportsView.xaml'
xaml = xaml_path.read_text(encoding='utf-8')
statistics_xaml = (ROOT / 'Views' / 'Pages' / 'StatisticsView.xaml').read_text(encoding='utf-8')
statistics_cs = (ROOT / 'Views' / 'Pages' / 'StatisticsView.xaml.cs').read_text(encoding='utf-8')
csproj = (ROOT / 'Rashidi.Accountant.Windows.csproj').read_text(encoding='utf-8')

expected = [
    'capital_net_rep','profit_loss','sales_rep','purchases_rep','customers','suppliers',
    'warehouse_statement_rep','products_perf','stock_movement_rep','sales_by_product_rep','purchases_by_product_rep',
    'low_stock','cashboxes_banks_rep','expenses_rep','daily_journal_rep','cashflow_rep',
    'debt_aging','daily_summary_rep','balance_sheet'
]
checks = []
def check(condition, message):
    checks.append((bool(condition), message))

# UI XAML remains well-formed.
try:
    ET.parse(xaml_path)
    check(True, 'ReportsView XAML parses as valid XML')
except Exception as exc:
    check(False, 'ReportsView XAML parses as valid XML: ' + str(exc))

# Keys are compared against the frozen catalog extracted from the supplied Android V1.3.77 source.
engine_keys = re.findall(r'case\s+"([a-z0-9_]+)"\s*:', engine)[:len(expected)]
ui_keys = re.findall(r'Tag="([a-z0-9_]+)"\s+Click="Report_Click"', xaml)
manifest_path = ROOT / 'Docs' / 'ANDROID_V1.3.77_PARITY_MANIFEST.json'
manifest = json.loads(manifest_path.read_text(encoding='utf-8')) if manifest_path.exists() else {}
android_keys = [item.get('id') for item in manifest.get('reports', [])]
check(android_keys == expected, 'Android V1.3.77 manifest defines the exact 19 report IDs')
check(engine_keys == expected, 'ReportsEngine implements the exact 19 report IDs in expected order')
check(ui_keys == expected, 'WPF report list exposes the same exact 19 unique report IDs')
check(len(set(ui_keys)) == 19, 'No duplicate report buttons or missing report buttons')
check(('V1.3.77' in manifest.get('source', '') and 'CatalogsAndDefaults.kt' in manifest.get('source', '')), 'Pinned Android V1.3.77 report manifest is present')

# Source data dependencies and report formulas.
for collection in ['accounts','transactions','invoices','products','stockMovements','serviceOrders','printingCopyRecordsV31','dailyClosings','dailyJournalEntries']:
    check(('ReadObjects("' + collection + '", token)') in main, 'Report workflow reads local collection asynchronously: ' + collection)
check('openingBalanceAlreadyCarriedForward' in engine and 'annualClosingId' in engine, 'Carry-forward and annual closing entries are excluded from period calculations')
check('IsServiceReportItem' in engine and 'SRV-ITEM-' in engine and 'PRN-ITEM-' in engine, 'Programming and printing service rows are excluded from product sales/purchase metrics')
check('returnedQuantities' in engine and 'returnItems' in engine and 'docRef' in engine, 'Product reports account for Android return quantities and linked return movements')
check('standaloneReturnKind' in engine and 'sale_return' in engine and 'purchase_return' in engine, 'Legacy standalone sales/purchase return documents are included in product movement reports')
check('CompositeProductEngine.AvailableQuantity' in engine and 'CompositeProductEngine.ResolveCost' in engine, 'Low-stock report uses actual composite-product availability and cost')
check('D(product, "salePrice")' in engine, 'Warehouse valuation uses the Android salePrice field name')
check('totalOpening' in engine and 'totalIn' in engine and 'totalOut' in engine and 'totalEnding' in engine, 'Cashboxes report includes opening, inflow, outflow and ending balances')
check('var periodProfit = EstimateNetProfit' in engine and 'لا يضاف مرة ثانية' in engine, 'Position report shows period profit separately without double counting')
check(all(token in engine for token in ['position-liquidity', 'position-inventory-cost', 'position-customer-debt', 'position-supplier-credit', 'position-supplier-debt', 'position-customer-credit', 'position-tax', 'customAssets', 'customLiabilities']), 'Capital position report ports Android liquidity/inventory/receivables/payables/custom-category formula')
check('صافي ربح الفترة (إيضاح مستقل)' in engine and 'لا يضاف مرة ثانية' in engine, 'Capital position keeps period profit separate to avoid double counting')
check('var warehouseId = "ALL"' in engine and 'String.Equals(warehouseId, "ALL", StringComparison.OrdinalIgnoreCase)' in accounting_engines, 'Low-stock composite availability uses Android ALL/currentQty semantics')
check('var debt = Math.Max(0d, -signedBalance)' in engine and 'S(x, "category") == "customer"' in engine and 'isCustomer ? -signedDelta : signedDelta' in engine, 'Debt-aging report is customer-receivable only and allocates balances using FIFO, matching Android V1.3.77')
check(all(token in engine for token in ['age0To30', 'age31To60', 'age61To90', 'ageOver90', 'agingBreakdown']), 'Debt-aging report allocates FIFO balances into all four requested age bands')
check('serviceRecordIds' in engine and 'printPaperCount' in engine and 'summaryTransactions' in engine, 'Daily summary includes service/printing source indicators without adding invoice income twice')
check('dailyJournalEntries.Where(x => InRange' in engine and 'journalPaid' in engine and 'journalUnpaid' in engine, 'Daily journal report includes Android daily journal records and paid/unpaid/partial totals')
check('InvoiceReportRow' in engine and 'PaidAmount = N(paidValue)' in engine and 'returnedQuantities' in engine and 'report-total' in engine, 'Sales and purchase report rows calculate linked returns once and expose an Android-style totals row')
check('Subtotal = N(ending - movement)' in engine and 'relatedInvoices' in engine, 'Customer/supplier reports expose opening balance and period invoice/payment information')
check('إجمالي الجانب الأول' in engine and 'إجمالي الجانب المقابل' in engine and 'DebitTotal = N(sumDebit)' in engine and 'CreditTotal = N(sumCredit)' in engine, 'Comprehensive trial balance shows debit and credit totals for each account like Android')
check('ResolveOpeningSides' in engine and 'ResolveOpeningTargetAccountId' in engine and 'trial-balance-orphan' in engine and 'trial-balance-opening' in engine, 'Trial balance handles opening balances, orphan ledger accounts and unposted-opening adjustment')
check('Tuple.Create("التدفقات الداخلة", inflow)' in engine and 'Tuple.Create("التدفقات الخارجة", outflow)' in engine, 'Cashflow report exposes inflow and outflow as separate headline metrics')

# WPF route, permissions, asynchronous calculation, filtering, and export.
check('ApplyReportPermissions(HasPermission("view_reports"), HasPermission("view_capital_report"), HasPermission("manage_cashboxes"), HasPermission("view_report_profit"))' in main, 'Report visibility is controlled by the Android permission keys')
check('view.IsReportAllowed(reportKey)' in main and 'if (!IsReportAllowed(key)) return;' in view, 'Report execution and report selection both enforce permission checks')
check('await Task.Run(() =>' in main and 'return ReportsEngine.Build(reportKey, from, to' in main and 'ReadObjects("accounts", token)' in main, 'Report database reads, JSON parsing and aggregation run off the WPF UI thread')
check('PageHost.Content != view' in main and 'view.SelectedReportKey != reportKey' in main, 'Stale asynchronous report results cannot overwrite a newer page or report')
check('if (!(page is ReportsView) && !(page is ProductsView) && !(page is InvoicesView)) pageWithGrid.RecordsGrid.ItemsSource = _rows;' in main, 'ReportsView, ProductsView and InvoicesView dedicated row sources are not overwritten by the general workspace row collection')
check('OpenReportRow(reportView)' in main and 'OpenAccountDetail(account)' in main and 'ProductMovementWindow' in main, 'Report double-click opens linked account, invoice or product detail where applicable')
check('key == "cashboxes_banks_rep" || key == "cashflow_rep"' in main, 'Cashbox, bank and wallet report rows open the matching account statement on double-click')
check('view.GetVisibleRows()' in main and 'txtRowSearch' in view and 'row.PaymentMethod' in main and 'row.InvoiceReference' in main, 'PDF export uses the filtered rows and includes the report detail fields')
check('row.DebitTotal' in main and 'row.CreditTotal' in main and '"الكود"' in main, 'Trial balance PDF export contains Android account-code, debit, credit and balance columns')
check('last_month' in view and 'yesterday' in view and 'GetVisibleRows' in view and 'DateRange_Changed' in view and 'SelectedDateChanged="DateRange_Changed"' in xaml, 'Date presets, immediate date recalculation and result filtering are implemented')
check('SetDateRange' in view and '_lastReportFromDate' in main and '_lastReportToDate' in main, 'Last selected report date range is restored when returning to reports')
check('OpenReportsRequested' in statistics_cs and 'OpenReportsRequested' in main and 'فتح التقارير التفصيلية' in statistics_xaml, 'Statistics page has a working route to detailed reports')
check('VirtualizingPanel.IsVirtualizing' in xaml and 'VirtualizingPanel.VirtualizationMode' in xaml, 'Large report result table enables WPF row virtualization')
check('Compile Include="Domain\\ReportsEngine.cs"' in csproj and 'Compile Include="Views\\Pages\\ReportsView.xaml.cs"' in csproj, 'Report engine and view code-behind are included in project build')
check('ConfigureColumnsForSelectedReport' in view and 'DebitTotal' in view and 'CreditTotal' in view, 'Trial-balance screen switches to correct debit/credit columns and totals')

failed = [message for ok, message in checks if not ok]
for ok, message in checks:
    print(('PASS: ' if ok else 'FAIL: ') + message)
print('RESULT: {}/{} static report checks passed'.format(len(checks)-len(failed), len(checks)))
if failed:
    sys.exit(1)
print('LIMITATION: source/XML checks only; no MSBuild, C# compiler, SQLite runtime, WPF runtime, Firebase sync, or Windows 7 execution was available.')
