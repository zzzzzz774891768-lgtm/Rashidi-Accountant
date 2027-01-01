#!/usr/bin/env python3
"""Stage 19: searchable vector PDF, Android-style previews and all-account exports.
Static source/XAML acceptance only; it intentionally does not run MSBuild or WPF.
"""
from pathlib import Path
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
PASS = FAIL = 0


def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8-sig", errors="replace")


def check(label, ok):
    global PASS, FAIL
    if ok:
        PASS += 1
        print("PASS:", label)
    else:
        FAIL += 1
        print("FAIL:", label)


pdf = read("Services/PdfExportService.cs")
writer = read("Services/VectorPdfDocumentWriter.cs")
preview = read("Views/PdfDocumentPreviewWindow.cs")
account = read("Views/AccountDetailWindow.xaml.cs")
main = read("Views/MainWindow.xaml.cs")
reports = read("Views/Pages/ReportsView.xaml.cs")
project = read("Rashidi.Accountant.Windows.csproj")
workflow = read(".github/workflows/build-windows.yml")

# Vector pages: a page bitmap must never be the PDF document content.
check("PDF pages are composed from WPF vector geometry", "formatted.BuildGeometry(new Point" in pdf and "dc.DrawGeometry" in pdf and "WriteDrawing(page.Drawing" in writer)
check("Full-page RenderTargetBitmap/JPEG conversion was removed from report renderer", pdf.count("new RenderTargetBitmap(") == 1 and
      "private static BitmapSource CreateFallbackLogo()" in pdf and "new JpegBitmapEncoder" not in pdf and
      writer.count("new RenderTargetBitmap(") == 1 and "CreateLogoImage" in writer and "WriteDrawing(page.Drawing" in writer)
check("Only the optional store logo is encoded as a small JPEG image", "CreateLogoImage" in writer and "new JpegBitmapEncoder" in writer and "Math.Min(900" in writer and "sharedImageObjects" in writer)
check("PDF has a Unicode ToUnicode CMap and an invisible searchable text layer", "/ToUnicode" in writer and "beginbfchar" in writer and "3 Tr" in writer and "WriteSearchableText" in writer and "/ActualText <FEFF" in writer and " BDC" in writer and "EMC" in writer)
check("Arabic visual-order glyph codes carry the original logical text through PDF ActualText", "GetVisualOrderElements" in writer and "elements.Reverse();" in writer and "elements.Reverse(start, end - start);" in writer and "Encoding.BigEndianUnicode.GetBytes(fragment.Text" in writer and "/ActualText <FEFF" in writer)
check("LTR numbers, dates and Latin references keep their order inside RTL text", "IsLeftToRightElement" in writer and "Char.IsDigit(ch)" in writer and "GetVisualOrderElements(text)" in writer)

# PDF file structure and A4 page geometry.
check("PDF writer emits PDF 1.5 header, xref, trailer, startxref and EOF", 'WriteAscii("%PDF-1.5' in writer and 'WriteAscii("xref\\n0 "' in writer and "trailer\\n<< /Size " in writer and "startxref" in writer and "%%EOF" in writer)
check("PDF page tree uses portrait A4 dimensions", "A4Width = 595.0" in writer and "A4Height = 842.0" in writer and '" /MediaBox [0 0 " + PdfNumber(A4Width)' in writer)
check("PDF is generated page-by-page to avoid retaining all rendered pages in memory", "Func<int, Page> renderPage" in writer and "var page = renderPage(pageIndex)" in writer)
check("PDF preview validates Unicode map, Type3 text font, A4 and cross-reference structure", all(token in preview for token in ["/ToUnicode", "beginbfchar", "/Subtype /Type3", "/MediaBox [0 0 595 842]", "startxref", "%%EOF"]))

# Shared Android-style renderer: every report, statement and account directory.
check("All report output uses one common paginated ExportGridReport renderer", "public static void ExportGridReport" in pdf and "MaxRowsPerPage = 24" in pdf and "var rowsPerPage = MaxRowsPerPage" in pdf)
check("Account directory exports through shared renderer", "ExportAccountDirectory" in pdf and "ExportGridReport(filePath" in pdf and "عدد الحسابات:" in pdf)
check("Account statements export through shared renderer", "ExportAccountStatement" in pdf and '"كشف حساب: "' in pdf and "ExportGridReport(filePath" in pdf)
check("Account statements use Android six-column layout for all account types", all(token in pdf for token in ['"م", "التاريخ", "البيان / التفاصيل"', 'isBankWalletStatement ? "لـه (', 'isBankWalletStatement ? "عليـه (', '"الرصيد"']))
check("Statement export includes serials, movement values and running-balance status", "row.Number" in pdf and "row.Lahu" in pdf and "row.Alayh" in pdf and "row.BalanceStatus" in pdf)
check("Account detail preview uses the same six columns and same row snapshot as export", all(token in account for token in ['"م", "التاريخ", "البيان / التفاصيل"', "row.Number", "row.Description", "row.BalanceStatus", "PdfExportService.ExportAccountStatement"]))
check("Account directory preview uses the filtered visible account list and the exact PDF headers", "var sourceRows = _rows.ToList();" in main and "ExportAccountDirectory" in main and "PdfDocumentPreviewWindow.ShowPreview" in main and '"الرصيد (له / عليه)"' in main and '"الرصيد (له / عليه)"' in pdf)
check("The 18 report definitions continue through preview-first PDF workflow", "BuildReportPdfTable" in main and "PdfDocumentPreviewWindow.ShowPreview" in main and "PdfExportService.ExportGridReport" in main and "GetVisibleRows()" in main and "ExportActiveReportPdf" in main and "ExportRequested" in reports)

