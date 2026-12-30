#!/usr/bin/env python3
"""Stage 08 static acceptance checks: home layout, journal separation and account PDF export.
This is source/XAML verification only. It does not compile C#, run WPF or execute SQLite/Firebase.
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

# The live dashboard is DashboardView, not the hidden legacy panel in MainWindow.
dashboard_xaml = read("Views/Pages/DashboardView.xaml")
dashboard_cs = read("Views/Pages/DashboardView.xaml.cs")
main = read("Views/MainWindow.xaml.cs")
main_xaml = read("Views/MainWindow.xaml")
journal_xaml = read("Views/Pages/JournalView.xaml")
journal_cs = read("Views/Pages/JournalView.xaml.cs")
transactions_xaml = read("Views/Pages/DailyTransactionsView.xaml")
transactions_cs = read("Views/Pages/DailyTransactionsView.xaml.cs")
closings_xaml = read("Views/Pages/DailyClosingsView.xaml")
closing_cs = read("Views/Pages/DailyClosingsView.xaml.cs")
account_xaml = read("Views/AccountDetailWindow.xaml")
account_cs = read("Views/AccountDetailWindow.xaml.cs")
pdf_cs = read("Services/PdfExportService.cs")
pdf_writer = read("Services/VectorPdfDocumentWriter.cs")
preview_cs = read("Views/PdfDocumentPreviewWindow.cs")
project = read("Rashidi.Accountant.Windows.csproj")
workflow = read(".github/workflows/build-windows.yml")
installer = read("Installer/Rashidi-Accountant.iss")

# Parse all XAML files.
xaml_ok = True
xaml_files = list(ROOT.rglob("*.xaml"))
for path in xaml_files:
    try:
        ET.parse(path)
    except Exception as exc:
        xaml_ok = False
        print("XAML ERROR:", path.relative_to(ROOT), exc)
check("All WPF XAML files parse", xaml_ok)

# Home: eight operational task cards plus the Android-compatible optional today-profit KPI; no wholesale/offers/promotions/returns card.
try:
    dashboard_root = ET.parse(ROOT / "Views/Pages/DashboardView.xaml").getroot()
    uniform = next((n for n in dashboard_root.iter() if n.tag.endswith("UniformGrid")), None)
    card_count = 0 if uniform is None else sum(1 for n in list(uniform) if n.tag.endswith("Border"))
except Exception:
    card_count = 0
check("Dashboard contains eight operational cards plus the optional today-profit KPI", card_count == 9 and 'x:Name="cardTodayProfit"' in dashboard_xaml and "SetTodayProfit(" in dashboard_cs)
check("Home dashboard excludes wholesale, offers, promotions and returns", not any(term in dashboard_xaml for term in ["الجملة", "عروض الأسعار", "العروض الترويجية", "الحملات", "المرتجعات"]))
check("Home has dedicated daily journal action", 'Tag="dailyJournalEntries"' in dashboard_xaml and "btnOpenJournal" in dashboard_xaml)
check("Home has daily transactions action", 'Tag="dailyTransactions"' in dashboard_xaml and "btnOpenTransactions" in dashboard_xaml)
check("Home has daily closing action and historical closings entry", "btnCloseToday" in dashboard_xaml and "btnDailyClosings" in dashboard_xaml and "DailyClosingRequested" in dashboard_cs)
check("Dashboard closing action is wired to the real daily closing workflow", "dashboard.DailyClosingRequested" in main and "DailyClosing_Click(this" in main and 'Navigate("dashboard")' in main)
check("Closing history remains visible to view-only users without granting close permission", "btnDailyClosings.IsEnabled = canViewClosings" in dashboard_cs and "btnDailyClosings.IsEnabled = canManage" not in dashboard_cs)

# Separate pages and purpose boundaries.
check("Daily Journal page is dedicated to reminders/obligations", "دفتر مستقل للتذكيرات والالتزامات اليومية" in journal_xaml and "لا ينشئ قيداً مالياً ولا يغيّر رصيد الصندوق" in journal_xaml)
check("Daily Journal page does not contain transaction/closing tabs", "dailyTransactions" not in journal_xaml and "dailyClosings" not in journal_xaml and "transactions" not in journal_xaml)
check("Daily Journal screen is routed to JournalView", 'case "dailyJournalEntries": return new JournalView();' in main)
check("Daily transactions screen has its own dedicated view", 'case "transactions": case "dailyTransactions": return new DailyTransactionsView();' in main)
check("Daily closing history has its own dedicated view", 'case "dailyClosings": return new DailyClosingsView();' in main)
check("Daily transactions grid shows debit/credit accounts and amounts", all(token in transactions_xaml for token in ["DebitAccount", "CreditAccount", "DebitTotal", "CreditTotal"]))
check("Daily transactions grid is read-only and has full grid lines", 'IsReadOnly" Value="True' in transactions_xaml and 'GridLinesVisibility" Value="All' in transactions_xaml)
check("Daily transaction summary displays journal-side totals and balancing difference", "dailyTransactionsPage.SetSummary" in main and "إجمالي الجانب الأول" in main and "إجمالي الجانب المقابل" in main and "فرق التوازن:" in main)
check("Closing list shows opening, receipts, payments, book and actual balances", all(token in closings_xaml for token in ["OpeningBalance", "Receipts", "Payments", "Total", "ActualBalance", "Difference"]))
check("No legacy daily closing toolbar button remains in MainWindow", "btnDailyClose" not in main_xaml + main)

# Account statement grid and PDF path.
check("Account statement table has full horizontal and vertical grid lines", 'GridLinesVisibility="All"' in account_xaml and 'BorderThickness="1"' in account_xaml)
check("Account statement has a dedicated PDF export button", 'x:Name="btnExportPdf"' in account_xaml and 'Click="ExportPdf_Click"' in account_xaml)
check("PDF export enforces the export permission", 'Can("export_share_pdf")' in account_cs and 'btnExportPdf.IsEnabled = _session.Can("export_share_pdf")' in account_cs)
check("PDF export opens the shared preview before any save dialog", "ShowLedgerDocumentPreview" in account_cs and "PdfDocumentPreviewWindow.ShowPreview" in account_cs)
check("PDF export calls the dedicated PDF service with filtered ledger rows", "PdfExportService.ExportAccountStatement" in account_cs and "statementRows.Select" in account_cs and "periodText" in account_cs)
check("PDF output is checked for a valid PDF 1.5 signature in the shared preview", "%PDF-1.5" in (ROOT / "Views/PdfDocumentPreviewWindow.cs").read_text(encoding="utf-8-sig"))
check("PDF service uses WPF text shaping and RTL Tahoma rendering", "FormattedText" in pdf_cs and "FlowDirection.RightToLeft" in pdf_cs and "new FontFamily(\"Tahoma" in pdf_cs)
check("PDF statement uses the shared Android-style full-grid table with alternating rows and a repeated header", "DrawFullGridTable(dc, headers, rows, widths" in pdf_cs and "DrawReportHeader(dc, storeName" in pdf_cs and "DrawLine(borderPen" in pdf_cs and "zebraFill" in pdf_cs)
check("PDF service generates paginated A4 portrait pages with page footer", "A4Width = 595.0" in pdf_writer and "A4Height = 842.0" in pdf_writer and "صفحة " in pdf_cs and "pageCount" in pdf_cs and "generatedAt" in pdf_cs)
check("PDF service writes a valid PDF xref/trailer and embeds JPEG only for the optional shop logo", ' /Filter /DCTDecode' in pdf_writer and 'WriteAscii("xref\\n0 ' in pdf_writer and "startxref" in pdf_writer and "CreateLogoImage" in pdf_writer and
      pdf_cs.count("new RenderTargetBitmap(") == 1 and "private static BitmapSource CreateFallbackLogo()" in pdf_cs and
      pdf_writer.count("new RenderTargetBitmap(") == 1 and "WriteDrawing(page.Drawing" in pdf_writer and "WriteSearchableText(page.TextFragments" in pdf_writer)
check("PDF table columns use smart weighted RTL widths across the full printable page", "ComputeSmartColumnWidths(headers, PageWidth - Margin * 2)" in pdf_cs and "var right = tableRight" in pdf_cs and "widths[i]" in pdf_cs)
check("PDF pages are rendered and written one at a time as vectors, not page-sized images", "Func<int, Page> renderPage" in pdf_writer and "var page = renderPage(pageIndex)" in pdf_writer and "WriteDrawing(page.Drawing" in pdf_writer and "WriteSearchableText(page.TextFragments" in pdf_writer)
check("PDF service and vector writer are explicitly included in the legacy csproj", all(token in project for token in ["Services\\PdfExportService.cs", "Services\\VectorPdfDocumentWriter.cs", "Views\\Pages\\DailyTransactionsView.xaml", "Views\\Pages\\DailyClosingsView.xaml"]))
check("GitHub workflow runs the Stage 8 verifier before NuGet restore/build", "verify-stage8-home-journal-pdf.py" in workflow and workflow.index("verify-stage8-home-journal-pdf.py") < workflow.index("Restore NuGet packages"))
check("GitHub and Inno Setup output paths consistently use Release x86", ".\\bin\\Release\\x86\\" in workflow and "..\\bin\\Release\\x86\\" in installer and "bin\\Release\\" not in workflow.replace("bin\\Release\\x86", ""))

print("RESULT: %d passed, %d failed" % (PASS, FAIL))
print("LIMITATION: static XAML/source checks only; no C# compiler, MSBuild, WPF runtime, real PDF rendering or Windows 7 execution is performed by this script.")
raise SystemExit(1 if FAIL else 0)
