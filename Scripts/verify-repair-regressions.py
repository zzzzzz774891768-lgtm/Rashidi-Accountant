#!/usr/bin/env python3
"""Static regression gates for the final Windows 1.3.80 repair pass.
This intentionally checks source contracts only; it is not a .NET/WPF runtime test.
"""
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[1]

def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")

checks = []
def check(name, ok):
    checks.append((name, bool(ok)))

service_dates = read("Domain/ServiceDailyInvoiceEngine.cs")
reports = read("Domain/ReportsEngine.cs")
smart = read("Domain/SmartRecapEngine.cs")
stock = read("Domain/StockAdjustmentEngine.cs")
annual = read("Domain/AnnualClosingEngine.cs")
local = read("Infrastructure/LocalStore.cs")
sync = read("Services/CloudSyncService.cs")
session = read("Services/SessionService.cs")
main = read("Views/MainWindow.xaml.cs")
phone = read("Services/PhoneProgrammingService.cs")
network = read("Services/PhoneNetworkService.cs")
chat = read("Views/TeamChatView.cs")
paths = read("Infrastructure/FirebasePaths.cs")
reporter = read("Services/ErrorReporter.cs")

# Dates and numerals: no malformed-input fallback to today's date.
check("Strict date parser rejects blank and malformed values", "String.IsNullOrWhiteSpace(value)" in service_dates and "return String.Empty" in service_dates)
check("Arabic and Persian numeral normalization exists", "\\u0660" in service_dates and "\\u06F0" in service_dates)
check("Reports reject invalid/missing range boundaries", "NormalizeDateStrict(fromDate)" in reports and "String.IsNullOrWhiteSpace(from)" in reports)
check("Daily journal, party movements and annual close share strict parser", "NormalizeDateStrict(date)" in read("Domain/DailyJournalEntryEngine.cs") and "NormalizeDateStrict(date)" in read("Domain/PartyTransactionEngine.cs") and "ServiceDailyInvoiceEngine.NormalizeDateStrict" in annual)

# Returns: return docs and their generated journal rows cannot be summed twice.
check("Reports exclude return-journal rows linked to return documents", "saleReturnDocumentIds" in reports and "purchaseReturnDocumentIds" in reports and "!saleReturnDocumentIds.Contains(S(x, \"invoiceId\"))" in reports)
check("Smart recap deduplicates linked return journal rows", "allActiveReturnDocumentIds" in smart and "linkedReturnInvoiceIds" in smart)

# Stock: upward adjustment follows Android configured unit cost; shortage uses WAC consistently.
check("Stock surplus follows configured product unit-cost method", "diff > 0d\n                ? resolvedUnitCost" in stock)
check("Stock shortage, adjustment record, journal and WAC share one weighted-average value", "(avgCost > 0d ? avgCost : resolvedUnitCost)" in stock and '["unitCost"] = adjustmentUnitCost' in stock and "var valueDelta = diff * adjustmentUnitCost" in stock and "RecalculateAverageCost(totalQty, avgCost, diff, valueDelta" in stock)
check("Stock adjustment and transaction IDs include random uniqueness suffix", '"ADJ-" + now.ToString' in stock and '"TX-ADJ-" + now.ToString' in stock and 'Guid.NewGuid().ToString("N")' in stock)
check("Historical inventory considers archived but non-deleted movements", "NonDeleted(stockMovements)" in annual)

# Sync and backup: failed cloud writes preserve local state and quarantine conflicts.
check("Quarantine does not delete local node or reset its timestamp", "DELETE FROM cloud_nodes" not in local[local.index("public void MovePendingToQuarantine"):local.index("public int GetQuarantinedCount") ] and "UPDATE cloud_nodes SET updated_at=0" not in local[local.index("public void MovePendingToQuarantine"):local.index("public int GetQuarantinedCount")])
check("Remote pulls cannot overwrite or prune quarantined local nodes", "if (Convert.ToInt32(quarantined.ExecuteScalar()) > 0) continue;" in local and "NOT EXISTS (SELECT 1 FROM sync_quarantine" in local)
check("Cloud backup import streams JSON and checks trailing tokens", "JsonTextReader" in sync and "if (json.Read()) throw new InvalidOperationException" in sync and "Task.Run(() => _sync.ImportBackup" in main)
check("Null/hidden notification snapshots do not clear local notification cache", "remoteOutboxToken == null || remoteOutboxToken.Type == JTokenType.Null" in sync and "remoteReadStateToken == null || remoteReadStateToken.Type == JTokenType.Null" in sync and "احتُفظ بالذاكرة المحلية دون مسح" in sync)

