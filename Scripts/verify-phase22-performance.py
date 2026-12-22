#!/usr/bin/env python3
"""Stage 22 source-contract checks for responsive loading on Win7/x86/2GB targets.
Static checks only: they do not substitute for Release x86 compilation or device profiling.
"""
from pathlib import Path
import re
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
PASS = FAIL = 0

def read(name):
    return (ROOT / name).read_text(encoding='utf-8-sig', errors='replace')

def check(label, ok):
    global PASS, FAIL
    if ok:
        PASS += 1
        print('PASS:', label)
    else:
        FAIL += 1
        print('FAIL:', label)

main = read('Views/MainWindow.xaml.cs')
products = read('Views/Pages/ProductsView.xaml.cs')
row = read('Models/CloudRow.cs')
bulk = read('Models/BulkObservableCollection.cs')
project = read('Rashidi.Accountant.Windows.csproj')
products_xaml = read('Views/Pages/ProductsView.xaml')
invoice = read('Views/InvoiceEditorWindow.xaml.cs')
quotation = read('Views/QuotationEditorWindow.xaml.cs')
quick_sale = read('Views/QuickSaleWindow.cs')
workflow = read('.github/workflows/build-windows.yml')
ledger = read('Views/AccountDetailWindow.xaml.cs')

# UI thread must only orchestrate the load; SQLite reads, JSON parsing, row construction,
# filtering and sorting happen inside the Task.Run snapshot builder.
load_start = main.find('private async void LoadRows()')
load_end = main.find('private RowLoadResult BuildRowsSnapshot', load_start)
load = main[load_start:load_end] if load_start >= 0 and load_end > load_start else ''
builder_start = main.find('private RowLoadResult BuildRowsSnapshot')
builder_end = main.find('private void ApplyLoadedRows', builder_start)
builder = main[builder_start:builder_end] if builder_start >= 0 and builder_end > builder_start else ''
check('LoadRows delegates the expensive snapshot build to Task.Run', 'Task.Run(() => BuildRowsSnapshot(request, cancellation.Token)' in load)
check('LoadRows does not parse JSON or read SQLite on the dispatcher path', 'JObject.Parse' not in load and 'ReadObjects(' not in load and 'GetCollection(' not in load and 'GetNode(' not in load)
check('Row loading has generation guards and cancellation of previous work', '_rowsLoadCancellation.Cancel()' in load and '++_rowsLoadGeneration' in load and 'generation != _rowsLoadGeneration' in load and 'cancellation.IsCancellationRequested' in load)
check('Final exit cancels active row loading', 'if (_rowsLoadCancellation != null) { try { _rowsLoadCancellation.Cancel();' in main)
check('Background row builder checks cancellation during large collection processing', 'cancellationToken.ThrowIfCancellationRequested()' in builder and 'processedRecordCount++' in builder)
check('Product store settings and warehouses are prefetched once before product processing', 'var productStoreSnapshot = request.Collection == "products" ? ReadStore()' in builder and 'var productWarehouseNames = request.Collection == "products"' in builder and builder.find('productWarehouseNames') < builder.find('foreach (var kv in records)'))
check('Product rows cache warehouse quantities, search index and primitive stock data', all(x in builder for x in ['row.SearchIndex =', 'row.CurrentQtyValue = row.QuantityValue', 'row.WarehouseQuantities =', 'row.OccupiedWarehouseIds =']))
check('Only composite rows and their active base components are retained as JObject product context', all(x in builder for x in ['productContextIds', 'productComponentIds', 'productRecordLookup.TryGetValue(componentId', 'productContext.Add(component)']))
check('Large lists are committed with one Reset notification rather than one event per row', '_rows.ReplaceAll(result.Rows)' in main and 'NotifyCollectionChangedAction.Reset' in bulk and 'OnCollectionChanged' in bulk)
check('Bulk collection emits property notifications for Count and Item[]', 'PropertyChangedEventArgs("Count")' in bulk and 'PropertyChangedEventArgs("Item[]")' in bulk)

