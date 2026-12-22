#!/usr/bin/env python3
"""Stage 09 Android-parity checks for the Windows accounts workspace.
Static source/XAML verification only; it does not compile WPF or render a real PDF.
"""
from pathlib import Path
import re
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
PASS = 0
FAIL = 0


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


accounts_xaml = read("Views/Pages/AccountsView.xaml")
accounts_cs = read("Views/Pages/AccountsView.xaml.cs")
main_xaml = read("Views/MainWindow.xaml")
main_cs = read("Views/MainWindow.xaml.cs")
ledger_xaml = read("Views/AccountDetailWindow.xaml")
ledger_cs = read("Views/AccountDetailWindow.xaml.cs")
pdf_cs = read("Services/PdfExportService.cs")
pdf_writer = read("Services/VectorPdfDocumentWriter.cs")
workflow = read(".github/workflows/build-windows.yml")
project = read("Rashidi.Accountant.Windows.csproj")
backup_cs = read("Services/CloudSyncService.cs")

for rel in ("Views/Pages/AccountsView.xaml", "Views/AccountDetailWindow.xaml", "Views/MainWindow.xaml"):
    try:
        ET.parse(ROOT / rel)
        check(rel + " is valid XML/XAML", True)
    except Exception as exc:
        check(rel + " is valid XML/XAML (" + str(exc) + ")", False)

# Stage 09 account export is retained; Stage 10 makes every user-facing section export PDF.
check("Main toolbar has a named export control", 'x:Name="btnExport"' in main_xaml)
check("Account section has its dedicated PDF label", '"تصدير الحسابات PDF"' in main_cs)
check("All other workspace sections use PDF as the toolbar export format", '"تصدير PDF"' in main_cs and 'ExportGenericSectionPdf();' in main_cs)
check("Account export routes to the PDF workflow", 'if (_section == "accounts")' in main_cs and 'ExportAccountsPdf();' in main_cs)
check("Account PDF export enforces export_share_pdf permission", 'if (!_session.Can("export_share_pdf"))' in main_cs)
check("Account PDF exports the currently filtered workspace rows", 'var sourceRows = _rows.ToList();' in main_cs and 'sourceRows.Select((row, index)' in main_cs)
check("Account PDF includes account name/category/phone/number/balance/status", all(x in main_cs for x in ["Name = row.Name", "Category = row.Type", "Phone =", "AccountNumber =", "Balance = row.Total", "Status = row.Status"]))
check("Account PDF opens shared preview before save", 'PdfDocumentPreviewWindow.ShowPreview' in main_cs and 'ExportAccountDirectory' in main_cs)
check("Account PDF validates output length and PDF signature", 'info.Length < 1024' in main_cs and '!= "%PDF-1.5"' in main_cs)
check("Non-account section export no longer offers JSON", 'ExportGenericSectionPdf();' in main_cs and 'Filter = "JSON (*.json)|*.json"' not in main_cs)
check("Independent JSON backup/restore remains separate from report exports", 'ExportBackupAsync(_session, dlg.FileName)' in backup_cs or 'ExportBackupAsync(_session, dlg.FileName)' in main_cs)

