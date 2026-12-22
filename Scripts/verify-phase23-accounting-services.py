#!/usr/bin/env python3
"""Static source contracts for accounting-service snapshot consistency and dispatcher-safe usage."""
from pathlib import Path
import re
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
SERVICE = (ROOT / "Services/AccountingWorkspaceService.cs").read_text(encoding="utf-8-sig")
MAIN = (ROOT / "Views/MainWindow.xaml.cs").read_text(encoding="utf-8-sig")
QUICK = (ROOT / "Views/QuickSaleWindow.cs").read_text(encoding="utf-8-sig")
PROJECT_CS = "\n".join(path.read_text(encoding="utf-8-sig") for path in (ROOT / "Views").rglob("*.cs"))

def method_body(source, signature, next_signature=None):
    start = source.find(signature)
    if start < 0:
        raise SystemExit("FAIL: missing method " + signature)
    if next_signature:
        end = source.find(next_signature, start + len(signature))
    else:
        match = re.search(r"\n        (?:public|private|internal|protected) ", source[start + len(signature):])
        end = start + len(signature) + match.start() if match else len(source)
    if end < 0:
        end = len(source)
    return source[start:end]

def check(label, condition):
    if not condition:
        raise SystemExit("FAIL: " + label)
    print("PASS: " + label)

# Invoice/return/journal services should consume one store snapshot per business operation.
save_invoice = method_body(SERVICE, "public InvoicePostingResult SaveInvoice(", "public InvoicePostingResult AppendFloatingQuickSaleItems(")
check("SaveInvoice reuses one store snapshot for annual lock, posting, and category changes",
      "ReadWorkspaceSnapshot" in save_invoice and save_invoice.count("ReadStore()") == 0 and "EnsureMutationDateAllowed" in save_invoice and "storeSnapshot, userName" in save_invoice)
quick_sale = method_body(SERVICE, "public InvoicePostingResult AppendFloatingQuickSaleItems(", "private static bool HasPositiveValues(")
check("Floating quick sale validates the same store snapshot used for its posting engine",
      "ReadWorkspaceSnapshot" in quick_sale and quick_sale.count("ReadStore()") == 0 and "EnsureMutationDateAllowed(date" in quick_sale)
commit_return = method_body(SERVICE, "public void CommitInvoiceReturn(", "public void SaveServiceOrder(")
check("Invoice return re-reads the live invoice in a multi-collection snapshot",
      'ReadWorkspaceSnapshot("invoices", "accounts", "products", "stockMovements", "transactions", "dailyClosings")' in commit_return and 'snapshot["invoices"].FirstOrDefault' in commit_return)
check("Invoice return uses the same store snapshot for both date locks and posting",
      "ReadWorkspaceSnapshot" in commit_return and commit_return.count("ReadStore()") == 0 and commit_return.count("storeSnapshot") >= 4)
save_tx = method_body(SERVICE, "public void SaveTransaction(", "public void SaveProduct(")
check("Manual journal save validates date and existing record using snapshots",
      'ReadWorkspaceSnapshot("accounts", "invoices", "transactions", "dailyClosings")' in save_tx and "storeSnapshot" in save_tx and "transactionSnapshot" in save_tx)

# Service/printing invoices share one settings object while rebuilding generated daily invoices.
save_service = method_body(SERVICE, "public void SaveServiceOrder(", "public void DeleteServiceOrder(")
check("Service order save reads settings once and reuses them for each impacted day",
      "ReadWorkspaceSnapshot" in save_service and save_service.count("ReadStore()") == 0 and "serviceStore" in save_service and "BuildDailyServiceInvoiceChanges" in save_service)
delete_service = method_body(SERVICE, "public void DeleteServiceOrder(", "public void SavePrintingCopyRecord(")
check("Service order delete reuses settings and the original parsed collections",
      "ReadWorkspaceSnapshot" in delete_service and delete_service.count("ReadStore()") == 0 and "serviceStore" in delete_service)