# Products page path: cached lookup, simple predicate, no repeated JObject parsing or O(n*m) search.
filter_start = products.find('private bool FilterRow(')
filter_end = products.find('private bool ExistsInWarehouse', filter_start)
filter_method = products[filter_start:filter_end] if filter_start >= 0 and filter_end > filter_start else ''
check('Product filter uses precomputed SearchIndex and does not parse JSON per row', 'row.SearchIndex' in filter_method and 'JObject.Parse' not in filter_method)
check('Warehouse selection uses cached per-row warehouse map', 'row.WarehouseQuantities.TryGetValue(scope, out quantity)' in products and 'HasWarehouseQtyMap' in products)
check('Composite stock resolves components by dictionary ID and keeps floor availability rule', '_productById.TryGetValue(id, out baseProduct)' in products and 'Math.Floor((stock + 1e-9d) / required)' in products)
check('Product search is debounced instead of refreshing on every keystroke', 'FromMilliseconds(180)' in products and '_searchDebounceTimer.Start()' in products)
summary_start = products.find('private void UpdateSummary()')
summary_end = products.find('private static bool IsCompositeRow', summary_start)
summary = products[summary_start:summary_end] if summary_start >= 0 and summary_end > summary_start else ''
check('Product summary aggregates in one pass without temporary row lists', 'foreach (var value in _view)' in summary and '.ToList()' not in summary and 'stockBearingRows' not in summary)
check('All-warehouse refresh recomputes product quantities accurately and SetSearchText guards redundant events', 'var prevInit = _initializing;' in products and 'String.Equals(warehouse, "ALL", StringComparison.OrdinalIgnoreCase) && !row.IsComposite' not in products)
check('Product grid keeps row and column virtualization with recycling', all(x in products_xaml for x in ['EnableRowVirtualization', 'EnableColumnVirtualization', 'VirtualizingPanel.IsVirtualizing', 'VirtualizationMode" Value="Recycling']))
check('Shared workspace search is debounced', 'FromMilliseconds(240)' in main and '_searchDebounceTimer.Start()' in main)

# Home, statistics and reports are also large-data surfaces. Their SQLite/JSON work must not
# run synchronously on WPF's dispatcher, and obsolete page loads must be cancellable.
dashboard_start = main.find('private async Task LoadDashboardAsync()')
dashboard_end = main.find('private DashboardLoadResult BuildDashboardSnapshot', dashboard_start)
dashboard_load = main[dashboard_start:dashboard_end] if dashboard_start >= 0 and dashboard_end > dashboard_start else ''
stats_start = main.find('private async Task LoadStatisticsAsync()')
stats_end = main.find('private StatisticsLoadResult BuildStatisticsSnapshot', stats_start)
stats_load = main[stats_start:stats_end] if stats_start >= 0 and stats_end > stats_start else ''
report_start = main.find('private async void RunActiveReport(ReportsView view)')
report_end = main.find('private void ExportProductsPdf', report_start)
report_load = main[report_start:report_end] if report_start >= 0 and report_end > report_start else ''
check('Dashboard collection reads and report aggregation execute in Task.Run', 'Task.Run(() => BuildDashboardSnapshot(cancellation.Token)' in dashboard_load and 'private DashboardLoadResult BuildDashboardSnapshot' in main)
check('Dashboard worker parses its large collections with cancellation-aware background reader', all(x in main for x in ['ReadObjects("accounts", token)', 'ReadObjects("transactions", token)', 'ReadObjects("products", token)']))
check('Statistics collection reads and balance/recap calculations execute in Task.Run', 'Task.Run(() => BuildStatisticsSnapshot(from, to, cancellation.Token)' in stats_load and 'private StatisticsLoadResult BuildStatisticsSnapshot' in main)
check('Statistics applies metrics only after checking page identity and generation', 'generation != _statisticsLoadGeneration' in stats_load and 'Object.ReferenceEquals(PageHost.Content, statsView)' in stats_load)
check('Report SQLite reads and JSON parsing happen inside a cancellable Task.Run', 'await Task.Run(() =>' in report_load and 'ReadObjects("accounts", token)' in report_load and 'ReadObjects("invoices", token)' in report_load and re.search(r'catch\s*\(OperationCanceledException(?:\s+\w+)?\)', report_load) is not None)
check('Navigation cancels hidden pages instead of leaving expensive loads competing for 2GB RAM', 'if (_dashboardLoadCancellation != null) { try { _dashboardLoadCancellation.Cancel(); }' in main and 'if (_statisticsLoadCancellation != null) { try { _statisticsLoadCancellation.Cancel(); }' in main and 'if (_reportCancellation != null) { try { _reportCancellation.Cancel(); }' in main)
check('Main window close cancels dashboard, statistics, reports and row loaders', main.count('_dashboardLoadCancellation.Cancel()') >= 2 and main.count('_statisticsLoadCancellation.Cancel()') >= 2 and main.count('_reportCancellation.Cancel()') >= 2)

# Editors with a product picker used to parse the entire catalogue in their constructors.
check('Invoice editor loads product/account/warehouse pickers asynchronously after window load', 'Loaded += async (s, e) => await LoadLookupDataAsync()' in invoice and 'Task.Run(() =>' in invoice and 'cmbProduct.IsEnabled = false' in invoice)
check('Invoice product pickers no longer deep-clone every entire product JSON object', 'Product = product;' in invoice and 'Product = (JObject)product.DeepClone()' not in invoice and 'ProductSnapshot = (JObject)pick.Product.DeepClone()' in invoice)
check('Quotation editor loads its large product catalogue asynchronously', 'Loaded += async (s, e) => await LoadLookupDataAsync()' in quotation and 'Task.Run(() =>' in quotation)
check('Floating quick sale loads catalog, account and warehouse snapshots off the UI thread', 'Loaded += async (s, e) => { await LoadLookupDataAsync();' in quick_sale and 'Task.Run(() =>' in quick_sale and 'ReadCollection("products")' in quick_sale)
check('Quick-sale search is debounced and does not search until the catalogue is loaded', 'FromMilliseconds(180)' in quick_sale and '_lookupLoaded && _searchDebounceTimer != null' in quick_sale)

