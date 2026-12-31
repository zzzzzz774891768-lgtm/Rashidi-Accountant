#!/usr/bin/env python3
"""Stage 11 acceptance checks for invoice/product UI and preview-first PDF/print.
These checks inspect source and XAML; they are not a C# compiler or WPF runtime test.
"""
from pathlib import Path
import re
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
PASS = 0
FAIL = 0

def check(condition, message):
    global PASS, FAIL
    if condition:
        PASS += 1
        print("PASS:", message)
    else:
        FAIL += 1
        print("FAIL:", message)

def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8-sig", errors="replace")

# Parse updated WPF view declarations.
for rel in [
    "Views/Pages/InvoicesView.xaml", "Views/Pages/ProductsView.xaml",
    "Views/ProductMovementWindow.xaml", "Views/InvoiceEditorWindow.xaml",
    "Views/QuotationEditorWindow.xaml", "Views/MainWindow.xaml",
]:
    try:
        ET.parse(ROOT / rel)
        check(True, rel + " parses as XAML/XML")
    except Exception as exc:
        check(False, rel + " parse: " + str(exc))

invoices_xaml = read("Views/Pages/InvoicesView.xaml")
invoices_cs = read("Views/Pages/InvoicesView.xaml.cs")
products_xaml = read("Views/Pages/ProductsView.xaml")
products_cs = read("Views/Pages/ProductsView.xaml.cs")
movement_xaml = read("Views/ProductMovementWindow.xaml")
movement_cs = read("Views/ProductMovementWindow.xaml.cs")
main_cs = read("Views/MainWindow.xaml.cs")
preview_cs = read("Views/PdfDocumentPreviewWindow.cs")
invoice_editor = read("Views/InvoiceEditorWindow.xaml.cs")
quote_editor = read("Views/QuotationEditorWindow.xaml.cs")
invoice_details = read("Views/InvoiceDetailsWindow.cs")
ledger_cs = read("Views/AccountDetailWindow.xaml.cs")
project = read("Rashidi.Accountant.Windows.csproj")
workflow = read(".github/workflows/build-windows.yml")

# Full-screen, scrolling, virtualization and visual clarity.
check('Click="FullScreen_Click"' in invoices_xaml and "SetWorkspaceFocusMode(_focusMode)" in invoices_cs,
      "Invoice list can expand into focused/full-screen workspace mode")
check('Click="FullScreen_Click"' in products_xaml and "SetWorkspaceFocusMode(_focusMode)" in products_cs,
      "Product list can expand into focused/full-screen workspace mode")
check('ResetFocusModeUi()' in invoices_cs and 'focusedInvoices.ResetFocusModeUi()' in main_cs and 'focusedProducts.ResetFocusModeUi()' in main_cs,
      "Leaving a focused list restores the toolbar and resets the fullscreen toggle state")
check('ScrollViewer.VerticalScrollBarVisibility="Auto"' in invoices_xaml and 'ScrollViewer.HorizontalScrollBarVisibility="Auto"' in invoices_xaml and 'VirtualizingPanel.VirtualizationMode="Recycling"' in invoices_xaml,
      "Invoice list is scrollable on both axes and virtualized for large lists")
check('ScrollViewer.VerticalScrollBarVisibility="Auto"' in products_xaml and 'ScrollViewer.HorizontalScrollBarVisibility="Auto"' in products_xaml and 'VirtualizingPanel.VirtualizationMode' in products_xaml and 'GridLinesVisibility" Value="All"' in products_xaml,
      "Product catalogue is scrollable, virtualized and fully ruled")
# الكثافة الجديدة: 26px عن قصد لعرض أكبر عدد من الفواتير في الشاشة مع الحفاظ على كامل خطوط الجدول.
check('GridLinesVisibility" Value="All"' in invoices_xaml and 'RowHeight" Value="26"' in invoices_xaml,
      "Invoice grid uses compact row height and Android-style full cell underlining")
check('EnableRowVirtualization="True"' in movement_xaml and 'GridLinesVisibility="All"' in movement_xaml and 'ScrollViewer.VerticalScrollBarVisibility="Auto"' in movement_xaml,
      "Product movement ledger is scrollable, virtualized and fully ruled")

# Product catalogue export uses filtered/sorted visible view, permission and cost hiding.
check('btnExportPdf' in products_xaml and 'Click="ExportPdf_Click"' in products_xaml and 'ExportRequested' in products_cs,
      "Product catalogue exposes an active PDF preview/export action")
check('GetVisibleRows()' in products_cs and '_view.Cast<object>().OfType<CloudRow>()' in products_cs,
      "Product export snapshots current filtered and sorted rows, not the raw collection")
check('HasPermission("export_share_pdf")' in main_cs and 'SetPermissions(HasPermission("manage_products")' in main_cs,
      "Product export follows current user export permission")
check('if (view.CanSeeCost) headers.Insert(6, "متوسط التكلفة")' in main_cs and 'if (view.CanSeeCost) values.Add(row.Cost)' in main_cs,
      "Product PDF omits average cost when the user lacks view_product_cost")
check('products.ExportRequested += (s, e) => ExportProductsPdf(products);' in main_cs and 'PdfDocumentPreviewWindow.ShowPreview(this, "دليل المنتجات والمخازن"' in main_cs,
      "MainWindow wires visible product catalogue to preview-first PDF export")

# Invoice line/quotation editors and read-only invoice detail all use snapshot preview.
check('Click="PreviewDraft_Click"' in read("Views/InvoiceEditorWindow.xaml") and 'PdfDocumentPreviewWindow.ShowPreview' in invoice_editor,
      "Invoice editor previews the current unsaved line snapshot before print or PDF save")