# Sessions, account wipe and fail-closed UI.
check("Session token refresh and signout share a serialization lock", "_tokenRefreshLock" in session and "await _tokenRefreshLock.WaitAsync" in session)
check("No-session sections fail closed", 'case "infoCenter": return _session != null;' in main and '_session != null && (HasPermission("use_ai_assistant")' in main)
check("Live permission refresh updates Settings, Dashboard, Products and Reports pages", "ApplyCurrentPagePermissions();" in main and "products.SetPermissions(" in main and "reports.ApplyReportPermissions(" in main and "dashboard.SetSectionPermissions(" in main and "settings.SetSectionPermissions(" in main)
check("Full data wipe is confirmed and re-authenticated", "new OwnerSecurityWindow(false)" in main and "WipeRoomAsync(_session, security.Password, security.Confirmation)" in main and "Math.Max(now, Math.Max(a, b) + 1L)" in read("Services/SessionService.cs") and "_local.ClearCollections(LocalWipeCollections(), epoch)" in read("Services/SessionService.cs"))

# Phone: one pinned serial, no duplicate factory reset, verified airplane/APN/data operations.
check("ADB serial is pinned and commands use explicit device target", "_selectedAdbSerial" in phone and '"-s " + Quote(serial)' in phone and "SelectedAdbSerial" in phone)
factory = phone[phone.index("FACTORY_RESET")-500:phone.index("FACTORY_RESET")+900]
check("Factory reset uses one modern broadcast and has no destructive fallback", "FACTORY_RESET" in factory and "MASTER_CLEAR" not in factory and factory.count("RunAdbAsync") <= 1)
check("Airplane mode restoration runs even on cancellation with its own bounded cleanup token and readback", "finally" in network and 'new CancellationTokenSource(TimeSpan.FromSeconds(25))' in network and 'cleanup.Token' in network and "settings get global airplane_mode_on" in network)
check("Mobile data and APN writes are verified by readback", network.count("settings get global mobile_data") >= 2 and "تعذّر التحقق من حذف النقطة" in network and "تم تفعيله كافتراضي" in network)
check("Dual-SIM ambiguous operator profiles are rejected rather than guessed", "اكتُشفت شريحتان برمزي مشغّل مختلفين" in network and "اكتُشفت شريحتان برمزي مشغّل مختلفين" in phone)

# Team-chat async context and local path parity.
check("Team chat fixes conversation identity before asynchronous token refresh", "var targetPath = CurrentPath();" in chat and "var targetUid = _session.Uid;" in chat and 'var targetPath = "chat_blocks/" + targetMyChatId + "/" + targetPeerId;' in chat and "GetFreshTokenAsync" in chat)
check("Windows Firebase room collection names match Android collection set", all(x in paths for x in ["accounts", "products", "invoices", "transactions", "stockMovements", "stockAdjustments", "dailyJournalEntries", "dailyClosings", "serviceOrders", "printingCopyRecordsV31", "quotations"]))
check("Background error messages dispatch without blocking worker threads", "Dispatcher.BeginInvoke" in reporter and "MessageBox.Show" in reporter)

failed = [name for name, ok in checks if not ok]
for name, ok in checks:
    print(("PASS: " if ok else "FAIL: ") + name)
print("RESULT: %d passed, %d failed" % (len(checks)-len(failed), len(failed)))
print("LIMITATION: Static source contracts only; no C# compiler, MSBuild, Windows runtime, Firebase emulator or physical phone was available.")
sys.exit(1 if failed else 0)
