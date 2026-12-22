#!/usr/bin/env python3
"""Static regression checks for Android-parity fixes in Windows Phase 20."""
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
def read(path): return (ROOT / path).read_text(encoding="utf-8-sig")
main = read("Views/MainWindow.xaml.cs")
session = read("Services/SessionService.cs")
sync = read("Services/CloudSyncService.cs")
workspace = read("Services/AccountingWorkspaceService.cs")
notif = read("Views/NotificationsCenterWindow.cs")
ai = read("Services/AiProviderService.cs")
checks = []
def check(ok, label): checks.append((bool(ok), label))

# Session/device/room revocation checks.
check("TimeSpan.FromSeconds(15)" in main and "_securityWatchTimer.Start()" in main and "_securityWatchTimer.Stop()" in main, "Foreground security watcher polls every 15 seconds and is stopped on close")
check("ValidateCurrentSessionSecurityAsync" in session and "GetFreshTokenAsync(session)" in session and "EnsureDeviceAuthorizationAsync(session)" in session, "Live session validation refreshes the token before checking device access")
check("FirebasePaths.RoomTombstone(session.OwnerRoomKey)" in session and "FirebasePaths.DeletedRoomGuard(session.OwnerRoomKey)" in session, "Session validation checks room tombstone and deleted-room guard")
check("RoomKickedDeviceItem" in session and "forceLogout" in session and "canAccess" in session and "isSuspended" in session, "Session validation checks kicked devices, force logout and sub-user access revocation")
check('if (IsPermissionDenied(ex))' in session and 'تعذر التحقق من صلاحية الحساب الفرعي بسبب رفض Firebase الوصول' in session and 'throw;' in session, "Sub-user session distinguishes Firebase permission denial from transient network outages")
check('session.IsSubUser && IsPermissionDenied(ex)' in session and 'RoomKickedDeviceItem(session.OwnerRoomKey, deviceId)' in session and session.index('RoomKickedDeviceItem(session.OwnerRoomKey, deviceId)') < session.index('RoomItem(session.OwnerRoomKey, "users", session.Uid)'), "Sub-user login tolerates a denied shared kick-list read but still checks its own authorization node")
check("FirebasePaths.RoomTombstone(session.OwnerRoomKey)" in sync and "FirebasePaths.DeletedRoomGuard(session.OwnerRoomKey)" in sync and sync.index("CheckRemoteRevocationAsync(session, token)") < sync.index("PushPendingAsync(session, token, currentWipeEpoch, localKnownEpoch)"), "Cloud sync checks both room deletion records before pushing pending mutations")
check('deviceBelongsToSession' in sync and 'IsKickSnapshotTargetingSession(kicked, session)' in sync and 'targetUid' in sync and 'kickedByUid' in sync, "Cloud revocation respects kick target UID and does not evict the owner who created the kick")
check('device != null && deviceBelongsToSession' in sync, "Device heartbeat updates never overwrite a device record owned by another signed-in UID")
check('session.IsSubUser && IsPermissionDenied(ex)' in sync and 'users", session.Uid' in sync and 'Permission denied' in sync, "Shared-device and kick-node permission denial stays indeterminate for sub-users while their own authorization node remains mandatory")
check('تعذر التحقق من صلاحية الحساب الفرعي بسبب رفض Firebase الوصول؛ أعد تسجيل الدخول أو راجع صلاحيات الحساب.' in sync and 'catch (Exception ex)' in sync, "Cloud sync converts only an explicit own-user authorization denial into revocation while preserving transient network failures")
check('if (device != null && deviceBelongsToSession)' in sync, "Device heartbeat updates never overwrite a device record owned by another signed-in UID")
check("catch (UnauthorizedAccessException ex)" in main and "HandleRemoteSessionRevocationAsync(ex.Message)" in main and "new AuthWindow()" in main, "Revocation is surfaced to the main window as an immediate session sign-out")
signout = main[main.index("private async void SignOut_Click"):main.index("private void MainWindow_PreviewKeyDown")]
signin = main[main.index("private async void SignInAgain_Click"):main.index("private void TopTab_Click")]
check(all(x in signout for x in ["_timer.Stop()", "_securityWatchTimer.Stop()", "_notificationsTimer.Stop()", "_idleLockTimer.Stop()"]), "Manual sign-out stops sync, security, notification and idle-lock timers")
check(all(x in signin for x in ["_timer.Stop()", "_securityWatchTimer.Stop()", "_notificationsTimer.Stop()", "_idleLockTimer.Stop()"]), "Switch-account flow stops all account-scoped timers")

