#!/usr/bin/env python3
"""Focused static regression checks for the Windows 1.3.80 Part-2 P1 repairs."""
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]

def read(rel):
    p = ROOT / rel
    if not p.is_file():
        raise AssertionError(f"missing file: {rel}")
    return p.read_text(encoding="utf-8")

checks = []
def check(name, condition):
    checks.append((name, bool(condition)))

session = read("Services/SessionService.cs")
paths = read("Infrastructure/FirebasePaths.cs")
permissions = read("Models/FirebaseSession.cs")
users = read("Views/UsersPermissionsWindow.xaml.cs")
rest = read("Infrastructure/FirebaseRestClient.cs")
local = read("Infrastructure/LocalStore.cs")
sync = read("Services/CloudSyncService.cs")
accounting = read("Domain/AccountingEngines.cs")
party = read("Domain/PartyTransactionEngine.cs")
daily_journal = read("Domain/DailyJournalEntryEngine.cs")
annual = read("Domain/AnnualClosingEngine.cs")
daily_policy = read("Domain/DailyClosingDeletionPolicy.cs")
workspace = read("Services/AccountingWorkspaceService.cs")
posting = read("Domain/InvoicePostingEngine.cs")
quick_sale = read("Views/QuickSaleWindow.cs")
invoice_editor = read("Views/InvoiceEditorWindow.xaml.cs")
quotation = read("Views/QuotationEditorWindow.xaml.cs")
product_editor = read("Views/ProductEditorWindow.xaml.cs")
stock_adjustment = read("Views/StockAdjustmentWindow.xaml.cs")
products_view = read("Views/Pages/ProductsView.xaml.cs")
main = read("Views/MainWindow.xaml.cs")
team_chat = read("Views/TeamChatView.cs")
assistant = read("Domain/LocalAssistantEngine.cs")
recap = read("Domain/SmartRecapEngine.cs")
ai = read("Services/AiProviderService.cs")
daily_cash = read("Views/DailyCashClosingWindow.cs")
account_detail = read("Views/AccountDetailWindow.xaml.cs")
phone = read("Services/PhoneProgrammingService.cs")

# Auth/session/device permissions.
resolve_start = session.find("private async Task<FirebaseSession> ResolveDirectorySessionAsync")
resolve_end = session.find("private async Task ClearPriorOwnerDeviceKickAsync")
resolve = session[resolve_start:resolve_end]
owner_start = resolve.find("session.IsOwner = true; session.IsSubUser = false")
owner_resolve = resolve[owner_start:] if owner_start >= 0 else ""
check("P1 auth: owner reauthorization clears kick, tombstone and forceLogout before authorization", "ClearPriorOwnerDeviceKickAsync(session)" in owner_resolve and '"devices/" + id + "/forceLogout"] = false' in session and owner_resolve.find("ClearPriorOwnerDeviceKickAsync(session)") < owner_resolve.find("EnsureDeviceAuthorizationAsync(session)"))
check("P1 auth: registration writes user_devices and owner kick clear", '"user_devices/" + FirebasePaths.Sanitize(session.Uid) + "/" + id' in session and 'updates["kicked_devices/" + id]' in session)
kick_method = session[session.find("public async Task KickDeviceAsync"):session.find("public async Task<JObject> CreateSubUserAsync")]
self_unregister = kick_method[kick_method.find("if (isSelfSubUser)"):kick_method.find("if (!isSelfSubUser)")]
check("P1 auth: voluntary sub-user unregister does not create kick record", "isSelfSubUser" in self_unregister and "kicked_devices/" not in self_unregister)
check("P1 auth: sub-user reactivation clears kick/deleted-device markers", "clearKickedDevices" in session and 'kickUpdates["deleted_items/devices/" + cleanId]' in session)
check("P1 permissions: customer/supplier access implies accounts collection", all(x in paths for x in ('"view_customers"', '"manage_customers"', '"view_suppliers"', '"manage_suppliers"')))
check("P1 permissions: daily repayment schedules are readable", 'cols.Add("dailyRepaymentSchedules")' in paths)
check("P1 permissions: daily ops reads include journal/closing/printing records", 'cols.Add("dailyJournalEntries")' in paths and 'cols.Add("dailyClosings")' in paths and 'cols.Add("printingCopyRecordsV31")' in paths)
check("P1 permissions: FirebaseSession.Can guards blank/null and implies account access", "String.IsNullOrWhiteSpace(key)" in permissions and 'String.Equals(key, "view_accounts"' in permissions and 'String.Equals(key, "manage_accounts"' in permissions)
check("P1 permissions: sub-user state parsing handles booleans and numeric/string values", "IsEnabledUser" in users and "ReadBool" in users and 'updated["clearKickedDevices"] = true' in users)

