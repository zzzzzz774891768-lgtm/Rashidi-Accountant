#!/usr/bin/env python3
"""Static regression checks for Stage 07: account navigation, invoice rows and SQLite sync locking.
This verifies source structure and XML only. It is not a C# compiler or a live WPF/Firebase test.
"""
from pathlib import Path
import re
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
PASS = 0
FAIL = 0

def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8-sig", errors="replace")

def check(name, condition):
    global PASS, FAIL
    if condition:
        PASS += 1
        print("PASS:", name)
    else:
        FAIL += 1
        print("FAIL:", name)

# All XAML still parses after the page re-layout.
xaml_files = list(ROOT.rglob("*.xaml"))
xaml_ok = True
for path in xaml_files:
    try:
        ET.parse(path)
    except Exception as exc:
        xaml_ok = False
        print("XAML ERROR:", path.relative_to(ROOT), exc)
check("All %d WPF XAML files parse" % len(xaml_files), xaml_ok)

accounts_xaml = read("Views/Pages/AccountsView.xaml")
accounts_cs = read("Views/Pages/AccountsView.xaml.cs")
main = read("Views/MainWindow.xaml.cs")
invoices_xaml = read("Views/Pages/InvoicesView.xaml")
invoices_cs = read("Views/Pages/InvoicesView.xaml.cs")
workspace = read("Services/AccountingWorkspaceService.cs")
local_store = read("Infrastructure/LocalStore.cs")
sync = read("Services/CloudSyncService.cs")
workflow = read(".github/workflows/build-windows.yml")

# Account category navigation must become a focused list page, not leave the grid compressed.
check("Account category page has a return-to-categories action", 'x:Name="btnBackToCategories"' in accounts_xaml and 'Click="BackToCategories_Click"' in accounts_xaml)
check("Account list focus mode hides category cards and overview panels",
      "categorySection.Visibility = _listMode" in accounts_cs and "overviewCards.Visibility = _listMode" in accounts_cs)
check("Account category click enters list mode immediately and back action exits it",
      "_listMode = true;" in accounts_cs and "categorySection.Visibility = Visibility.Collapsed;" in accounts_cs
      and "_listMode = false;" in accounts_cs and 'CategorySelected?.Invoke("all")' in accounts_cs)
check("Every account row supports single-click open and row action open", 'PreviewMouseLeftButtonUp="GridRecords_PreviewMouseLeftButtonUp"' in accounts_xaml and 'Click="OpenRow_Click"' in accounts_xaml and "AccountOpenRequested?.Invoke(account)" in accounts_cs)
check("MainWindow routes account open request to account statement", "accounts.AccountOpenRequested += row =>" in main and "OpenAccountRow(row)" in main and "OpenAccountDetail(account)" in main)
check("Account open is deferred until DataGrid completes row selection", "DispatcherPriority.Background" in accounts_cs and "AccountOpenRequested?.Invoke(account)" in accounts_cs and "if (!(page is AccountsView)) pageWithGrid.RecordsGrid.MouseDoubleClick" in main)
check("Account detail opens as a full independent page with a back action",
      "detail.ActivateEmbedded(" in main and "PageHost.Content = host;" in main
      and "ReturnFromAccountStatement" in main and "Close();" in read("Views/AccountDetailWindow.xaml.cs"))

# Invoice list must always own and refresh the actual DataGrid ItemsSource.
check("Invoice grid has defined visible columns and no auto-generation dependency", 'x:Name="gridRecords"' in invoices_xaml and 'Header="رقم الفاتورة" Binding="{Binding Reference}"' in invoices_xaml and 'Binding="{Binding Total}"' in invoices_xaml)
check("Invoice page initializes and replaces its own row collection", "gridRecords.ItemsSource = _invoiceRows" in invoices_cs and "gridRecords.ItemsSource = null;" in invoices_cs and "new System.Collections.ObjectModel.ObservableCollection<CloudRow>(snapshot)" in invoices_cs)
check("Invoice empty state is based on the real row collection count", "_invoiceRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed" in invoices_cs and "gridRecords.Visibility = _invoiceRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible" in invoices_cs)
check("MainWindow refreshes invoice view rows and totals after local load/filter/save", "invoiceSummaryPage.SetRows(_rows)" in main and "invoiceSummaryPage.SetSummary(_rows.Count" in main)
check("Invoice model maps number/date/type/party/amount/paid/remaining fields", all(x in main for x in ["row.Reference = First(o, \"number\"", "row.Date = First(o, \"date\"", "row.PaidAmount = F(MoneyMath.D(o, \"paidAmount\"))", "row.RemainingAmount = F(MoneyMath.D(o, \"remainingAmount\"))"]))
check("Invoice tabs normalize Android and Windows kind/type values", "NormalizeInvoiceKind(JObject invoice)" in main and 'case "sale_invoice"' in main and 'case "purchase_invoice"' in main and 'NormalizeInvoiceKind(o)' in main)
check("Invoice navigation tab changes trigger section navigation and a fresh row load", "invoices.SectionSelected += Navigate" in main and "LoadRows();" in main)

