#!/usr/bin/env python3
"""Focused static acceptance checks for the Windows 1.3.80 P2 repair part."""
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[1]

def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")

checks = []
def check(label, condition):
    checks.append((label, bool(condition)))

session = read("Services/SessionService.cs")
permissions = read("Views/UsersPermissionsWindow.xaml.cs")
auth = read("Views/AuthWindow.xaml.cs")
sync = read("Services/CloudSyncService.cs")
local = read("Infrastructure/LocalStore.cs")
metrics = read("Domain/DailyClosingMetricsEngine.cs")
workspace = read("Services/AccountingWorkspaceService.cs")
posting = read("Domain/InvoicePostingEngine.cs")
stock = read("Domain/StockAdjustmentEngine.cs")
movement = read("Views/ProductMovementWindow.xaml.cs")
main = read("Views/MainWindow.xaml.cs")
chat = read("Views/TeamChatView.cs")
smart = read("Domain/SmartRecapEngine.cs")
ai = read("Services/AiProviderService.cs")
vector = read("Services/VectorPdfDocumentWriter.cs")
aihub = read("Views/Pages/AIHubView.xaml.cs")
pdf = read("Services/PdfExportService.cs")
preview = read("Views/PdfDocumentPreviewWindow.cs")
accounts = read("Views/Pages/AccountsView.xaml.cs")
category = read("Views/CustomAccountCategoryEditorWindow.xaml.cs")
settings = read("Views/Pages/SettingsView.xaml.cs")
collection = read("Views/SettingsCollectionEditorWindow.cs")
journal = read("Views/DailyJournalEditorWindow.xaml.cs")
device = read("Services/DeviceToolsService.cs")
phone = read("Services/PhoneProgrammingService.cs")
network = read("Services/PhoneNetworkService.cs")
reporter = read("Services/ErrorReporter.cs")
source_ps = read("Scripts/verify-source.ps1")
service_order = read("Views/ServiceOrderEditorWindow.xaml.cs")
reports = read("Domain/ReportsEngine.cs")
account_editor = read("Views/AccountEditorWindow.xaml.cs")
manual_journal = read("Views/ManualJournalWindow.xaml.cs")
party_voucher = read("Views/PartyVoucherWindow.xaml.cs")

# 1–3: directory fail-closed, sub-user access state, and visible auth restore errors.
check("P2-01 sub-user invalid ownerUid fails closed", 'String.IsNullOrWhiteSpace(ownerUid)' in session and 'UnauthorizedAccessException' in session)
check("P2-02 forceLogout/canAccess reflected and restored consistently", 'ReadBool(value, "forceLogout", false)' in permissions and 'updated["canAccess"] = false' in permissions and 'updated["canAccess"] = !suspended' in permissions)
check("P2-03 AuthWindow reports restore failures with red/green status helper", 'SetStatusMessage(string message, bool isSuccess = false)' in auth and 'RestoreSessionAsync()' in auth and 'ErrorReporter.ReportOperational("استعادة الجلسة"' in auth and 'Brushes.Firebrick' in auth)

# 4–6: streamed backup permissions, notification pruning, and reusable SQLite commands.
check("P2-04 backup export checks permission and streams JSON", 'TryGetValue("manage_backups", out granted)' in sync and 'JsonTextWriter' in sync and 'WriteCollectionJsonValue' in sync)
check("P2-05 notification cache prunes only complete non-empty object snapshots and preserves empty/partial/null reads", 'ApplyRemoteNodes("notifications_outbox", nodes, completeSnapshot)' in sync and 'ApplyRemoteNodes("notificationsReadState", stateNodes, completeReadSnapshot)' in sync and 'completeSnapshot = false' in sync and 'completeReadSnapshot = false' in sync and "remoteOutboxToken == null || remoteOutboxToken.Type == JTokenType.Null" in sync and "remoteReadStateToken == null || remoteReadStateToken.Type == JTokenType.Null" in sync and "احتُفظ بالذاكرة المحلية دون مسح" in sync and '_local.ClearCollectionNodes("notifications_outbox")' not in sync and '_local.ClearCollectionNodes("notificationsReadState")' not in sync)
check("P2-06 ApplyRemoteNodes reuses SQLite commands", 'using (var pending = db.CreateCommand())' in local and 'using (var existing = db.CreateCommand())' in local and 'using (var save = db.CreateCommand())' in local and 'using (var del = db.CreateCommand())' in local)

