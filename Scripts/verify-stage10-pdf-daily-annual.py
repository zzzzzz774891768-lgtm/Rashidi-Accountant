#!/usr/bin/env python3
"""Stage 10 checks: PDF-only user exports, Android-compatible close semantics and annual archive reporting.
Static source/XML verification only; this script does not compile WPF or run accounting transactions.
"""
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
PASS = FAIL = 0

def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8-sig", errors="replace")

def check(label, condition):
    global PASS, FAIL
    if condition:
        PASS += 1
        print("PASS:", label)
    else:
        FAIL += 1
        print("FAIL:", label)

main = read("Views/MainWindow.xaml.cs")
main_xaml = read("Views/MainWindow.xaml")
reports_xaml = read("Views/Pages/ReportsView.xaml")
reports_cs = read("Views/Pages/ReportsView.xaml.cs")
pdf = read("Services/PdfExportService.cs")
pdf_writer = read("Services/VectorPdfDocumentWriter.cs")
workspace = read("Services/AccountingWorkspaceService.cs")
annual = read("Domain/AnnualClosingEngine.cs")
daily_ui = read("Views/DailyCashClosingWindow.cs")
annual_ui = read("Views/AnnualClosingConfirmWindow.cs")
project = read("Rashidi.Accountant.Windows.csproj")
cloud = read("Services/CloudSyncService.cs")

# XML/XAML integrity.
xaml_ok = True
for path in ROOT.rglob("*.xaml"):
    try: ET.parse(path)
    except Exception as exc:
        xaml_ok = False
        print("XAML ERROR:", path.relative_to(ROOT), exc)
check("All XAML files parse as XML", xaml_ok)

# User-visible exports: all section/report export entry points are PDF; JSON remains solely backup/restore.
check("Main toolbar labels every section export as PDF", '"تصدير PDF"' in main and '"تقرير الإغلاق PDF"' in main and '"تقرير الإغلاق السنوي PDF"' in main)
check("Generic section export opens preview before PDF save and uses shared renderer", 'ExportGenericSectionPdf();' in main and 'PdfDocumentPreviewWindow.ShowPreview' in main and 'PdfExportService.ExportGridReport' in main)
check("Reports page exposes PDF rather than CSV", ('Content="تصدير PDF"' in reports_xaml or 'Content="معاينة / PDF"' in reports_xaml) and 'تصدير CSV' not in reports_xaml)
check("Reports export uses filtered visible rows", 'view.GetVisibleRows()' in main and 'ExportActiveReportPdf' in main and 'report.ExportRequested' in main)
check("All former report CSV user-export entry points are gone", 'ExportActiveReportCsv' not in main and 'ExportActiveReportCsv' not in reports_cs and 'تصدير CSV' not in reports_xaml)
check("No generic JSON export action remains in workspace UI", 'ExportGenericSectionJson' not in main and 'تصدير JSON' not in main)
check("JSON backup and restore workflows remain intact with background streamed restore", '_sync.ExportBackupAsync(_session, dlg.FileName)' in main and '_sync.ImportBackup(restoreSession, backupPath)' in main and 'Task.Run(() => _sync.ImportBackup(restoreSession, backupPath))' in main and 'Rashidi JSON backup (*.json)' in main)
check("Toolbar and Reports page both gate export with export_share_pdf", '_session.Can("export_share_pdf")' in main and 'ExportActiveReportPdf' in main and 'view.GetVisibleRows()' in main)

# Common PDF layout reproduces the visible Android-style ruled table and supports pagination.
check("Shared PDF engine has reusable RTL Arabic grid-report export", 'ExportGridReport' in pdf and 'FlowDirection.RightToLeft' in pdf and 'FormattedText' in pdf)
check("PDF grid draws Android-style horizontal and vertical black cell rules", 'DrawFullGridTable' in pdf and 'dc.DrawLine(borderPen' in pdf and ('var borderPen = FrozenPen(Color.FromRgb(0, 0, 0), 1.60)' in pdf or 'var borderPen = new Pen(Brush(Color.FromRgb(0, 0, 0)), 1.60)' in pdf) and 'var outerPen' in pdf)
check("PDF grid repeats headers on every paginated page and shows page counters", 'DrawFullGridTable(dc, headers, rows, widths' in pdf and 'Math.Ceiling(Math.Max(1, safeRows.Count)' in pdf and 'صفحة ' in pdf)
check("PDF writer streams A4 vector pages one at a time and writes valid PDF 1.5 with Unicode text", 'var page = renderPage(pageIndex)' in pdf_writer and 'A4Width = 595.0' in pdf_writer and 'A4Height = 842.0' in pdf_writer and 'WriteAscii("%PDF-1.5' in pdf_writer and 'startxref' in pdf_writer and '/ToUnicode' in pdf_writer and 'WriteSearchableText' in pdf_writer)