# Notification read synchronization.
check('case "notifications_outbox": case "notificationsReadState": allowed = isOwner; break;' in sync, "Only the room owner may write shared notifications_outbox/notificationsReadState")
check('LocalMutation.Upsert("notifications_outbox", id, notification)' in main and '_sync.CommitBatch(mutations)' in main and 'notification["isRead"] = true' in main, "Owner read action upserts shared isRead markers in one batch")
check('notifications.read.' in main and 'NotificationReadMetaKey()' in main and '_local.SetMeta(NotificationReadMetaKey()' in main, "Transient alert and sub-user read markers remain isolated in the local profile meta key")
check("تُزامن مع أجهزة الغرفة" in notif and "المستخدم الفرعي" in notif, "Notification center explains owner-shared and sub-user-local read behavior")
check('BuildComputedActiveNotifications' in main and 'dailyJournalEntries' in main and 'creditLimitEnabled' in main and 'defaultMinStock' in main, "Notification feed computes live debt-limit, unpaid-journal and low-stock alerts from current records")
check('CompositeProductEngine.AvailableQuantity(product, products, "ALL")' in main and 'ComputeAccountBalances(accounts, transactions, false, invoices, store' in main, "Computed active notifications use canonical balances with deleted-invoice and annual-carry-forward filters")
check('activeTransient' in main and 'active-debt-' in main and 'active-journal-' in main and 'active-stock-' in main, "Transient computed alert read markers are local and do not create cloud log duplicates")
check('ClearLogRequested' in notif and 'canClearLog' in notif and 'التنبيهات النشطة المحسوبة من البيانات ستظل ظاهرة' in notif, "Owner-only notification log clearing requires explicit confirmation and leaves transient alerts intact")
check('RefreshAutomaticNotificationLog' in main and 'NOTIF_DJ_' in main and 'dayMs = 24L * 60L * 60L * 1000L' in main, "Desktop creates one stable overdue-journal notification after 24 hours and resolves it when the entry is no longer overdue")
check('createdAtTimestamp' in main and 'updatedAtTimestamp' in main and 'effectiveCreatedTimestamp()' in main and 'isEffectivelyPaid' in main and 'paidAmount' in main, "Overdue-journal age and paid-state rules match Android effectiveCreatedTimestamp and effectivePaid semantics")
check('smart_weekly_recap_' in main and 'smart_monthly_recap_' in main and 'smartRecapWeekEndDay' in main and 'smartRecapNotifyEnabled' in main, "Desktop generates deduplicated weekly and monthly recap notifications using the configured period boundaries")
check('end.Month.ToString(CultureInfo.InvariantCulture)' in main and 'end.ToString("yyyy_MM"' not in main and 'weekStartText' in main and 'monthStartText' in main, "Weekly and monthly recap IDs and period ranges match Android without zero-padded month IDs")
check('new NotificationsCenterWindow(windowRows, canClearNotificationLog)' in main and 'await Task.Run(() => GetVisibleNotifications())' in main and 'LocalMutation.Delete("notifications_outbox", id)' in main, "Owner notification log clearing is persisted through the cloud outbox while the notification snapshot is cached")

# AI provider model discovery and safe fallback parity.
check('DiscoverModelsAsync' in ai and 'generativelanguage.googleapis.com/v1beta/models?pageSize=1000' in ai and 'supportedGenerationMethods' in ai and 'generateContent' in ai, "AI discovers Gemini models that support generateContent")
check('api.groq.com/openai/v1/models' in ai and 'openrouter.ai/api/v1/models' in ai and 'pricing' in ai, "AI discovers Groq and OpenRouter live model catalogs and filters OpenRouter free models")
check('JsonBool(token, "active")' in ai and 'JsonBool(token, "deleted")' in ai and 'embedding' in ai, "Groq model discovery filters inactive, deleted and non-chat models")
check('candidates = candidates.Where' in ai and '.Take(4)' in ai and 'FallbackModels(provider)' in ai, "AI retries a bounded set of discovered or fallback models instead of requiring a manually valid model ID")
check('Redact(' in ai and 'value.Replace(apiKey' in ai and 'x-goog-api-key' in ai, "AI API keys use request headers and are redacted from provider errors")
check('TimeSpan.FromSeconds(120)' in ai and 'CancellationToken' in ai and 'Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)' in ai, "AI HTTP calls keep the 120-second timeout and propagate cancellation tokens through every request")