# Account statement screens can contain years of journal lines, so their data preparation
# must follow the same background/cancellation contract as the workspace list.
ledger_load_start = ledger.find('private async void LoadStatement()')
ledger_builder_start = ledger.find('private LedgerLoadResult BuildStatementSnapshot', ledger_load_start)
ledger_apply_start = ledger.find('private void ApplyStatementSnapshot', ledger_builder_start)
ledger_load = ledger[ledger_load_start:ledger_builder_start] if ledger_load_start >= 0 and ledger_builder_start > ledger_load_start else ''
ledger_builder = ledger[ledger_builder_start:ledger_apply_start] if ledger_builder_start >= 0 and ledger_apply_start > ledger_builder_start else ''
check('Account statement delegates transaction parsing and ledger construction to Task.Run', 'Task.Run(' in ledger_load and 'BuildStatementSnapshot(request, cancellation.Token)' in ledger_load)
check('Account statement UI orchestration captures filters and performs no database/JSON reads', all(x not in ledger_load for x in ['ReadCollection(', 'JObject.Parse(', 'ComputeAccountBalances(']))
check('Account statement cancels older refreshes and discards stale results', '_statementCancellation.Cancel()' in ledger_load and '++_statementGeneration' in ledger_load and 'generation != _statementGeneration' in ledger_load)
check('Account statement worker checks cancellation and applies type/search/date filters from captured values', 'cancellationToken.ThrowIfCancellationRequested()' in ledger_builder and 'request.TypeFilter' in ledger_builder and 'request.Search' in ledger_builder and 'request.FromDate' in ledger_builder and 'request.ToDate' in ledger_builder)
check('Account statement filter helper no longer reads WPF controls from worker', 'private static bool MatchesLedgerType(string selected' in ledger and 'cmbLedgerType.SelectedItem' not in ledger[ledger_builder_start:ledger_apply_start])
check('Account statement stops background work when its window is closed', '_closed = true' in ledger and 'if (_closed || generation != _statementGeneration' in ledger_load)

# Notification computation previously reread all accounts, invoices and products from a
# button refresh on the WPF dispatcher. It must now be background-built and cached.
check('Notification journal/account/product scans execute in a background snapshot task', 'Task.Run(() => new NotificationSnapshot' in main and 'AutomaticLogChanged = RefreshAutomaticNotificationLog()' in main and 'Items = GetVisibleNotifications()' in main)
check('Notification button reads cached unread count instead of rebuilding computed alerts', 'var unread = _notificationCache.Count(' in main and 'GetVisibleNotifications().Count' not in main)
check('Notification center builds its first snapshot in background and displays cached copies', 'private async void OpenNotificationsCenter()' in main and 'await Task.Run(() => GetVisibleNotifications())' in main and 'new NotificationsCenterWindow(windowRows' in main)
check('Read and clear actions update notification cache without synchronous full-catalog scans', '_notificationCache = _notificationCache.Where(x => MoneyBool(x, "activeTransient")).ToList()' in main and 'cached["desktopIsRead"] = true' in main)

# Target compatibility and barcode requirement.
check('Project remains .NET Framework 4.8 / x86 / C# 7.3', '<TargetFrameworkVersion>v4.8</TargetFrameworkVersion>' in project and '<PlatformTarget>x86</PlatformTarget>' in project and '<LangVersion>7.3</LangVersion>' in project)
check('USB HID barcode scanner remains the supported scanner path', 'قارئ باركود USB' in products_xaml and 'KeyDown="BarcodeScanner_KeyDown"' in products_xaml and 'BarcodeScanned' in products)
check('Phase 22 performance verifier is part of Windows CI', 'verify-phase22-performance.py' in workflow)

try:
    ET.parse(ROOT / 'Views/Pages/ProductsView.xaml')
    ET.parse(ROOT / 'Views/MainWindow.xaml')
    ET.parse(ROOT / 'Rashidi.Accountant.Windows.csproj')
    check('Main/product XAML and project XML remain well formed', True)
except Exception as exc:
    check('Main/product XAML and project XML remain well formed', False)
    print('  XML ERROR:', exc)

print('RESULT: %d passed, %d failed' % (PASS, FAIL))
print('LIMITATION: static/source checks only; no C# compiler, MSBuild, WPF runtime or 2GB Windows 7 profiling is run here.')
raise SystemExit(1 if FAIL else 0)
