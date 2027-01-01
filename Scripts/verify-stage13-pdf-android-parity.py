#!/usr/bin/env python3
"""Stage 13 PDF typography, pagination and Android-style full-grid parity checks.
Static source/XAML validation only; a Windows MSBuild/WPF render is still required.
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

pdf = read("Services/PdfExportService.cs")
pdf_writer = read("Services/VectorPdfDocumentWriter.cs")
preview = read("Views/PdfDocumentPreviewWindow.cs")
project = read("Rashidi.Accountant.Windows.csproj")
workflow = read(".github/workflows/build-windows.yml")

# The common engine is the only final PDF page renderer for all document categories.
for symbol in ["ExportGridReport", "ExportAccountDirectory", "ExportAccountStatement", "RenderGridReportPage", "DrawFullGridTable"]:
    check("Shared PDF engine contains " + symbol, symbol in pdf)
check("Account directory uses the common Android-style table renderer", "ExportGridReport(filePath" in pdf and "عدد الحسابات:" in pdf)
check("Account statement uses the same shared PDF table renderer", '"كشف حساب: "' in pdf and "ExportGridReport(filePath" in pdf)
check("Grid reports use exactly 24 Android-sized body rows per data page", "MaxRowsPerPage = 24" in pdf and "var rowsPerPage = MaxRowsPerPage;" in pdf and "pageIndex * rowsPerPage" in pdf)

# Portrait A4 dimensions and correct PDF image-to-page matrix.
check("PDF pages use A4 portrait media box and WPF-to-PDF coordinate transform", "A4Width = 595.0" in pdf_writer and "A4Height = 842.0" in pdf_writer and '" /MediaBox [0 0 " + PdfNumber(A4Width)' in pdf_writer and "0.75 0 0 -0.75 0 842 cm" in pdf_writer)
check("PDF rendering uses A4 vector geometry and rasterizes only the optional fallback logo", "PageWidth = 793.70" in pdf and "PageHeight = 1122.52" in pdf and "WriteGeometryPath" in pdf_writer and pdf.count("new RenderTargetBitmap(") == 1 and "CreateFallbackLogo" in pdf and pdf_writer.count("new RenderTargetBitmap(") == 1 and "WriteDrawing(page.Drawing" in pdf_writer)
check("Old landscape media box and dimensions are removed", "/MediaBox [0 0 842 595]" not in pdf and "PageWidth = 1122.52" not in pdf)

# Android-like typography: body and header fonts no longer use tiny 5.9-8.1 sizes.
check("PDF body text is raised for standard 1-8 column reports", "count >= 13 ? 10.5 : count >= 9 ? 11.6 : 13.0" in pdf)
check("PDF header text is bold and larger than body text", "count >= 13 ? 10.8 : count >= 9 ? 11.8 : 13.5" in pdf and "HeaderFontSize(headers.Count)" in pdf)
check("Cell text wraps Arabic lines and safely truncates overflow with an ellipsis", "FlowDirection.RightToLeft" in pdf and "MaxLineCount" in pdf and "TextTrimming.CharacterEllipsis" in pdf and "dc.PushClip(new RectangleGeometry(bounds))" in pdf)

# Android table palette and grid treatment.
check("Table header uses Android golden fill", "Color.FromRgb(253, 230, 138)" in pdf)
check("Rows use Android white/zebra fills", "Color.FromRgb(248, 250, 252)" in pdf and "zebraFill" in pdf)
check("Totals and final capital rows are highlighted", "Color.FromRgb(243, 244, 246)" in pdf and "Color.FromRgb(254, 243, 199)" in pdf and "صافي رأس المال" in pdf)
check("Full black horizontal/vertical grid uses Android-scaled 1.60/2.20 DIP rules", ("FrozenPen(Color.FromRgb(0, 0, 0), 1.60)" in pdf or "new Pen(Brush(Color.FromRgb(0, 0, 0)), 1.60)" in pdf) and ("FrozenPen(Color.FromRgb(0, 0, 0), 2.20)" in pdf or "new Pen(Brush(Color.FromRgb(0, 0, 0)), 2.20)" in pdf) and "dc.DrawLine(borderPen" in pdf)
check("Every page redraws the full table heading before body rows", "DrawFullGridTable(dc, headers, rows, widths" in pdf and "DrawCellText(dc, headers[i]" in pdf)
check("Columns are weighted by Arabic header semantics and laid RTL", "ComputeSmartColumnWidths(headers, PageWidth - Margin * 2)" in pdf and "البيان" in pdf and "الاسم" in pdf and "var right = tableRight" in pdf)
check("Final page receives a framed Arabic summary panel and page footer", "DrawSummaryPanel(dc" in pdf and "DrawFooter(dc, userName, pageNumber, pageCount, totalRows, generatedAt)" in pdf)

# The preview and printed page settings now use the same portrait geometry and legible grid.
check("Preview uses the same A4 portrait page dimensions as final PDF", "PageWidth = 793.70" in preview and "PageHeight = 1122.52" in preview and "IsFindEnabled = true" in preview)
check("Preview repeats the Android-sized letterhead and table header on 24-row pages", "var headerGroup = new TableRowGroup();" in preview and "headerGroup.Rows.Add(CreateRow(headers, headers, true" in preview and "CreateLetterhead(safeTitle" in preview and "rowsPerPage = 24" in preview and "AddPageBreak(document)" in preview and "138.67" in preview and "125.33" in preview)
check("Preview uses full black cell borders and zebra/summary highlighting", 'BorderBrush = Brush("#000000")' in preview and 'BorderThickness = new Thickness(0.8)' in preview and 'Brush("#F8FAFC")' in preview and 'Brush("#FEF3C7")' in preview)
check("Preview typography adapts to column count and fixed row height matches PDF pagination", "var fontSize = header ? (count >= 13 ? 10.8 : count >= 9 ? 11.8 : 13.5) : (count >= 13 ? 10.5 : count >= 9 ? 11.6 : 13.0)" in preview and "var textHeight = header ? 28.3 : 27.2" in preview and "LineHeight = fontSize + 0.5" in preview and "Height = textHeight" in preview and "MaxHeight = textHeight" in preview)
check("Preview remains the mandatory step before PDF save and print", "ShowDialog()" in preview and "new SaveFileDialog" in preview and "new PrintDialog" in preview)

# PDF writer correctness and project/build integration.
check("PDF writer retains valid PDF 1.5 xref, trailer and Unicode mapping", 'WriteAscii("%PDF-1.5' in pdf_writer and 'WriteAscii("xref\\n0 ' in pdf_writer and "startxref" in pdf_writer and "/ToUnicode" in pdf_writer and "beginbfchar" in pdf_writer)
check("PDF writer produces searchable vector pages and rasterizes only the optional shop logo", "WriteDrawing(page.Drawing" in pdf_writer and "WriteSearchableText(page.TextFragments" in pdf_writer and "3 Tr" in pdf_writer and "CreateLogoImage" in pdf_writer and "RenderTargetBitmap" in pdf_writer and "Func<int, Page> renderPage" in pdf_writer)
check("PDF engine, vector writer and preview are included in the explicit .NET Framework project", 'Services\\PdfExportService.cs' in project and 'Services\\VectorPdfDocumentWriter.cs' in project and 'Views\\PdfDocumentPreviewWindow.cs' in project)
check("Stage 13 verifier runs in GitHub Actions before NuGet restore and build", "verify-stage13-pdf-android-parity.py" in workflow and workflow.index("verify-stage13-pdf-android-parity.py") < workflow.index("Restore NuGet packages"))

# All actual output sites continue to use the shared renderer and preview workflow.
cs_files = list((ROOT / "Views").rglob("*.cs"))
all_views = "\n".join(path.read_text(encoding="utf-8-sig", errors="replace") for path in cs_files)
check("All three PDF service entry points are wired from UI or shared wrappers", "PdfExportService.ExportGridReport" in all_views and "PdfExportService.ExportAccountDirectory" in all_views and "PdfExportService.ExportAccountStatement" in all_views)
check("Invoice, quote, report, product, closing and statement exports keep preview-first flow", "PdfDocumentPreviewWindow.ShowPreview" in all_views and "PdfExportService.ExportGridReport" in all_views and "PdfExportService.ExportAccountStatement" in all_views)

# Basic source and XAML consistency checks.
try:
    ET.parse(ROOT / "Views/PdfDocumentPreviewWindow.xaml") if (ROOT / "Views/PdfDocumentPreviewWindow.xaml").exists() else True
    check("Preview source XAML/resource companion is valid when present", True)
except Exception as exc:
    check("Preview source XAML/resource companion is valid when present: " + str(exc), False)


# Lexical balance of the two touched C# files (ignore comments and quoted literals).
def balanced_csharp(text):
    depth = 0
    state = "code"
    escape = False
    i = 0
    while i < len(text):
        ch = text[i]
        nxt = text[i + 1] if i + 1 < len(text) else ""
        if state == "line_comment":
            if ch == "\n": state = "code"
        elif state == "block_comment":
            if ch == "*" and nxt == "/": state = "code"; i += 1
        elif state in ("string", "char"):
            if escape: escape = False
            elif ch == "\\": escape = True
            elif (state == "string" and ch == '"') or (state == "char" and ch == "'"): state = "code"
        else:
            if ch == "/" and nxt == "/": state = "line_comment"; i += 1
            elif ch == "/" and nxt == "*": state = "block_comment"; i += 1
            elif ch == '"': state = "string"
            elif ch == "'": state = "char"
            elif ch == "{": depth += 1
            elif ch == "}":
                depth -= 1
                if depth < 0: return False
        i += 1
    return depth == 0 and state not in ("string", "char", "block_comment")

for rel in ["Services/PdfExportService.cs", "Views/PdfDocumentPreviewWindow.cs"]:
    check(rel + " has balanced C# braces and lexical blocks", balanced_csharp(read(rel)))
try:
    ET.parse(ROOT / "Rashidi.Accountant.Windows.csproj")
    check("Legacy .NET Framework project file remains valid XML", True)
except Exception as exc:
    check("Legacy .NET Framework project file remains valid XML: " + str(exc), False)

print("RESULT: %d passed, %d failed" % (PASS, FAIL))
print("LIMITATION: static source checks only; no C# compiler, MSBuild, Windows WPF rendering, real printer or PDF raster comparison ran on this Linux host.")
raise SystemExit(1 if FAIL else 0)
