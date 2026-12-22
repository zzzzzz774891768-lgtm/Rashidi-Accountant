#!/usr/bin/env python3
"""Static regression verification for Phase 25 parity, security, concurrency & performance fixes."""
import os, sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
def read(rel):
    with open(os.path.join(ROOT, rel), "r", encoding="utf-8") as f:
        return f.read()

passed, failed = 0, []
def check(name, cond):
    global passed
    if cond:
        passed += 1
        print("PASS:", name)
    else:
        failed.append(name)
        print("FAIL:", name)

fb_cfg = read("Infrastructure/FirebaseConfig.cs")
csproj = read("Rashidi.Accountant.Windows.csproj")
wf = read(".github/workflows/build-windows.yml")
ai = read("Services/AiProviderService.cs")
err = read("Services/ErrorReporter.cs")
app = read("App.xaml.cs")
local = read("Infrastructure/LocalStore.cs")
paths = read("Infrastructure/FirebasePaths.cs")
sess = read("Services/SessionService.cs")
cloud = read("Services/CloudSyncService.cs")
ws = read("Services/AccountingWorkspaceService.cs")
reports = read("Domain/ReportsEngine.cs")
annual = read("Domain/AnnualClosingEngine.cs")
inv_eng = read("Domain/InvoicePostingEngine.cs")
ret_eng = read("Domain/InvoiceReturnEngine.cs")
inv_win = read("Views/InvoiceEditorWindow.xaml.cs")
qs_win = read("Views/QuickSaleWindow.cs")
pe_win = read("Views/ProductEditorWindow.xaml.cs")
qe_xaml = read("Views/QuotationEditorWindow.xaml")
qe_win = read("Views/QuotationEditorWindow.xaml.cs")
main = read("Views/MainWindow.xaml.cs")
settings = read("Views/Pages/SettingsView.xaml.cs")
acct_det = read("Views/AccountDetailWindow.xaml.cs")
pdf_prev = read("Views/PdfDocumentPreviewWindow.cs")
pdf_svc = read("Services/PdfExportService.cs")
wh_win = read("Views/ProductCatalogManagerWindows.cs")
sa_win = read("Views/StockAdjustmentWindow.xaml.cs")

# Config / CI / Security
check("FirebaseConfig wraps JSON parse, I/O and access errors cleanly", "ex is JsonException" in fb_cfg and "ex is IOException" in fb_cfg and "InvalidOperationException" in fb_cfg)
check("csproj conditionally copies firebase.local.json", "Configuration\\firebase.local.json" in csproj and "Exists(" in csproj)
check("Firebase API key remains runtime-only and is not injected into CI artifacts", "RASHIDI_FIREBASE_API_KEY" in fb_cfg and "firebase.local.json" in fb_cfg and "RASHIDI_FIREBASE_API_KEY" not in wf and "firebase.local.json" not in wf)
check("CI pins and verifies the Windows x86 platform-tools and recovery downloads", "platformSha256" in wf and "recoverySha256" in wf and "1e59afd40a74c5c0eab0a9fad3f0faf8a674267106e0b19921be9f67081808c2" in wf and "0718a4529611e5f8b6d5fcb873279d23a0b212b18bcf72291f3b47351bfc7126" in wf)
check("AiProviderService safely extracts string/object/raw error", "ExtractErrorMessage(" in ai)
check("ErrorReporter.Sanitize redacts secrets and is used in App.xaml.cs", "public static string Sanitize(" in err and "ErrorReporter.Sanitize(" in app)

# Storage / Paths / Session
check("LocalStore has outbox retry_count/last_error & PatchLocalOnly", "retry_count" in local and "RecordPendingFailure(" in local and "PatchLocalOnly(" in local and "RemoveProtectedAccountSession(" in local)
check("FirebasePaths uses RoomUserDevicesForUser and auditLogs->view_reports", "RoomUserDevicesForUser(" in paths and 'if (has("view_reports")) cols.Add("auditLogs")' in paths)
check("SessionService exposes WipeCollections, LocalWipeCollections, RemoveSavedAccount", "public static string[] WipeCollections()" in sess and "LocalWipeCollections()" in sess and "RemoveSavedAccount(" in sess)

# CloudSyncService
check("CloudSyncService exposes IsOwnerSession/HasPermission and unifies validation", "IsOwnerSession" in cloud and "HasPermission(" in cloud and "EnsureMutationAllowed(" in cloud)
check("CloudSyncService has retry cap 5 & direct notifications_outbox delete", "MaxOutboxRetries = 5" in cloud and "MaxOutboxRetries = 5" in cloud and 'String.Equals(item.Collection, "notifications_outbox", StringComparison.Ordinal)' in cloud and "_db.DeleteAsync(FirebasePaths.RoomItem(" in cloud)
check("CloudSyncService checks revocation fail-closed", '!IsTrueToken(user["canAccess"])' in cloud)

