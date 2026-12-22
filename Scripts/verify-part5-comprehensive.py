#!/usr/bin/env python3
"""Part 5 targeted NEW-bug sweep. Static source checks only; not a C# compiler/runtime test."""
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[1]

def read(rel):
    return (ROOT / rel).read_text(encoding='utf-8-sig', errors='replace')

def check(condition, message):
    if not condition:
        raise SystemExit('FAIL: ' + message)
    print('PASS: ' + message)

pin = read('Views/PinLockWindow.xaml.cs')
err = read('Services/ErrorReporter.cs')
phone = read('Services/PhoneProgrammingService.cs')
cloud = read('Services/CloudSyncService.cs')
local = read('Infrastructure/LocalStore.cs')
ai = read('Services/AiProviderService.cs')
main = read('Views/MainWindow.xaml.cs')
bulk = read('Models/BulkObservableCollection.cs')
reports = read('Domain/ReportsEngine.cs')
report_view = read('Views/Pages/ReportsView.xaml.cs')
date_picker = read('Services/DatePickerHelper.cs')
products = read('Views/MainWindow.xaml.cs')
warehouse = read('Views/ProductCatalogManagerWindows.cs')
settings = read('Views/Pages/SettingsView.xaml.cs')

# Local PIN verifier: unique random salt, PBKDF2-SHA256, bounded iterations, legacy migration.
check('RandomNumberGenerator.Create()' in pin and 'PinSaltBytes = 16' in pin,
      'PIN verifier uses a cryptographically random salt of at least 128 bits')
check('Rfc2898DeriveBytes(pin, salt, PinPbkdf2Iterations, HashAlgorithmName.SHA256)' in pin and 'PinPbkdf2Iterations = 150000' in pin,
      'PIN verifier derives PBKDF2-SHA256 with 150,000 iterations')
check('iterations < 50000 || iterations > 500000' in pin and 'FixedTimeEquals(expected, actual)' in pin,
      'PIN verifier bounds stored work factor and compares derived bytes in fixed time')
check('if (legacyPin) SavePin(candidate);' in pin and 'Legacy SHA-256 values are upgraded' in pin,
      'legacy PIN digest is upgraded only after successful verification')

# WPF UI-affinity and device-process lifecycle/path safety.
check('app.Dispatcher.CheckAccess()' in err and 'app.Dispatcher.BeginInvoke(show, DispatcherPriority.Normal)' in err and 'app.Dispatcher.Invoke(show' not in err,
      'ErrorReporter queues background MessageBox work without synchronously blocking a worker')
check('app.Dispatcher.BeginInvoke(copy, DispatcherPriority.Background)' in err and 'Clipboard.SetText' in err and 'Dispatcher.Invoke(copy' not in err,
      'ErrorReporter queues clipboard access on the WPF dispatcher without blocking worker threads')
check('SafeDirectorySegment(customerName' in phone and 'SafeDirectorySegment(category' in phone and 'Path.GetFullPath(Path.Combine(root' in phone,
      'phone customer/category paths are sanitized and normalized beneath the customer root')
check('"CON"' in phone and '"COM9"' in phone and '"LPT9"' in phone,
      'phone file paths reject Windows reserved device names')
run_process = phone.split('private static async Task<PhoneToolResult> RunProcessAsync', 1)[1].split('private string FindTool', 1)[0]
check('process.WaitForExit(3000)' in run_process and 'process.WaitForExit()' not in run_process,
      'phone subprocess termination uses bounded waits and no unbounded WaitForExit')
check('stdoutClosed' in run_process and 'stderrClosed' in run_process and 'drain.Wait(drainRemaining)' in run_process,
      'phone subprocess stdout/stderr drains are bounded after process exit')
check('try { output(args.Data); } catch' in run_process,
      'phone progress callback exceptions cannot stop pipe draining')

# Cloud data must fail closed instead of pruning/replacing good local data after malformed payloads.
pull = cloud.split('private async Task PullCollectionsAsync', 1)[1].split('// Reconcile pulled roomWipeEpoch', 1)[0]
check('بنية المجموعة السحابية' in pull and 'obj == null' in pull,
      'invalid Firebase collection roots stop the pull before local mutation')
check('أُوقف السحب لمنع حذف النسخة المحلية الصحيحة' in pull and 'try { incoming = JToken.Parse(str); }' in pull,
      'malformed remote JSON records fail closed rather than being skipped before pruneMissing')