# Dedicated PDF directory renderer: RTL font shaping, page breaks, grid/border lines.
check("PDF service exposes directory-row data structure", 'class AccountDirectoryRow' in pdf_cs)
check("PDF service exports account directory through paginated shared renderer and preserves filtered count", 'ExportAccountDirectory' in pdf_cs and 'safeRows.Count.ToString("N0"' in pdf_cs and 'ExportGridReport(filePath' in pdf_cs and 'Math.Ceiling(Math.Max(1, safeRows.Count)' in pdf_cs)
check("Directory PDF repeats the Android-style full table header on every page", 'DrawFullGridTable(dc, headers, rows, widths' in pdf_cs and 'DrawReportHeader(dc, storeName' in pdf_cs)
check("Directory PDF draws full black cell borders and alternating rows", ('var borderPen = FrozenPen(Color.FromRgb(0, 0, 0), 1.60)' in pdf_cs or 'var borderPen = new Pen(Brush(Color.FromRgb(0, 0, 0)), 1.60)' in pdf_cs) and 'zebraFill' in pdf_cs and 'outerPen' in pdf_cs)
check("Directory PDF uses Arabic RTL Tahoma shaping", 'FlowDirection.RightToLeft' in pdf_cs and 'new FontFamily("Tahoma' in pdf_cs)
check("Directory PDF uses the shared text/vector PDF 1.5 writer and xref path", 'VectorPdfDocumentWriter.Write(filePath, pageCount' in pdf_cs and 'startxref' in pdf_writer and 'xref\\n0 ' in pdf_writer and '/ToUnicode' in pdf_writer)
check("Directory PDF carries page number and total account count in the text index and footer", 'عدد الحسابات:' in pdf_cs and 'عدد البنود:' in pdf_cs and 'DrawFooter(dc, userName, pageNumber, pageCount, totalRows, generatedAt)' in pdf_cs)

# Scrollable account categories and large account lists.
check("Account category collection has its own vertical scroll area",
      '<ScrollViewer VerticalScrollBarVisibility="Auto"' in accounts_xaml and 'MaxHeight="250"' in accounts_xaml and 'x:Name="categorySection"' in accounts_xaml)
check("Account list supports both scroll axes", 'ScrollViewer.VerticalScrollBarVisibility="Auto"' in accounts_xaml and 'ScrollViewer.HorizontalScrollBarVisibility="Auto"' in accounts_xaml)
check("Account list is virtualized for large collections", 'EnableRowVirtualization="True"' in accounts_xaml and 'VirtualizingPanel.VirtualizationMode" Value="Recycling"' in accounts_xaml)
check("Account list and statement use full grid lines", 'GridLinesVisibility" Value="All"' in accounts_xaml and 'GridLinesVisibility="All"' in ledger_xaml)
# الكثافة الجديدة: صفوف مضغوطة عمداً لرؤية أكبر عدد من الحسابات في الشاشة.
check("Account list uses compact row height and warm alternating row backgrounds", 'RowHeight" Value="27"' in accounts_xaml and 'AlternatingRowBackground" Value="#FCF9F3"' in accounts_xaml)
check("Account statement list remains virtualized and vertically scrollable", 'ScrollViewer.VerticalScrollBarVisibility="Auto"' in ledger_xaml and 'EnableRowVirtualization="True"' in ledger_xaml and 'VirtualizationMode="Recycling"' in ledger_xaml)
check("Account statement shows previous balance and full transaction columns", 'txtPreviousBalance' in ledger_xaml and all(x in ledger_xaml for x in ['Debit', 'Credit', 'Balance', 'Counterpart', 'UserName']))
check("Account list opens the account detail window and supports keyboard Enter", 'Click="OpenRow_Click"' in accounts_xaml and 'PreviewKeyDown="GridRecords_PreviewKeyDown"' in accounts_xaml and 'AccountOpenRequested' in accounts_cs)
check("Account-detail PDF remains wired to the statement exporter", 'PdfExportService.ExportAccountStatement' in ledger_cs and 'btnExportPdf' in ledger_xaml)
check("PDF service and account pages remain registered in the explicit csproj", 'Services\\PdfExportService.cs' in project and 'Views\\Pages\\AccountsView.xaml' in project and 'Views\\AccountDetailWindow.xaml' in project)
check("GitHub workflow runs Stage 09 verifier before NuGet restore", 'verify-stage9-accounts-parity.py' in workflow and workflow.index('verify-stage9-accounts-parity.py') < workflow.index('Restore NuGet packages'))

print("RESULT: %d passed, %d failed" % (PASS, FAIL))
print("LIMITATION: static source/XAML checks only; no C# compiler, MSBuild, WPF runtime or actual PDF rendering is available in this environment.")
raise SystemExit(1 if FAIL else 0)