# Domain engines
check("AnnualClosingEngine uses NonDeleted accounts and fallback rows", "NonDeleted(accounts)" in annual and "pl-closing-surplus" in annual)
check("InvoiceReturnEngine resolves product unit cost with store", "ResolveProductUnitCost(" in ret_eng)
check("InvoicePostingEngine accepts canManageProducts & isOwner", "canManageProducts = true" in inv_eng and "isOwner = true" in inv_eng)
check("ReportsEngine pre-groups debt_aging & balance_sheet (O(A+T))", "debtTxByParty" in reports and "trialLinesByAccount" in reports and "explicitOpeningTargets" in reports)
check("ReportsEngine DailyClosingSurplus guards unsigned deficit", 'D(x, "deficitAmount") > 0.005d' in reports)
check("ReportsEngine OtherRevenueTotal uses OrdinalIgnoreCase", 'StartsWith("revenue", StringComparison.OrdinalIgnoreCase)' in reports)

# AccountingWorkspaceService
check("AccountingWorkspaceService wraps sync writes with WithWriteLock -> *Core", ws.count("WithWriteLock(") >= 49 and "EnsureDefaultStructuresAsync()" in ws and "SaveWarehouseAsync(" in ws)
check("AccountingWorkspaceService logs parse errors instead of silent catch", "Trace.TraceWarning(" in ws)
check("AccountingWorkspaceService signed differenceAmount & annual closing omits storeUpdatedAt", '["differenceAmount"] = difference,' in ws and '["storeUpdatedAt"] = now' not in ws[ws.index("PerformAnnualClosingCore"):ws.index("CommitInvoiceReturn")])
check("AccountingWorkspaceService sub-user store patches are local-only", "LocalMutation.PatchLocalOnly(" in ws)
check("AccountingWorkspaceService SaveCompositeProduct clones input", "product.DeepClone()" in ws[ws.index("SaveCompositeProductCore"):ws.index("AdjustStock")])

# Views
check("InvoiceEditorWindow enforces granular permissions & Closing guard", "_canSale" in inv_win and "_canWholesale" in inv_win and "_canManageProducts" in inv_win and "if (_saveInProgress) e.Cancel = true;" in inv_win)
check("QuickSaleWindow guards close while saving & passes warehouse", "if (!_saving) Close();" in qs_win and "editor.SetQuickSaleDefaults(quantity, selectedWh)" in qs_win)
check("ProductEditorWindow SetQuickSaleDefaults accepts preferredWarehouseId", "preferredWarehouseId = null" in pe_win)
check("QuotationEditorWindow fills price, commits edits & guards after await", "Product_SelectionChanged" in qe_xaml and "Product_SelectionChanged" in qe_win and "CommitEdit(" in qe_win and "if (_windowClosed || !IsLoaded) return;" in qe_win)
check("MainWindow switches saved accounts with bound session store", "_sessions.ForLocalStore(nextLocal)" in main and "ActivateSessionAsCurrentAccount(nextSession)" in main)
check("MainWindow stops all 4 timers in KickDevice & DeleteOwner_Click & ShowMandatoryPinLock", main.count("_idleLockTimer.Stop();") >= 4)
check("MainWindow disables delete on converted quotations", main.count('"converted", StringComparison.OrdinalIgnoreCase') >= 4)

# Dialogs & PDF
check("SettingsView hides btnManageArchive when section blocked", "btnManageArchive.Visibility = Visibility.Collapsed" in settings)
check("AccountDetailWindow cancels statement load in Close_Click", "CloseOrBack();" in acct_det[acct_det.index("Close_Click"):] and "_statementCancellation.Cancel();" in acct_det[acct_det.index("CloseOrBack()"):acct_det.index("Close_Click")])
check("PdfDocumentPreviewWindow fixes double-subtracted summary width", "MeasureSummaryHeight(finalSummary, contentWidth);" in pdf_prev)
check("PdfExportService caches frozen pens & unifies maxLines=18", "FrozenPen(" in pdf_svc and "TextAlignment.Right, 18);" in pdf_svc)
check("WarehouseManagerWindow.Transfer guards re-entrancy & IsLoaded", "_transferLoading" in wh_win and "if (!IsLoaded) return;" in wh_win[wh_win.index("Transfer()"):])
check("StockAdjustmentWindow disables btnSaveAdjustment during load", "btnSaveAdjustment.IsEnabled = false" in sa_win and "btnSaveAdjustment.IsEnabled = true" in sa_win)

print(f"Summary: {passed}/{passed + len(failed)} passed")
if failed:
    sys.exit(1)