# Archive invoice restore and stock accounting.
check('case "invoice": await _workspace.RestoreArchivedInvoiceAsync(item.Id); break;' in main and 'RestoreArchivedInvoiceAsync' in workspace, "Invoice restore is exposed by the archive manager")
check('MoneyMath.B(invoice, "isArchived")' in workspace and 'isProgrammingAndPrintingDailyInvoiceV31' in workspace and 'EnsureMutationDateAllowed(date, "استعادة الفاتورة", store)' in workspace, "Invoice restore validates archived state, generated invoice protection and date lock")
check('returnedQuantities' in workspace and 'returnedLeft' in workspace and 'remainingQty' in workspace, "Invoice restore allocates returned quantities across original invoice lines")
check('compositeComponents' in workspace and 'compositeComponentCosts' in workspace and 'AggregateInvoiceStockRequirements' in workspace, "Invoice restore expands composite products from saved component snapshots")
check(all(x in workspace for x in ['laterInvoice', 'laterAdjustment', 'laterMovement', 'IsLaterAdjustment']), "Invoice restore refuses later invoice, adjustment or movement activity")
check('WeightedAverageInventoryEngine.RecalculateAverageCost' in workspace and 'رصيد مكون' in workspace and 'allowNegative' in workspace, "Invoice restore revalidates stock shortages and weighted-average cost")
check('paymentTxId' in workspace and 'MOV-RET-' in workspace and 'MOV-INV-' in workspace and '_sync.CommitBatch(mutations)' in workspace, "Invoice restore revives linked transactions and movement records in same mutation batch")
check('BuildDailyClosingRefreshMutations' in workspace and 'DailyClosingMetricsEngine.Calculate' in workspace and 'dailyClosings' in workspace and 'settlementDelta' in workspace, "Invoice restore refreshes active daily closes and their settlement vouchers atomically")
check('BuildDailyClosingRefreshMutationsAfterRestore(date, changedTransactions, null, now, snapshot, store)' in workspace and 'djEntryId' in workspace and 'RestoreDailyJournalEntry' in workspace and 'linkedIds.Contains((string)x["id"])' in workspace, "Daily-journal restore reactivates linked vouchers and refreshes the same-day close")
check('BuildDailyClosingRefreshMutationsAfterRestore(ServiceDailyInvoiceEngine.NormalizeDate((string)tx["date"])' in workspace, "Standalone manual transaction restore refreshes the same-day daily close")
check('BuildDailyClosingRefreshMutationsAfterBatch(day, generatedChanges' in workspace and 'x.Collection == "serviceOrders"' in sync and 'deliveredDate' in sync, "Delivered service restore rebuilds its generated invoice and refreshes the same-day close")
check('mutation.Collection == "dailyClosings"' in sync and 'dailyClosingId' in sync and 'TX-DC-' in sync, "Archive permission narrowly authorizes only same-date linked daily-close and settlement updates")
check('IsInvoiceRestoreLinkedMutationAllowed' in sync and 'IsArchiveRestoreMutationAllowed(x,' in sync and 'manage_trash_archive' in sync, "Archive-only permission allows only invoice-linked stock/ledger mutations")
check('isServiceSoftDeleteRestore' in sync and 'String.Equals(mutation.Collection, "serviceOrders"' in sync, "Soft-deleted service-order restore is a narrowly scoped same-batch anchor")
check('MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isDeleted")' in main and 'HasPermission("manage_trash_archive")' in main, "Restore action remains limited to archived, non-deleted invoices and archive permission")

# Source integrity.
for file in ["Views/MainWindow.xaml", "Rashidi.Accountant.Windows.csproj"]:
    try: ET.parse(ROOT / file); check(True, file + " parses as XML")
    except Exception as ex: check(False, file + " XML parse: " + str(ex))

failed = [label for ok, label in checks if not ok]
for ok, label in checks: print(("PASS: " if ok else "FAIL: ") + label)
print("RESULT: {} passed, {} failed".format(len(checks)-len(failed), len(failed)))
if failed: sys.exit(1)
print("LIMITATION: static source checks only. No Windows WPF compilation, Firebase integration test, or live runtime was executed.")