# Product deletion is a separate operation from archive and is safe for historical data.
products_xaml = read("Views/Pages/ProductsView.xaml")
products_cs = read("Views/Pages/ProductsView.xaml.cs")
check("Product delete and archive are separate visible buttons", 'x:Name="btnDeleteProduct"' in products_xaml and 'Content="حذف الصنف"' in products_xaml and 'x:Name="btnArchiveSelected"' in products_xaml and 'Content="أرشفة الصنف"' in products_xaml)
check("Both product actions are separate events wired in MainWindow", "DeleteProductRequested" in products_cs and "ArchiveProductRequested" in products_cs and "DeleteSelectedProductAsync()" in main and "ArchiveSelectedProductAsync()" in main and 'RequireSensitiveActionPin("حذف الصنف")' in main and 'RequireSensitiveActionPin("أرشفة الصنف")' in main)
check("Product deletion rejects non-zero warehouse stock", "hasStock" in workspace and "warehouseQty" in workspace and "currentQty" in workspace)
check("Product deletion rejects invoice, movement and composite references", "referencedByInvoice" in workspace and "hasMovements" in workspace and "usedByComposite" in workspace)
check("Product delete is a soft-delete with timestamp and synchronized local mutation", 'product["isDeleted"] = true' in workspace and 'product["deletedAt"] = now' in workspace and 'LocalMutation.Upsert("products"' in workspace)
check("Delete button state updates when DataGrid selection changes", "btnDeleteProduct.IsEnabled = selected && _canManageProducts && !_showArchived;" in products_cs)
check("Product archive preserves stock/history and has its own archive timestamp", 'product["isArchived"] = true' in workspace and 'product["archivedAt"] = now' in workspace)

# SQLite locking: one lock per database path, no pool, longer busy wait, WAL only at initialization.
check("LocalStore serializes access through a shared lock per database path", "ConcurrentDictionary<string, object> DatabaseLocks" in local_store and "_databaseLock = DatabaseLocks.GetOrAdd" in local_store and "lock (_databaseLock)" in local_store)
check("SQLite pooling is disabled and busy wait is extended", "Pooling=False" in local_store and "Default Timeout=60" in local_store and "PRAGMA busy_timeout=60000" in local_store)
check("LocalStore only changes journal mode if the database is not already WAL", 'pragma.CommandText = "PRAGMA journal_mode"' in local_store and "currentJournalMode" in local_store and "enabledJournalMode" in local_store)
open_method = local_store.split("private SQLiteConnection Open()", 1)[1].split("public void SaveNode", 1)[0]
check("WAL is not reset on each new connection", "Journal Mode=WAL" not in open_method and "PRAGMA journal_mode=WAL" not in open_method and "PRAGMA journal_mode=WAL" in local_store)
check("Local row save and outbox enqueue commit in one transaction", "public void ApplyBatch" in local_store and "using (var tx = db.BeginTransaction())" in local_store and "INSERT INTO sync_outbox" in local_store and "tx.Commit();" in local_store)
check("Remote collection pull applies a whole batch in a single transaction", "public void ApplyRemoteNodes" in local_store and "public void ApplyRemoteTombstones" in local_store)
check("Remote pull skips nodes with local pending writes inside the same transaction", "SELECT COUNT(*) FROM sync_outbox WHERE collection=@c AND node_id=@i" in local_store and "if (Convert.ToInt32(pending.ExecuteScalar()) > 0) continue;" in local_store)
check("Stale wipe cleanup removes pending operation and node atomically", "RemovePendingAndNodeIfNoNewer" in local_store and "RemovePendingAndNodeIfNoNewer(item.Seq" in sync)
check("CloudSync QueueUpsert uses an atomic batch, not separate SaveNode/Enqueue", "CommitBatch(new List<LocalMutation> { LocalMutation.Upsert(collection, id, node) })" in sync and "_local.SaveNode(collection, id" not in sync and "_local.Enqueue(collection, id" not in sync)
check("CloudSync store PATCH uses the LocalStore transactional merge", "LocalMutation.Patch(\"store\", \"__root__\", cloned)" in sync and "_local.SaveNode(\"store\"" not in sync)
check("CloudSync delete uses the transactional tombstone outbox operation", "LocalMutation.Delete(collection, id)" in sync)
pull_method = sync.split("private async Task PullCollectionsAsync", 1)[1].split("private async Task CheckRemoteRevocationAsync", 1)[0]
check("Firebase pull avoids per-record read/write round trips", "ApplyRemoteNodes(collection, remoteNodes, true)" in pull_method and "ApplyRemoteTombstones(deleted)" in pull_method and "_local.GetNode(collection, p.Name)" not in pull_method and "_local.SaveNode(collection, p.Name" not in pull_method)
check("GitHub Actions invokes Stage 7 checks before NuGet restore/build", "verify-stage7-data-ui.py" in workflow and workflow.index("verify-stage7-data-ui.py") < workflow.index("Restore NuGet packages"))

print("RESULT: %d passed, %d failed" % (PASS, FAIL))
if FAIL:
    raise SystemExit(1)
print("LIMITATION: Static source/XML checks only; they do not prove C# compilation, WPF runtime rendering or live Firebase concurrency.")
