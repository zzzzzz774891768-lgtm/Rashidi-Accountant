#!/usr/bin/env python3
"""Static regression checks for Windows 1.3.82 offline, sync and annual-closing repairs."""
from pathlib import Path
import re
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]

def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")

checks = []
def check(name, condition):
    checks.append((name, bool(condition)))
    print(("PASS: " if condition else "FAIL: ") + name)

session = read("Services/SessionService.cs")
model = read("Models/FirebaseSession.cs")
main = read("Views/MainWindow.xaml.cs")
sync = read("Services/CloudSyncService.cs")
ledger = read("Views/AccountDetailWindow.xaml.cs")
annual = read("Domain/AnnualClosingEngine.cs")
status = read("Views/Pages/StatusView.xaml")
main_xaml = read("Views/MainWindow.xaml")
preview = read("Views/PdfDocumentPreviewWindow.cs")
workflow = read(".github/workflows/build-windows.yml")

# Offline access must follow a previous online authentication and be bounded.
check("Session stores the timestamp of last successful online account/device validation",
      "LastOnlineValidatedUtc" in model and "lastOnlineValidatedUtc" in session)
check("Offline lease is bounded to seven days",
      "OfflineSessionMaximumAge = TimeSpan.FromDays(7)" in session and "nowUtc - lastValidated <= OfflineSessionMaximumAge" in session)
check("Offline mode requires uid, refresh token, id token, room and recognized account role",
      all(x in session for x in ["session.Uid", "session.RefreshToken", "session.OwnerRoomKey", "session.OwnerUid", "session.IdToken", "session.IsOwner", "session.IsSubUser"]))
check("Only transport errors can enter offline fallback; disk IO and authorization errors are not treated as network outages",
      "HttpRequestException" in session and "SocketException" in session and "UnauthorizedAccessException" not in session[session.index("IsTransientNetworkFailure"):session.index("GetLastOnlineValidation")] and "System.IO.IOException" not in session[session.index("IsTransientNetworkFailure"):session.index("GetLastOnlineValidation")])
check("Startup refreshes token and resolves directory/device authorization before accepting online session",
      session.index("await _auth.RefreshAsync(session)", session.index("RestoreSessionAsync")) < session.index("ResolveDirectorySessionAsync(session)", session.index("RestoreSessionAsync")))
check("Offline fallback is applied only after transient transport failure and valid lease",
      "if (!IsTransientNetworkFailure(ex) || !CanUseOfflineSession(session, DateTime.UtcNow))" in session)
check("Saved account switching follows the same bounded offline restore contract",
      "RestoreSavedAccountAsync" in session and session.count("CanUseOfflineSession(session, DateTime.UtcNow)") >= 2)
check("Old saved sessions retain a compatibility timestamp estimate from token expiry",
      "ExpiresAtUtc, DateTimeKind.Utc).AddMinutes(-59d)" in session)
check("Offline UI tells user the account is cached and remote permissions must be rechecked",
      "جلسة محفوظة محلياً" in main and "ستُراجع الصلاحيات عند عودة الإنترنت" in main)
check("Offline session keeps local workspace and explicitly warns that cloud writes are not sent",
      "لم تُرسل أي تغييرات إلى السحابة أثناء انقطاع الاتصال" in main)

# A cloud pull must never race ahead of unfinished local mutations or a room wipe.
check("Cloud pull starts only after outbox upload result is Completed",
      "PendingPushResult.Completed" in sync and sync.index("await PullCollectionsAsync(session, token)") > sync.index("await PushPendingAsync(session, token, currentWipeEpoch, localKnownEpoch)"))
check("Retryable local outbox failures block cloud pull",
      "PendingPushResult.RetryPending" in sync and "أوقفنا سحب البيانات السحابية" in sync)
check("Remote wipe found during push has a distinct stop result and updates local wipe epoch",
      "PendingPushResult.RemoteWipeApplied" in sync and "_local.SetMeta(\"roomWipeEpoch\", latestWipeEpoch.ToString())" in sync)
check("Outbox retries remain capped and failed items are quarantined rather than silently discarded",
      "MaxOutboxRetries = 5" in sync and "MovePendingToQuarantine(item, msg)" in sync)

# Statements and annual close must share Android closed-period rules.
check("Account ledger excludes records covered by an annual closing date range even without per-row closing id",
      "IsClosedByAnnualClosing(t, annualClosings)" in ledger and 'close["dateFrom"]' in ledger and 'close["dateTo"]' in ledger)
check("Account ledger still excludes individually tagged and already carried-forward opening entries",
      'transaction["annualClosingId"]' in ledger and 't, "openingBalanceAlreadyCarriedForward"' in ledger)
check("Annual close shows prior unclosed years, unclosed activity days and negative stock warnings",
      "priorUnclosedYears" in annual and "missingDays" in annual and "negativeProducts" in annual)
check("Status-page annual-close button opens the annual center and respects view/execute permission",
      'x:Name="btnAnnualClose"' in status and "الإغلاق السنوي" in status and
      'status.ShowAnnualClose' in main and 'status.AnnualCloseRequested += (s, e) => Navigate("annualClosings")' in main)
check("Authorized users have a global top-bar annual-close shortcut wired to the real close workflow",
      'x:Name="btnAnnualClosingQuick"' in main_xaml and 'Click="AnnualClosingQuick_Click"' in main_xaml and
      'await PerformAnnualClosingAsync();' in main and 'btnAnnualClosingQuick.Visibility' in main and
      'HasPermission("perform_annual_closing")' in main)
check("Drawer exposes separate direct routes for annual closing and annual archive",
      'Content="الإغلاق السنوي" Tag="annualClosings"' in main_xaml and
      'Content="الأرشيف السنوي" Tag="annualArchive"' in main_xaml and
      'case "annualClosings": return HasAnyPermission("view_annual_closing", "perform_annual_closing")' in main and
      'case "annualArchive": return HasPermission("view_annual_archive")' in main and
      'case "annualClosings": return new AnnualClosingCenterView(false)' in main and
      'case "annualArchive": return new AnnualClosingCenterView(true)' in main and
      'LoadAnnualClosingCenterAsync(annualCenterPage)' in main)
check("PDF preview body typography fits fixed row bounds after enlargement",
      "var textHeight = header ? 28.3 : 27.2" in preview and "LineHeight = fontSize + 0.5" in preview and "MaxHeight = textHeight" in preview)

# Workflow and source structure.
check("New regression verifier is part of Windows CI",
      "verify-phase27-offline-sync-annual-statement.py" in workflow)
try:
    ET.parse(ROOT / "Rashidi.Accountant.Windows.csproj")
    ET.parse(ROOT / "App.xaml")
    ET.parse(ROOT / "Views/MainWindow.xaml")
    ET.parse(ROOT / "Views/AccountDetailWindow.xaml")
    ET.parse(ROOT / "Views/Pages/StatusView.xaml")
    check("Core WPF XAML and project XML parse", True)
except Exception as exc:
    check("Core WPF XAML and project XML parse: " + str(exc), False)

passed = sum(ok for _, ok in checks)
failed = len(checks) - passed
print("RESULT: %d passed, %d failed" % (passed, failed))
print("LIMITATION: Source-level checks only. Run the Windows x86 MSBuild pipeline and live offline/revocation/PDF scenarios on Windows before production deployment.")
raise SystemExit(1 if failed else 0)