# 7–10: protected accounts, returns permission, strict date checks, and corrupt JSON.
check("P2-07 protected system account fields cannot be changed", 'existing != null && CoreProtectedAccountIds.Contains(id)' in workspace and 'account["category"] = existing["category"]' in workspace and 'account["nature"] = existing["nature"]' in workspace)
check("P2-08 purchase_return requires manage_returns", 'purchase_return' in workspace and 'HasPermission("manage_returns")' in workspace)
check("P2-09 mutation date gate rejects blank or malformed dates", 'NormalizeRequiredMutationDate(date, operation ?? "تعديل البيانات")' in workspace and 'NormalizeRequiredMutationDate(date, "تحديث الإغلاق اليومي")' in workspace)
check("P2-10 corrupt local JSON is surfaced, not silently replaced", 'بيانات JSON محلية تالفة' in workspace and 'InvalidOperationException' in workspace)

# 11–14: invoice allocation, nonblank invoice IDs, stock recovery, and safe flags.
check("P2-11 invoice cost allocation accounts for rounding remainder", 'AllocatePurchaseCostValues' in posting and 'netValue - allocated' in posting and 'MoneyMath.Round' in posting)
check("P2-12 blank edit invoice ID generates a valid ID", 'String.IsNullOrWhiteSpace(editInvoiceId)' in posting and 'INV-' in posting)
check("P2-13 upward stock recovery from a negative balance is allowed", 'isUpwardRecoveryFromNegativeStock' in stock and 'allowNegative || isUpwardRecoveryFromNegativeStock' in stock)
check("P2-14 ProductMovement Flag safely handles null and text booleans", 'o == null' in movement and 'JTokenType.Boolean' in movement and 'StringComparison.OrdinalIgnoreCase' in movement)

# 15–18: info center is independent of AI permission; theme and chat performance fixes.
check("P2-15 infoCenter and info-only AI require an authenticated session while AI access remains permission-gated", 'case "infoCenter": return _session != null;' in main and 'case "aiAssistant": return _session != null && (HasPermission("use_ai_assistant") || String.Equals(_aiHubMode, "info"' in main and 'if (!CanOpenSection(requestedSection))' in main)
check("P2-16 theme refresh preserves actual selected top navigation", 'UpdateTopNavigation(_section);' in main)
check("P2-17 hot-path WPF brushes are frozen", 'brush.Freeze();' in main and 'brush.Freeze();' in chat and 'brush.Freeze();' in aihub and 'brush.Freeze();' in preview)
check("P2-18 team chat avoids forced polling scroll and skips unchanged rows", 'VerticalOffset >= _scroll.ScrollableHeight - 24' in chat and 'forceScrollToEnd || !_hasRenderedMessages || wasAtBottom' in chat and 'String.Equals(signature, _lastMessagesSignature, StringComparison.Ordinal)' in chat)

# 19–25: smart recap, AI provider model/pricing, vector PDF subsets, UI guard, and logo warnings.
check("P2-19 weekly range matches Saturday-start Android period", 'daysSinceStart' in smart and 'dt.DayOfWeek == weekStartDay' in smart and 'today.Date.AddDays(-1)' in smart)
check("P2-20 Gemini model prefix is normalized", 'NormalizeModel(provider, model)' in ai and 'value.Substring("models/".Length)' in ai)
check("P2-21 OpenRouter numeric pricing is converted safely", 'pricing["prompt"].ToString()' in ai and 'pricing["completion"].ToString()' in ai)
check("P2-22 PDF glyph subsets share one text matrix per fragment", 'var encodedRuns = registry.Encode(fragment.Text);' in vector and 'Append("BT 3 Tr 1 0 0 -1 ")' in vector and 'Append("ET\\n")' in vector)
check("P2-23 AI hub does not get stuck busy without a subscriber", 'PromptSubmitted == null' in aihub and 'if (_isSending || txtPrompt == null || PromptSubmitted == null' in aihub)
check("P2-24 preview and export logo fallbacks log decode errors", 'PDF logo decode warning' in pdf and 'PDF preview logo decode warning' in preview and 'PDF image conversion fallback' in vector)
check("P2-25 logo fallback remains non-fatal after warning", 'catch (Exception ex)' in pdf and 'return null;' in pdf and 'catch (Exception ex)' in preview and 'return null;' in preview)