# Daily cash close safeguards and honest interop semantics.
preview = workspace[workspace.find('public JObject PreviewDailyCashClosing'):workspace.find('public JObject CloseDailyCashbox')]
close = workspace[workspace.find('public JObject CloseDailyCashbox'):workspace.find('public void ArchiveDailyClosing')]
check("Daily preview uses active cashbox, invoice-aware balances and date-specific receipts/payments", 'ComputeAccountBalances(accounts, transactions, false,' in preview and 'snapshot["invoices"]' in preview and 'openingTransactions' in preview and 'totalReceipts' in preview and 'totalPayments' in preview)
check("Daily close blocks duplicate day/cashbox closing and validates finite physical count and extra-balance grant", 'alreadyClosed' in close and 'actualBalance < 0d' in close and 'Double.IsNaN(actualBalance)' in close and 'canManageAdditionalBalance' in close)
check("Daily V28 settlement and optional transfer journals are balanced and saved atomically with the closing", 'ValidateJournalLinesBalanced(settlementLines)' in close and 'ValidateJournalLinesBalanced(transferLines)' in close and '_sync.CommitBatch(mutations)' in close and 'settlementDelta' in close)
check("Windows close persists V28 additions, deductions, net and settlement while keeping physical count as audit data", '["actualCashCounted"]' in close and '["netAmount"]' in close and '["totalAdditions"]' in close and '["totalDeductions"]' in close and '["alreadyInMainCashbox"]' in close and '["settlementDelta"]' in close and 'actualBalance - MoneyMath.D(preview, \"bookBalance\")' in close)
check("Daily detail distinguishes Android net movement from Windows ending book balance", 'ليس رصيداً ختامياً' in main and 'expectedCashInDrawer' in main and 'hasWindowsBookBalance' in main)
check("Daily history does not double-count service sales or subtract customer receipts", 'cashSalesTotal") + MoneyMath.D(o, "servicesDailyTotal")' not in main and 'MoneyMath.D(o, "customerPaymentsIn") + MoneyMath.D(o, "cashReturnsTotal")' not in main)
check("Android daily expected movement is not treated as a physical closing balance", 'صافي نقد اليوم' in main and 'hasWindowsBookBalance ? actualCash - expectedCash : 0d' in main)
check("Daily close screen scrolls and explains the formula settlement versus audit-only physical count", 'new ScrollViewer' in daily_ui and 'صافي قيد التسوية بعد الحركات المسجلة' in daily_ui and 'الجرد الفعلي يُحفظ في المحضر ولا يُرحّل مرة ثانية' in daily_ui)
check("Daily close detail and report export are separate PDF actions", 'BuildDailyClosingReportRows' in main and 'ExportDailyClosingPdf' in main and 'محضر الإغلاق اليومي' in main)
check("Daily and annual detail PDF buttons enforce export permission", main.count('if (!_session.Can("export_share_pdf"))') >= 5 and 'IsEnabled = _session.Can("export_share_pdf")' in main)

# Annual close, profit-and-loss, capital and carry-forward audit.
check("Annual estimate includes sales returns, discounts, costs, expenses and service revenue separation", all(x in annual for x in ['SalesReturns', 'SalesDiscounts', 'CostOfGoods', 'ProgrammingProfit', 'programmingInvoiceIds']))
check("Annual financial position and net capital use Android formula", 'result.NetCapital = result.TotalLiquidity + result.InventoryValue + result.CustomerReceivables + result.SupplierAdvances - result.SupplierPayables' in annual)
check("Annual record persists net capital, counters and per-account carry-forward rows", '["netCapital"] = estimate.NetCapital' in annual and '["carryForwardRows"] = estimate.CarryForwardRows' in annual and '["invoiceCount"]' in annual and '["transactionCount"]' in annual)
check("Annual close is owner-only and requires matching typed year", 'if (!isOwner)' in workspace and 'typedYear' in workspace and 'PerformAnnualClosing' in workspace)
perform = workspace[workspace.find('public JObject PerformAnnualClosing'):workspace.find('public void CommitInvoiceReturn')]
check("Annual closing carries account opening balances and tags year transactions/invoices/closings", 'account["openingBalance"] = closingBalance' in perform and 'invoice["annualClosingId"] = closeId' in perform and 'transaction["annualClosingId"] = closeId' in perform and 'daily["annualClosingId"] = closeId' in perform)
check("Annual close commits carry-forward, archives and closed boundary in one batch", '["closedUpToDate"] = dateTo' in perform and '_sync.CommitBatch(mutations)' in perform)
check("Annual report includes net capital and carry-forward detail with legacy fallback", 'netCapital' in main and 'carryForwardRows' in main and 'reportNetCapital' in main)
check("Annual confirmation scrolls through all key liquidity, inventory, receivable and advance figures", 'SupplierAdvances' in annual_ui and 'CashboxBalance' in annual_ui and 'BankBalance' in annual_ui and 'WalletBalance' in annual_ui and 'NetCapital' in annual_ui)
check("Annual archive opens full detail and offers PDF report", 'OpenSelectedAnnualClosingDetails' in main and 'ExportAnnualClosingPdf' in main and 'BuildAnnualClosingReportRows' in main)
check("PDF engine is registered in explicit .NET Framework project", 'Services\\PdfExportService.cs' in project)

print("RESULT: %d passed, %d failed" % (PASS, FAIL))
print("LIMITATION: static source/XML checks only; no MSBuild, C# compiler, WPF runtime, SQLite or real PDF render was available on this Linux host.")
raise SystemExit(1 if FAIL else 0)