# Outbox, wipe epoch, backup locking and tombstones.
check("P1 sync: trusted server time offset and monotonic timestamp", "UpdateServerTimeOffset" in rest and "TrustedServerNowMs" in rest and "Interlocked.CompareExchange" in rest)
check("P1 sync: store PATCH embeds storeUpdatedAt in queued payload", 'cloned["storeUpdatedAt"]' in sync and 'mutation.RawJson = patch.ToString(Formatting.None)' in local)
check("P1 sync: remote wipe reuses full wipe collection list plus notification state", "SessionService.WipeCollections()" in sync and '"notifications_outbox"' in sync and '"notificationsReadState"' in sync)
check("P1 sync: stale node cleanup preserves store/meta/roomWipeMeta", '"roomWipeMeta"' in local[local.find("RemovePendingAndNodeIfNoNewer"):local.find("RemovePendingAndNodeIfNoNewer") + 1800])
backup_method = sync[sync.find("public int ImportBackup"):sync.find("private static void ReadBackupCollections")]
check("P1 sync: ImportBackup validates by streaming outside the lock and locks only the final atomic commit",
      "JsonTextReader" in backup_method and "ReadBackupCollectionValue" in backup_method and
      "_syncLock.Wait();" in backup_method and backup_method.rfind("_syncLock.Wait();") > backup_method.find("if (changes.Count == 0)") and
      "CommitBatch(changes);" in backup_method and "finally { _syncLock.Release(); }" in backup_method)
check("P1 sync: automatic recurring tombstone transient failures propagate", "Transient network/timeout/5xx failures must retry" in sync and "throw;" in sync[sync.find("Transient network/timeout/5xx failures must retry") - 300:sync.find("Transient network/timeout/5xx failures must retry") + 500])
check("P1 sync: wipe epoch GETs are parallel", "Task.WhenAll(wipeTask, metaTask)" in sync)
check("P1 sync: push drains multiple bounded batches and stops on retryable failure", "while (completedBatches < 1000)" in sync and "_local.GetPending(300)" in sync and "if (batchRetryableFailure) return" in sync)

# Accounting engines and date/culture.
check("P1 accounting: numeric JTokens parsed without locale-sensitive ToString", "TryParseDecimalToken" in accounting and "CultureInfo.InvariantCulture" in accounting)
check("P1 accounting: negative stock WAC rejects with null when disallowed", "!allowNegativeStock" in accounting and "return allowNegativeStock ? currentCost : (double?)null" in accounting)
check("P1 accounting: composite-product arrays tolerate null and null entries", "products ?? new List<JObject>()" in accounting and ".Where(x => x != null)" in accounting)
check("P1 dates: party transactions use the shared strict date parser and reject invalid values", "ServiceDailyInvoiceEngine.NormalizeDateStrict(date)" in party and "التاريخ مفقود أو غير صالح" in party and "DateTime.TryParseExact" in party)
check("P1 dates: daily journal accepts 12h/24h minute/second formats", "h\\:mm\\:ss" in daily_journal and "hh\\:mm\\:ss" in daily_journal and "NormalizeNumericText" in daily_journal)
check("P1 dates: annual close delegates to the strict shared parser with Arabic/Persian digit normalization", "NormalizeDateStrict" in annual and "IsMutationDateLocked" in annual and "ServiceDailyInvoiceEngine.NormalizeDateStrict(date)" in annual and "\\u0660" in read("Domain/ServiceDailyInvoiceEngine.cs") and "\\u06F0" in read("Domain/ServiceDailyInvoiceEngine.cs"))
check("P1 dates: daily close deletion normalizes local numerals", "NormalizeNumericText" in daily_policy)