# 26–32: ARGB/emoji, dirty settings, modal close, numeric guards, amount parsing, and subprocess wait.
check("P2-26 account category color and emoji survive editing", 'Int64.TryParse' in accounts and 'GetNextTextElement' in category and 'iconType' in category)
check("P2-27 settings retain dirty values across sub-list editor rebuild", 'ApplyControlValue' in settings and '_isDirty = true' in settings)
check("P2-28 async modal windows guard DialogResult after close", '_closed' in account_editor and 'ComponentDispatcher.IsThreadModal' in account_editor and '_closed' in manual_journal and '_closed' in party_voucher)
check("P2-29 settings collection rejects NaN and infinity through safe parser", 'MoneyMath.TryParseDoubleInput' in collection and '1000000000000d' in collection)
check("P2-30 journal editor reads amount through MoneyMath.D", 'MoneyMath.D(existing, "amount")' in journal)
check("P2-31 DeviceTools bounds pipe wait and never reads unfinished task result", 'outputTasks.Wait(1500)' in device and 'TaskStatus.RanToCompletion' in device)

# 33–35: section-10 P2 items, plus the nine supplementary findings.
all_process_calls = [line.strip() for path in ROOT.rglob("*.cs") for line in path.read_text(encoding="utf-8-sig", errors="replace").splitlines() if "Process.Start(" in line]
check("P2-32 section 10: Process.Start handles are disposed", len(all_process_calls) >= 6 and all("using (var launched" in line or line.startswith("using (var launched") or "using (var launched =" in line for line in all_process_calls))
check("P2-33 section 10: Android shell text and Windows argv use nested quoting", 'adbCommand = "shell " + Quote(adbCommand.Substring(6));' in phone and 'ShellQuote(profile.Apn)' in phone and 'ShellQuote(profile.Name)' in phone and 'private static string ShellQuote(string value)' in phone)
check("P2-34 section 3: daily service invoice ID prefix is counted", 'B(invoice, "isProgrammingAndPrintingDailyInvoiceV31") || S(invoice, "id").StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal)' in metrics and 'invoiceId.StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal)' in metrics)
check("P2-35 section 3: plural customers category is debit-side", 'String.Equals(category, "customers", StringComparison.OrdinalIgnoreCase)' in metrics)
check("Extra-01 WH-MAIN fallback is used only when the old warehouse map is empty", 'oldMap.Properties().Count() == 0 && Math.Abs(MoneyMath.D(existing, "currentQty")) > 0.000001d' in workspace)
check("Extra-02 TLS verifier accepts SecurityProtocol assignment and |=", 'SecurityProtocol\\s*\\|?=' in source_ps)
check("Extra-03 DeviceTools QuoteArgument preserves normal path backslashes", 'builder.Append(\'\\\\\', backslashes * 2 + 1)' in device and 'Replace("\\\\", "\\\\\\\\")' not in device)
check("Extra-04 ErrorReporter isolates regex timeout and lazily loads local apiKey", 'catch (RegexMatchTimeoutException) { return input; }' in reporter and 'match.Groups["key"]' in reporter and 'new Lazy<string>(LoadLocalFirebaseApiKey, true)' in reporter)
check("Extra-05 FullOwnerPermissions follows the complete permission catalog", 'GranularPermissionCatalog.All.ToDictionary(x => x.Key, x => true, StringComparer.Ordinal)' in session)
check("Extra-06 device registration writes user_devices index", '["user_devices/" + FirebasePaths.Sanitize(session.Uid) + "/" + id] = true' in session)
check("Extra-07 deliveredDate stores today's invariant ISO date", 'DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)' in service_order)
check("Extra-08 low_stock includes composite product available quantity", 'CompositeProductEngine.AvailableQuantity' in reports)
check("Extra-09 WAC rejects negative next value when negative stock is disabled", 'return allowNegativeStock ? currentCost : (double?)null;' in read("Domain/AccountingEngines.cs"))

network = read("Services/PhoneNetworkService.cs")
clock = read("Infrastructure/FirebaseRestClient.cs")
check("P2: network snapshot fails closed when airplane/data/Wi-Fi state cannot be read", all(token in network for token in ["!airplane.Success", "!data.Success", "!wifi.Success", "!registry.Success"]))
check("P2: APN preferred-state failure is not confused with an empty successful response", "noPreferredApn" in network and "String.IsNullOrWhiteSpace(preferText) || (!prefer.Success && !noPreferredApn)" in network)
check("P2: Firebase trusted clock accepts realistic Win7 skew above ten minutes but remains bounded", "maximumTrustedSkewMs = 5d * 365d * 24d * 60d * 60d * 1000d" in clock and ">10 minutes" in clock)

failed = [label for label, passed in checks if not passed]

for label, passed in checks:
    print(("PASS: " if passed else "FAIL: ") + label)
print("RESULT: %d passed, %d failed" % (len(checks) - len(failed), len(failed)))
if failed:
    sys.exit(1)
