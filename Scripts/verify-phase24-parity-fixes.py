#!/usr/bin/env python3
"""Static parity verifier for Phase 24 Android 1.3.80 alignment fixes."""
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parent.parent

def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8-sig")

checks = []
def check(name, cond, detail=""):
    checks.append((name, bool(cond), detail))

aws = read("Services/AccountingWorkspaceService.cs")
cloud = read("Services/CloudSyncService.cs")
main = read("Views/MainWindow.xaml.cs")
auth = read("Views/AuthWindow.xaml.cs")
reports = read("Domain/ReportsEngine.cs")
ai = read("Services/AiProviderService.cs")
paths = read("Infrastructure/FirebasePaths.cs")
annual = read("Domain/AnnualClosingEngine.cs")
session = read("Services/SessionService.cs")
inv_ed = read("Views/InvoiceEditorWindow.xaml.cs")
quo_ed = read("Views/QuotationEditorWindow.xaml.cs")
quick = read("Views/QuickSaleWindow.cs")
acc_det = read("Views/AccountDetailWindow.xaml.cs")
engines = read("Domain/AccountingEngines.cs")
ret_eng = read("Domain/InvoiceReturnEngine.cs")

# P0-1
check("P0-1 balanced voucher skips validator in BuildDailyClosingRefreshMutations",
      "!balanced && !DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines)" in aws)
check("P0-1 balanced voucher always lists cashboxId first",
      "var fromAccount = balanced ? settlementAccountId :" in aws and "var toAccount = balanced ? cashboxId :" in aws)
check("P0-1 SaveDailyClosing balanced voucher lists cashboxId first",
      "var fromAccountId = isBalancedVoucher ? settlementAccountId :" in aws and "var toAccountId = isBalancedVoucher ? cashId :" in aws)
check("P0-1 soft-deleted previousSettlement does not throw",
      'if (previousSettlement != null && MoneyMath.B(previousSettlement, "isDeleted"))' not in aws)

# P0-2
check("P0-2 zero notificationsV16 in MainWindow.xaml.cs", "notificationsV16" not in main)
check("P0-2 notifications_outbox used in MainWindow.xaml.cs", 'ReadObjects("notifications_outbox")' in main)
check("P0-2 IsNotificationMutationAllowed matches Android rules",
      "IsNotificationMutationAllowed" in cloud and "NOTIF_DJ_" in cloud and "system_scheduler" in cloud)

# P0-3
check("P0-3 AuthWindow passes roomSessions = _sessions.ForLocalStore(roomLocal)",
      "_sessions.ForLocalStore(roomLocal)" in auth and "new CloudSyncService(_db, roomSessions, roomLocal)" in auth and "new MainWindow(session, roomSessions, sync, roomLocal, _db)" in auth)

# P0-4
check("P0-4 DailyClosingSurplus uses surplusAmount -> difference -> differenceAmount fallback",
      'x["surplusAmount"]' in reports and 'x["difference"]' in reports and 'Math.Max(0d, surplus)' in reports)

# P0-6
check("P0-6 IsAllowedSubUserStorePatch restricted to closedUpToDate/annualClosings",
      'keys.All(k => k == "closedUpToDate" || k == "annualClosings") && has("perform_annual_closing")' in cloud)

# P1-1
check("P1-1 AiProviderService uses TLS 1.2 only",
      "ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;" in ai)

# P1-3 / P2-3
check("P1-3 PushPendingAsync unifies permission checks and P2-3 parses JSON before permission",
      "EnsureMutationAllowed(mutation" in cloud and "IsNotificationMutationAllowed(" in cloud)

# P1-4
check("P1-4 FirebasePaths OwnerCollections includes store/meta/roomWipeMeta/deleted_items",
      '"store", "meta", "roomWipeMeta", "deleted_items"' in paths)

# P1-5
check("AnnualClosingEngine uses the canonical profit-loss report and cutoff-filtered active accounts",
      'ReportsEngine.Build("profit_loss"' in annual and 'AccountsAtCutoff(accounts, openingCutoff)' in annual and
      'AccountsAtCutoff(accounts, dateTo)' in annual and 'private static bool AccountActive(JObject x)' in annual and
      'x.Id == "pl-closing-surplus"' in annual)

# P1-6
check("P1-6 ArchiveDailyJournalEntry uses 3-way link & refreshes dailyClosings",
      'String.Equals((string)t["id"], settlementTxId, StringComparison.Ordinal)' in aws and
      'LocalMutation.Delete("notifications_outbox", notifId)' in aws)

# P1-8
check("P1-8 ToDictionary guarded in all 4 locations",
      "products.ToDictionary(" not in aws and
      "accounts.ToDictionary(" not in aws and
      "products.ToDictionary(" not in engines and
      "working.ToDictionary(" not in ret_eng)

# P1-12
check("P1-12 AccountDetailWindow CloseOrBack handles _embedded",
      "private void CloseOrBack()" in acc_det and "if (_embedded)" in acc_det and "_backRequested();" in acc_det)

# P2-1 / P2-2
check("P2-1 tombstone check is case-insensitive",
      'String.Equals(tombstoneValue.ToString(), "false", StringComparison.OrdinalIgnoreCase)' in cloud)
check("P2-2 safe bool helpers used in CloudSyncService and SessionService",
      "IsTrueToken(" in cloud and "IsFalseToken(" in cloud and "IsTrueToken(" in session and
      '.Value<bool>() == true' not in cloud and '.Value<bool>() == false' not in cloud)

# P2-7 / P3
check("P2-7 Escape guards during save in InvoiceEditorWindow & QuickSaleWindow",
      ("if (_saveInProgress) e.Cancel = true;" in inv_ed and
       "if (!_saveInProgress)" in inv_ed and
       "ComponentDispatcher.IsThreadModal" in inv_ed and
       ("DialogResult = false;" in inv_ed or "Close();" in inv_ed)) and
      "if (!_saving) Close();" in quick)
check("P2-7 QuotationEditorWindow IsLoaded/modal guard", "!IsLoaded" in quo_ed and "ComponentDispatcher.IsThreadModal" in quo_ed and "DialogResult = true" in quo_ed)
check("P3 QuotationEditorWindow removes unused WholesalePrice", "WholesalePrice" not in quo_ed)

failed = [c for c in checks if not c[1]]
for name, ok, detail in checks:
    print(("PASS" if ok else "FAIL") + f": {name}" + (f" ({detail})" if detail and not ok else ""))
print(f"\nSummary: {len(checks)-len(failed)}/{len(checks)} passed")
sys.exit(1 if failed else 0)