# Workspace, invoicing and warehouse logic.
check("P1 workspace: restore prorates remaining purchase-line total", "remainingQty / qty" in workspace and 'line["total"]' in workspace)
check("P1 workspace: annual close includes custom account categories", 'store["customAccountCategories"]' in workspace and "balanceSheetCategories.Add(customId.Trim())" in workspace and 'StartsWith("custom_"' in workspace)
check("P1 workspace: non-owner product categories are local-only", "PatchLocalOnly(\"store\", \"__root__\"" in workspace)
check("P1 workspace: quotation conversion checks permission before default mutations", workspace.find("EnsureDefaultStructuresCore();", workspace.find("ConvertQuotationToInvoiceCore")) > workspace.find("UnauthorizedAccessException", workspace.find("ConvertQuotationToInvoiceCore")))
check("P1 invoice: changed purchase net cost checks later stock activity", "changedProductIds" in posting and "EnsureNoLaterActivity" in posting)
check("P1 invoice: paymentTxId is preserved and independently validated", '"paymentTxId"' in posting and "linkedPayment" in posting)
check("P1 invoice: timestamp extraction falls back to id and updatedAt", "ExtractTimestamp" in posting and 'S(obj, "id", "")' in posting and 'N(obj, "updatedAt", 0d)' in posting)
check("P1 invoice: Delete key does not remove basket row while editing text", "TextBoxBase" in quick_sale and "e.Handled = true" in quick_sale)
check("P1 invoice: Enter uses selected product when text matches selection", "SelectedItem" in invoice_editor and "ProductPick" in invoice_editor)
check("P1 quotation: header discount reduces total", '"discount"' in quotation and "quotationSubtotal - quotationDiscount" in quotation)
check("P1 warehouse: product editor, stock adjustment and products list distinguish empty map from missing WH-MAIN", "hasMap" in product_editor and "hasMap" in stock_adjustment and "hasMap" in products_view)

# Archive, async lifecycle, assistant and AI.
check("P1 archive: restore requires archive permission and entity permission", "CanRestoreArchiveEntity" in main and "manage_trash_archive" in main)
check("P1 async: guarded async-void entry points catch failures", "catch (Exception ex)" in main and "OpenInvoicePreviewFromLedger" in main and "DeleteClosing_Click" in main)
check("P1 chat: unload cancels lifecycle and stops polling", "_lifecycleCancellation.Cancel()" in team_chat and "_pollTimer.Stop()" in team_chat and "lifecycle.IsCancellationRequested" in team_chat)
check("P1 assistant: debtor/creditor signs and deleted status are correct", 'Parse(x.Total) < -0.005d' in assistant and 'Parse(x.Total) > 0.005d' in assistant and '"deleted"' in assistant)
check("P1 recap: taxIncluded, return transaction and deleted invoice rules", "taxIncluded" in recap and "returnTransactions" in recap and '"deleted"' in recap)
check("P1 AI: provider exception text redacted without raw inner exception", "Redact(ex.ToString(), apiKey)" in ai and "new InvalidOperationException(Redact(ex.ToString(), apiKey))" in ai)
check("P1 AI: outbound AI prompt/context PII sanitized and context permission-filtered", "SanitizeExternalAiText" in main and "BuildPermissionFilteredAiContext" in main and "manage_cashboxes" in main)

# Daily close, account detail concurrency and ADB fallback.
check("P1 daily cash: decimal conversion is guarded by finite/range check", "SafeRound" in daily_cash and "MaxSafeAmount" in daily_cash and "Double.IsNaN" in daily_cash and "Double.IsInfinity" in daily_cash)
check("P1 account detail: Application.Current null is guarded", "Application.Current == null" in account_detail)
check("P1 account detail: background statement uses a deep-copied account snapshot", "_account.DeepClone()" in account_detail and "AccountSnapshot" in account_detail)
check("P1 ADB: factory reset is sent once and result=0 is not retried with a second destructive command", "shell am broadcast -p android --receiver-foreground -a android.intent.action.FACTORY_RESET" in phone and "لم يُرسل أمر بديل" in phone and "result=0" in phone and "MASTER_CLEAR" not in phone)

failed = [name for name, ok in checks if not ok]
for name, ok in checks:
    print(("PASS" if ok else "FAIL") + ": " + name)
print(f"RESULT: {len(checks)-len(failed)} passed, {len(failed)} failed")
if failed:
    sys.exit(1)