# Preview and printing: native WPF text document, not screenshot, with full borders.
check("Preview opens in continuous scroll mode while retaining native WPF Find", "FlowDocumentReader" in preview and "IsFindEnabled = true" in preview and "FlowDocumentReaderViewingMode.Scroll" in preview)
check("Preview divides long documents into 24-row pages and repeats the letterhead", "const int rowsPerPage = 24" in preview and "AddPageBreak(document)" in preview and "CreateLetterhead(safeTitle" in preview)
check("Every preview page recreates a golden table header row", "var headerGroup = new TableRowGroup();" in preview and "headerGroup.Rows.Add(CreateRow(headers, headers, true" in preview)
check("Preview cells are fully bordered in black with zebra rows", 'BorderBrush = Brush("#000000")' in preview and "BorderThickness = new Thickness(0.8)" in preview and 'Brush("#F8FAFC")' in preview and 'Brush("#FDE68A")' in preview)
check("Preview rows are height-bounded to match PDF page splitting and limit long cells to two lines", "var textHeight = header ? 28.3 : 27.2" in preview and "LineHeight = fontSize + 0.5" in preview and "Height = textHeight" in preview and "MaxHeight = textHeight" in preview and "ClipToBounds = true" in preview and "LineStackingStrategy.BlockLineHeight" in preview)
check("Preview includes summary, signature areas and page footers", "AddSummaryAndSignatures(document" in preview and "CreatePageFooter" in preview and '"المحاسب", "المستلم", "الاعتماد"' in preview)
check("Print and PDF save remain accessible only after preview", "new SaveFileDialog" in preview and "new PrintDialog" in preview and "PrintDocument(paginator" in preview)
check("All PDFs are verified after save before success is shown", "VerifyPdf(dialog.FileName)" in preview and "PDF نصّي قابل للبحث والنسخ" in preview)

# Explicit project wiring and CI acceptance.
check("Vector writer remains included in the .NET Framework project", "Services\\VectorPdfDocumentWriter.cs" in project)
check("Stage 19 verifier runs in CI before restore/build", "verify-stage19-text-pdf.py" in workflow and workflow.index("verify-stage19-text-pdf.py") < workflow.index("Restore NuGet packages"))

# XML and lexical balance.
try:
    ET.parse(ROOT / "Rashidi.Accountant.Windows.csproj")
    check("Project file remains valid XML", True)
except Exception as exc:
    check("Project file remains valid XML: " + str(exc), False)
for rel in ["Services/PdfExportService.cs", "Services/VectorPdfDocumentWriter.cs", "Views/PdfDocumentPreviewWindow.cs", "Views/AccountDetailWindow.xaml.cs"]:
    text = read(rel)
    depth = 0
    state = "code"
    escape = False
    i = 0
    balanced = True
    while i < len(text):
        ch = text[i]
        nxt = text[i + 1] if i + 1 < len(text) else ""
        if state == "line":
            if ch == "\n": state = "code"
        elif state == "block":
            if ch == "*" and nxt == "/": state = "code"; i += 1
        elif state in ("string", "char"):
            if escape: escape = False
            elif ch == "\\": escape = True
            elif (state == "string" and ch == '"') or (state == "char" and ch == "'"): state = "code"
        else:
            if ch == "/" and nxt == "/": state = "line"; i += 1
            elif ch == "/" and nxt == "*": state = "block"; i += 1
            elif ch == '"': state = "string"
            elif ch == "'": state = "char"
            elif ch == "{": depth += 1
            elif ch == "}":
                depth -= 1
                if depth < 0: balanced = False; break
        i += 1
    balanced = balanced and depth == 0 and state not in ("string", "char", "block")
    check(rel + " has balanced lexical braces", balanced)

# Independent behavioral mirror of the RTL visual-order strategy for a mixed Arabic/number phrase.
def visual_order(text):
    elements = list(text)
    rtl = lambda e: any((0x0590 <= ord(c) <= 0x08ff) or (0xfb1d <= ord(c) <= 0xfefc) for c in e)
    ltr = lambda e: any(c.isdigit() or (c.isalpha() and not rtl(c)) for c in e) or all(c in ".,-/:%+()[]_" for c in e)
    if not any(rtl(e) for e in elements): return elements
    elements.reverse()
    start = 0
    while start < len(elements):
        if not ltr(elements[start]):
            start += 1; continue
        end = start + 1
        while end < len(elements) and ltr(elements[end]): end += 1
        elements[start:end] = reversed(elements[start:end])
        start = end
    return "".join(elements)
check("RTL text layer preserves original Arabic search phrase while keeping numeric runs ordered", visual_order("الراشدي 123") == "123 يدشارلا" and visual_order("التاريخ 2026-12-16") == "2026-12-16 خيراتلا")

print("RESULT: %d passed, %d failed" % (PASS, FAIL))
print("LIMITATION: Static source/XAML verification only. No MSBuild, C# compilation, Windows WPF rendering, printer test or real application PDF was executed.")
raise SystemExit(1 if FAIL else 0)
