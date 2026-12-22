#!/usr/bin/env python3
"""Static source verification for Phase 2 report/PDF parity; not a Windows build or runtime test."""
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
engine = (ROOT / "Domain" / "ReportsEngine.cs").read_text(encoding="utf-8")
view = (ROOT / "Views" / "Pages" / "ReportsView.xaml.cs").read_text(encoding="utf-8")
view_xaml = ROOT / "Views" / "Pages" / "ReportsView.xaml"
main = (ROOT / "Views" / "MainWindow.xaml.cs").read_text(encoding="utf-8")
pdf = (ROOT / "Services" / "PdfExportService.cs").read_text(encoding="utf-8")
pdf_writer = (ROOT / "Services" / "VectorPdfDocumentWriter.cs").read_text(encoding="utf-8")
preview = (ROOT / "Views" / "PdfDocumentPreviewWindow.cs").read_text(encoding="utf-8")
csproj = (ROOT / "Rashidi.Accountant.Windows.csproj").read_text(encoding="utf-8")
expected = [
    "capital_net_rep", "profit_loss", "sales_rep", "purchases_rep", "customers", "suppliers",
    "warehouse_statement_rep", "products_perf", "sales_by_product_rep", "purchases_by_product_rep",
    "low_stock", "cashboxes_banks_rep", "expenses_rep", "daily_journal_rep", "cashflow_rep",
    "debt_aging", "daily_summary_rep", "balance_sheet"
]
checks = []
def check(ok, message):
    checks.append((bool(ok), message))

try:
    ET.parse(view_xaml)
    check(True, "Reports screen XAML parses")
except Exception as exc:
    check(False, "Reports screen XAML parses: " + str(exc))

builder_start = main.find("private static void BuildReportPdfTable")
builder_end = main.find("private static string PaymentMethodArabic", builder_start)
pdf_builder = main[builder_start:builder_end] if builder_start >= 0 and builder_end > builder_start else ""
check(all(('case "' + key + '"') in pdf_builder for key in expected), "PDF export has a report-specific table mapping for all 18 Android report IDs")
check(all(('case "' + key + '"') in view for key in expected), "WPF report grid defines columns for all 18 Android report IDs")
check('''"الإجمالي", "المرتجع", "الصافي", "المدفوع", "المتبقي آجل"''' in pdf_builder, "Invoice PDF exposes gross, returns, net, paid and remaining columns")
check("PaidAmount = N(paidValue)" in engine and "returnedQuantities" in engine and 'Id = "report-total"' in engine, "Invoice report calculates linked returns once and emits an Android-style totals row")
check('row.Id == "report-total"' in main and 'row.Type == "summary"' in main, "Totals row cannot open as if it were a customer invoice")
check('row.RowNumber == "★"' in main, "Invoice totals row keeps Android star marker in PDF")
check("var expenseTransactions = periodTransactions.Where" in engine and 'S(x, "type") != "opening_balance"' in engine, "Expense summary excludes opening entries like Android")
check("var debtInvoices = invoices.Where" in engine and 'S(x, "category") == "customer"' in engine, "Debt ageing follows Android customer-only current-receivable basis")
check('Total = N(Math.Abs(net)) + " (" + status + ")"' in engine, "Trial-balance net amount includes its Arabic balance status")
check('''new[] { "م", "الكود", "اسم الحساب", "إجمالي عليه", "إجمالي له", "الرصيد الصافي" }''' in pdf_builder, "Trial balance PDF columns match Android")
check('"كل الفترات"' in main and 'CurrentSearchText' in main and 'لم تُعرض إجماليات الفترة الكاملة' in main, "Report PDF labels all-period and filtered-search exports honestly")
check("const int MaxRowsPerPage = 24" in pdf and "var rowsPerPage = MaxRowsPerPage;" in pdf, "PDF pagination uses Android's 24 data rows per page")
check("PageWidth = 793.70" in pdf and "PageHeight = 1122.52" in pdf and "A4Width = 595.0" in pdf_writer and "A4Height = 842.0" in pdf_writer, "PDF uses A4 portrait proportions")
check("Color.FromRgb(253, 230, 138)" in pdf and "Color.FromRgb(248, 250, 252)" in pdf and "Color.FromRgb(254, 243, 199)" in pdf, "PDF uses Android gold header, zebra rows and summary highlight colors")
check("var logoLane = 138.67" in pdf and "var boxSize = 125.33" in pdf, "PDF header retains the Android-sized centered logo lane")
check("var headerGroup = new TableRowGroup();" in preview and "IsHeader = true" not in preview and "IsFindEnabled = true" in preview, "Preview places the table header first and supports finding text before export")
check("BuildReportPdfTable(view.SelectedReportKey" in main and "PdfDocumentPreviewWindow.ShowPreview" in main, "Report export goes through the mandatory preview first")
check("WriteDrawing(page.Drawing" in pdf_writer and "WriteSearchableText(page.TextFragments" in pdf_writer and "/ToUnicode" in pdf_writer and
      pdf.count("new RenderTargetBitmap(") == 1 and "private static BitmapSource CreateFallbackLogo()" in pdf and
      pdf_writer.count("new RenderTargetBitmap(") == 1 and "CreateLogoImage" in pdf_writer and
      "WriteDrawing(page.Drawing" in pdf_writer, "PDF uses vector report pages with Unicode searchable text; rasterization is limited to optional shop-logo images")
check("PdfExportService.cs" in csproj and "Views\\PdfDocumentPreviewWindow.cs" in csproj, "PDF renderer and preview are included in the explicit project")

failed = [message for ok, message in checks if not ok]
for ok, message in checks:
    print(("PASS: " if ok else "FAIL: ") + message)
print("RESULT: {}/{} static Phase-2 checks passed".format(len(checks) - len(failed), len(checks)))
if failed:
    sys.exit(1)
print("LIMITATION: source/XML checks only. No MSBuild, C# compiler, WPF preview, Windows PDF rendering, printer or live accounting dataset was tested.")