check('_canExportPdf' in invoice_editor and 'if (_canExportPdf) export =' in invoice_editor,
      "Invoice editor preview respects PDF export permission while retaining print preview")
check('Click="PreviewPdf_Click"' in read("Views/QuotationEditorWindow.xaml") and 'PdfDocumentPreviewWindow.ShowPreview' in quote_editor,
      "Quotation editor previews current draft before printing/export")
invoice_editor_xaml = read("Views/InvoiceEditorWindow.xaml")
quotation_editor_xaml = read("Views/QuotationEditorWindow.xaml")
check('GridLinesVisibility="All"' in invoice_editor_xaml and 'ScrollViewer.VerticalScrollBarVisibility="Auto"' in invoice_editor_xaml and 'VirtualizingPanel.VirtualizationMode="Recycling"' in invoice_editor_xaml,
      "Invoice draft line grid has full rules, both-axis scrolling and virtualization")
check('GridLinesVisibility="All"' in quotation_editor_xaml and 'ScrollViewer.VerticalScrollBarVisibility="Auto"' in quotation_editor_xaml and 'VirtualizingPanel.VirtualizationMode="Recycling"' in quotation_editor_xaml,
      "Quotation draft line grid has full rules, both-axis scrolling and virtualization")
check('_canExportPdf' in quote_editor and 'if (_canExportPdf) export =' in quote_editor,
      "Quotation preview respects PDF export permission")
check('PdfDocumentPreviewWindow.ShowPreview' in invoice_details and 'if (_canExportPdf) export =' in invoice_details,
      "Invoice detail preview supports read-only invoice PDF/print with permission-aware export")
check('Click="PreviewPdf_Click"' in movement_xaml and 'PdfDocumentPreviewWindow.ShowPreview' in movement_cs,
      "Product movement history previews filtered rows before PDF export or print")

# All known user-facing PDF paths and print actions converge on the same preview window.
for name in ["ExportActiveReportPdf", "ExportDailyClosingPdf", "ExportAnnualClosingPdf", "ExportGenericSectionPdf", "ExportAccountsPdf", "ExportProductsPdf"]:
    match = re.search(r"private void " + name + r"\([^)]*\)\s*\{", main_cs)
    if not match:
        check(False, name + " exists")
        continue
    start = match.start()
    brace = main_cs.find("{", match.start())
    depth = 0; end = None; in_string = False; escape = False
    for i in range(brace, len(main_cs)):
        c = main_cs[i]
        if in_string:
            if escape: escape = False
            elif c == "\\": escape = True
            elif c == '"': in_string = False
            continue
        if c == '"': in_string = True
        elif c == "{": depth += 1
        elif c == "}":
            depth -= 1
            if depth == 0: end = i + 1; break
    body = main_cs[start:end] if end else ""
    check("PdfDocumentPreviewWindow.ShowPreview" in body, name + " previews before opening the save dialog")

check('PdfDocumentPreviewWindow.ShowPreview' in ledger_cs and 'ShowLedgerDocumentPreview();' in ledger_cs,
      "Account statement export and print buttons share preview-before-output flow")
check('PdfDocumentPreviewWindow.ShowPreview' in main_cs[main_cs.find('private void Print_Click'):main_cs.find('private void WhatsApp_Click')],
      "Generic record print opens a preview before native print dialog")
check('new PrintDialog()' in preview_cs and 'PrintDocument(paginator' in preview_cs and 'new SaveFileDialog' in preview_cs,
      "Only the shared preview component invokes SaveFileDialog and PrintDialog after review")
check('FlowDocumentReader' in preview_cs and 'FlowDocumentReaderViewingMode.Scroll' in preview_cs and 'BreakPageBefore = true' in preview_cs and 'FlowDirection.RightToLeft' in preview_cs and 'PageWidth = 793.70' in preview_cs and 'PageHeight = 1122.52' in preview_cs,
      "Preview component uses a scrollable RTL A4 document reader with explicit page breaks")
check('BorderThickness = new Thickness(1.25)' in preview_cs and 'var headerGroup = new TableRowGroup();' in preview_cs and 'IsHeader = true' not in preview_cs and 'CreateRow(headers, headers, true' in preview_cs and 'لا توجد بيانات مسجلة في هذه الفترة' in preview_cs and 'Brush("#FDE68A")' in preview_cs,
      "Preview component uses a WPF-valid TableRowGroup header, bordered rows and an empty-state row")
check('PdfDocumentPreviewWindow.cs' in project and 'Views\\PdfDocumentPreviewWindow.cs' in project,
      "Shared preview implementation is registered in the explicit legacy project")
check('verify-stage11-invoice-products-preview.py' in workflow,
      "Stage 11 invoice/product/preview verifier runs in the Windows build workflow")

# Backup JSON stays isolated; direct JSON export/report buttons remain absent.
check('Rashidi JSON backup (*.json)' in main_cs and 'ExportGenericSectionJson' not in main_cs,
      "JSON remains isolated to backup/restore, not user-facing report export")
check('SaveFileDialog' not in main_cs[main_cs.find('private void ExportGenericSectionPdf'):main_cs.find('private string ResolveAccountExportCategoryTitle')],
      "Generic section export has no direct save dialog before preview")
check('PrintDialog' not in main_cs and 'PrintDocument' not in main_cs,
      "MainWindow no longer dispatches direct printing outside the shared preview")

print("RESULT: %d passed, %d failed" % (PASS, FAIL))
print("LIMITATION: static XML/source checks only; no C# compiler, MSBuild, WPF runtime, Windows printer or real PDF raster inspection.")
raise SystemExit(1 if FAIL else 0)