save_print = method_body(SERVICE, "public void SavePrintingCopyRecord(", "public void DeletePrintingCopyRecord(")
check("Printing/copy save shares one settings snapshot across old and new daily invoices",
      "ReadWorkspaceSnapshot" in save_print and save_print.count("ReadStore()") == 0 and "serviceStore" in save_print)
delete_print = method_body(SERVICE, "public void DeletePrintingCopyRecord(", "private IList<LocalMutation> BuildDailyServiceInvoiceChanges(")
check("Printing/copy delete shares one settings snapshot with daily invoice rebuild",
      "ReadWorkspaceSnapshot" in delete_print and delete_print.count("ReadStore()") == 0 and "serviceStore" in delete_print)

# Archive deletion must not repeat full table reads after the archive snapshot exists.
hard_delete = method_body(SERVICE, "public void HardDeleteArchivedEntity(", "public void DeleteDailyJournalEntry(")
check("Hard archive delete builds one dependency snapshot before checking references",
      'ReadWorkspaceSnapshot("dailyClosings", "accounts", "products", "invoices", "transactions"' in hard_delete and "archiveSnapshot" in hard_delete)
check("Hard delete of archived daily closing reuses the already-read archive snapshot",
      "DeleteDailyClosingFromSnapshot(id, now, archiveSnapshot, storeSnapshot)" in hard_delete)
helper = method_body(SERVICE, "private void DeleteDailyClosingFromSnapshot(", "public AnnualClosingEstimate PreviewAnnualClosing(")
check("Daily closing deletion preserves 24-hour policy, annual lock, transaction deletion, and tombstone",
      all(x in helper for x in ["DailyClosingDeletionPolicy.CanHardDelete", "EnsureMutationDateAllowed", 'LocalMutation.Delete("dailyClosings"', 'LocalMutation.Delete("transactions"', 'deletedClosingIdsV37']))

# Smaller service operations should avoid loading the same collection twice.
set_default = method_body(SERVICE, "public void SetDefaultWarehouse(", "public void DeleteWarehouse(")
check("Default warehouse update reads the warehouse collection once",
      set_default.count('ReadCollection("warehouses")') == 1 and "foreach (var item in warehouses)" in set_default)
settle = method_body(SERVICE, "public void SettleDailyJournalEntry(", "public void ArchiveDailyJournalEntry(")
check("Daily journal settlement reuses one journal and settings snapshot",
      "ReadWorkspaceSnapshot" in settle and settle.count("ReadStore()") == 0 and "storeSnapshot" in settle)
archive_journal = method_body(SERVICE, "public void ArchiveDailyJournalEntry(", "public void RestoreDailyJournalEntry(")
check("Daily journal archive reuses one journal and settings snapshot",
      "ReadWorkspaceSnapshot" in archive_journal and archive_journal.count("ReadStore()") == 0 and "storeSnapshot" in archive_journal)

# Ensure earlier introduced declaration mistakes cannot silently recur.
check("No self-referential local declarations remain in accounting services",
      not re.search(r"\bvar\s+(\w+)\s*=\s*\1\s*;", SERVICE))
check("USB/HID barcode support remains unchanged and camera scanning is not introduced",
      "USB/HID" in QUICK and "باركود USB" in QUICK and "CameraBarcode" not in PROJECT_CS)

# Project targets and key XAML remain parseable.
for rel in ["App.xaml", "Views/MainWindow.xaml", "Views/Pages/ProductsView.xaml", "Views/Pages/InvoicesView.xaml"]:
    ET.parse(ROOT / rel)
    print("PASS: XAML XML parse " + rel)
project = (ROOT / "Rashidi.Accountant.Windows.csproj").read_text(encoding="utf-8-sig")
check("Framework and 32-bit target remain compatible with requested Windows baseline",
      "v4.8" in project and "x86" in project and "LangVersion" in project and "7.3" in project)
print("RESULT: PHASE 23 ACCOUNTING SERVICE STATIC CHECKS PASSED")
print("LIMITATION: static/source validation only; this script does not compile C#, exercise SQLite transactions, Firebase sync, or profile a Windows 7 x86 machine.")