backup = cloud.split('public int ImportBackup', 1)[1].split('private static long ReadUpdatedAt', 1)[0]
check('أُوقف استيراد النسخة الاحتياطية لمنع استعادة سجلات محذوفة سابقاً' in backup,
      'backup import refuses malformed local tombstone state')
check('تحتوي النسخة الاحتياطية على سجل غير كائني' in backup and 'يوجد سجل بلا معرف' in backup and 'AppendBackupRecord' in backup,
      'streamed backup import rejects malformed or identifier-less rows instead of silently dropping them')
check('_syncLock.Wait();' in backup and 'finally { _syncLock.Release(); }' in backup and 'CommitBatch(changes);' in backup,
      'backup import keeps exclusive sync lock and commits one validated batch')
check('GetQuarantineSummary(int maxItems)' in local and 'SELECT collection,node_id,last_error' in local,
      'local quarantine has a bounded diagnostic summary without reading raw payload JSON')
check('_local.GetQuarantineSummary(3)' in main and 'ErrorReporter.Sanitize(statusData.Item2)' in main,
      'status view shows bounded, sanitized quarantine diagnostics')

# AI cancellation must reach actual HTTP and stream reads, and stop when its view/app is abandoned.
check('CancellationToken cancellationToken = default(CancellationToken)' in ai and
      'Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)' in ai,
      'AI provider requests propagate cancellation into HttpClient.SendAsync')
check('stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)' in ai,
      'AI provider response-body reads are cancellable')
check('abandonedAiRequest.Cancel()' in main and 'aiCancellation.Cancel()' in main and 'AskAsync(provider, model, apiKey,' in main and 'safeContext, token)' in main,
      'AI request is cancelled when navigating away or closing the application')
check('ReferenceEquals(PageHost.Content, hub)' in main and 'requestCancellation.Dispose();' in main,
      'AI results are applied only to their live view and request cancellation resources are disposed')

# Correctness of dates, decorated numeric display, collection dispatcher, and report date range.
check("'\\u0660'" in date_picker and "'\\u06F0'" in date_picker and "ch == '/'" in date_picker,
      'DatePickerHelper normalizes Arabic/Persian digits and slash-separated dates')
check('DateTime.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture' in reports and 'var asOfText = asOf.ToString' in reports,
      'debt-aging report uses the selected end date rather than the machine current date')
check("valueText.IndexOf('(')" in reports and "text.IndexOf('(')" in report_view,
      'financial report summaries parse decorated عليه/له totals without counting the suffix')
check('_ownerDispatcher = Dispatcher.CurrentDispatcher' in bulk and '_ownerDispatcher.BeginInvoke(' in bulk and '_ownerDispatcher.CheckAccess()' in bulk and 'Interlocked.Increment(ref _replaceGeneration)' in bulk and 'Volatile.Read(ref _replaceGeneration)' in bulk and '_ownerDispatcher.Invoke(' not in bulk,
      'bulk observable collection snapshots are queued without deadlock and stale updates cannot overwrite newer data')
check('row.WarehouseQuantities.Keys.ToList()' in products and 'OccupiedWarehouseIds = mappedWarehouseIds' in products,
      'warehouse list display preserves explicitly mapped zero-quantity warehouses')
check('if (String.IsNullOrWhiteSpace(defaultId)) defaultId = "WH-MAIN"' in warehouse and 'existing.DeepClone()' in warehouse,
      'warehouse editor has WH-MAIN fallback and preserves existing metadata on edit')
check('if (!IsSectionAllowed(_section))' in settings and 'لا تملك صلاحية تعديل هذا القسم' in settings,
      'settings patch builder enforces section permission at the write boundary')

# Source safety / language-level gates.
config = read('Configuration/firebase.json')
check(not re.search(r'"apiKey"\s*:\s*"[^"\s]+"', config, re.I),
      'firebase.json does not embed a configured API key')
all_cs = '\n'.join(p.read_text(encoding='utf-8-sig', errors='replace') for p in ROOT.rglob('*.cs'))
check(not re.search(r'\busing\s+var\b|\?\?=|^\s*#nullable\b|\bswitch\s*\{', all_cs, re.M),
      'C# source avoids the requested C# 8+ syntax and retains LangVersion 7.3 compatibility')
print('RESULT: PART 5 COMPREHENSIVE NEW-BUG SWEEP PASSED.')
print('LIMITATION: static source assertions only; compilation and WPF/Firebase runtime tests require Windows/MSBuild.')
