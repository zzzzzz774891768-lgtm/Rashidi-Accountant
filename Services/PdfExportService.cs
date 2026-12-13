using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Services
{
    /// <summary>
    /// Shared Arabic RTL A4 PDF renderer for .NET Framework 4.8 / x86.
    /// Uses the same portrait page proportions, golden table header, bold full grid,
    /// alternating rows, wrapped cell text and repeated page headers as the Android PDF engine.
    /// WPF performs Arabic shaping before the rendered page is embedded in PDF 1.4.
    /// </summary>
    public static class PdfExportService
    {
        // A4 portrait in WPF DIPs (96 DPI); rendered at 144 DPI to a crisp 1191 x 1684 px page.
        private const double PageWidth = 793.70;
        private const double PageHeight = 1122.52;
        private const double RenderDpi = 144.0;
        private const double Margin = 27.0;
        private const double HeaderTop = 20.0;
        private const double HeaderCardHeight = 130.0;
        private const double TableTop = 166.0;
        private const double TableHeaderHeight = 32.0;
        private const double TableBottomLimit = 870.0;
        private const double SummaryTop = 888.0;
        private const double SummaryHeight = 76.0;
        private const double SignatureTop = 978.0;
        private const double FooterLineY = 1080.0;
        private const double FooterY = 1087.0;
        private const int MaxRowsPerPage = 24;

        private static readonly CultureInfo ArabicCulture = CultureInfo.GetCultureInfo("ar-YE");
        private static readonly Typeface RegularTypeface = new Typeface(new FontFamily("Tahoma"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private static readonly Typeface BoldTypeface = new Typeface(new FontFamily("Tahoma"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

        public sealed class StatementRow
        {
            public string Date { get; set; }
            public string Reference { get; set; }
            public string Type { get; set; }
            public string Description { get; set; }
            public string Counterpart { get; set; }
            public string UserName { get; set; }
            public string Lahu { get; set; }
            public string Alayh { get; set; }
            public string Balance { get; set; }
        }

        public sealed class AccountDirectoryRow
        {
            public string Number { get; set; }
            public string Name { get; set; }
            public string Category { get; set; }
            public string Phone { get; set; }
            public string AccountNumber { get; set; }
            public string Balance { get; set; }
            public string Status { get; set; }
        }

        public static void ExportAccountDirectory(string filePath, string storeName, string storeAddress, string storePhone,
            string categoryTitle, string userName, IList<AccountDirectoryRow> rows, JObject storeSettings = null)
        {
            var safeRows = rows ?? new List<AccountDirectoryRow>();
            var headers = new List<string> { "م", "اسم الحساب", "التصنيف", "الهاتف", "رقم الحساب", "الرصيد (له / عليه)", "الحالة" };
            var gridRows = safeRows.Select(row => (IList<string>)new List<string>
            {
                row == null ? "-" : row.Number ?? "-",
                row == null ? "-" : row.Name ?? "-",
                row == null ? "-" : row.Category ?? "-",
                row == null ? "-" : row.Phone ?? "-",
                row == null ? "-" : row.AccountNumber ?? "-",
                row == null ? "-" : row.Balance ?? "-",
                row == null ? "-" : row.Status ?? "-"
            }).ToList();
            var subtitle = String.IsNullOrWhiteSpace(categoryTitle) ? "دليل الحسابات" : categoryTitle;
            var summary = "عدد الحسابات: " + safeRows.Count.ToString("N0", CultureInfo.InvariantCulture);
            ExportGridReport(filePath, storeName, storeAddress, storePhone, "دليل الحسابات", subtitle,
                summary, userName, headers, gridRows, storeSettings);
        }

        public static void ExportAccountStatement(string filePath, string storeName, string storeAddress, string storePhone,
            string accountName, string accountMeta, string periodSummary, string previousBalance, string currentBalance,
            string balanceStatus, string currency, string userName, IList<StatementRow> rows, JObject storeSettings = null)
        {
            var safeRows = rows ?? new List<StatementRow>();
            var headers = new List<string> { "م", "التاريخ", "البيان / التفاصيل", "له (+)", "عليه (-)", "الرصيد" };
            var gridRows = safeRows.Select((row, index) => (IList<string>)new List<string>
            {
                (index + 1).ToString(CultureInfo.InvariantCulture),
                row == null ? "-" : row.Date ?? "-",
                row == null ? "-" : String.Join(" • ", new[] { row.Reference, row.Type, row.Description, row.Counterpart, row.UserName }.Where(value => !String.IsNullOrWhiteSpace(value))),
                row == null ? "-" : row.Lahu ?? "-",
                row == null ? "-" : row.Alayh ?? "-",
                row == null ? "-" : row.Balance ?? "-"
            }).ToList();
            var showBalance = ReadStoreBool(storeSettings, "showRemainingBalanceOnPrint", true);
            var summaryParts = new List<string>();
            if (showBalance && !String.IsNullOrWhiteSpace(previousBalance)) summaryParts.Add(previousBalance);
            if (!String.IsNullOrWhiteSpace(periodSummary)) summaryParts.Add(periodSummary);
            if (showBalance) summaryParts.Add("الرصيد الحالي: " + (currentBalance ?? "0") + " " + (currency ?? "ر.ي") + " • " + (balanceStatus ?? String.Empty));
            var summary = String.Join("    •    ", summaryParts);
            ExportGridReport(filePath, storeName, storeAddress, storePhone,
                "كشف حساب: " + (accountName ?? "حساب"), accountMeta ?? String.Empty,
                summary, userName, headers, gridRows, storeSettings);
        }

        /// <summary>
        /// Shared renderer used by invoices, quotations, inventory reports, daily/annual closings,
        /// generic sections, product movement and financial reports.
        /// </summary>
        public static void ExportGridReport(string filePath, string storeName, string storeAddress, string storePhone,
            string title, string subtitle, string summary, string userName, IList<string> headers,
            IList<IList<string>> rows, JObject storeSettings = null)
        {
            if (String.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("مسار ملف PDF مطلوب.", "filePath");
            if (headers == null || headers.Count == 0) throw new ArgumentException("يجب تحديد أعمدة التقرير.", "headers");

            var safeHeaders = headers.Select(NormalizePdfText).ToList();
            var safeRows = rows == null
                ? new List<IList<string>>()
                : rows.Where(row => row != null).Select(row => (IList<string>)row.Select(NormalizePdfText).ToList()).ToList();
            EnsureSerialColumn(safeHeaders, safeRows);

            var rowHeight = safeHeaders.Count >= 13 ? 29.0 : safeHeaders.Count >= 9 ? 30.0 : 31.0;
            var headerHeight = safeHeaders.Count >= 13 ? 34.0 : TableHeaderHeight;
            var availableTableHeight = TableBottomLimit - TableTop - headerHeight;
            var rowsPerPage = Math.Max(1, Math.Min(MaxRowsPerPage, (int)Math.Floor(availableTableHeight / rowHeight)));
            var pageCount = Math.Max(1, (int)Math.Ceiling(Math.Max(1, safeRows.Count) / (double)rowsPerPage));
            var logo = DecodeLogo(storeSettings == null ? null : storeSettings["logoDataUrl"]?.ToString());
            var footerNote = storeSettings == null ? String.Empty : (storeSettings["invoiceFooterNote"]?.ToString() ?? String.Empty).Trim();
            var showSignatures = ReadStoreBool(storeSettings, "showPdfSignatures", true);

            WritePdf(filePath, pageCount, pageIndex =>
            {
                var pageRows = safeRows.Skip(pageIndex * rowsPerPage).Take(rowsPerPage).ToList();
                return RenderGridReportPage(storeName, storeAddress, storePhone, title, subtitle, summary,
                    userName, safeHeaders, pageRows, safeRows.Count, pageIndex + 1, pageCount,
                    rowHeight, headerHeight, pageRows.Count == 0 && safeRows.Count == 0, logo, footerNote, showSignatures);
            });
        }

        private static byte[] RenderGridReportPage(string storeName, string storeAddress, string storePhone,
            string title, string subtitle, string summary, string userName, IList<string> headers,
            IList<IList<string>> rows, int totalRows, int pageNumber, int pageCount,
            double rowHeight, double headerHeight, bool showEmptyMessage, BitmapSource logo, string footerNote, bool showSignatures)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, PageWidth, PageHeight));
                DrawReportHeader(dc, storeName, storeAddress, storePhone, title, subtitle, summary, pageNumber, pageCount, totalRows, logo);

                var widths = ComputeSmartColumnWidths(headers, PageWidth - Margin * 2);
                var tableBottom = DrawFullGridTable(dc, headers, rows, widths, rowHeight, headerHeight, showEmptyMessage);

                if (pageNumber == pageCount)
                {
                    var summaryY = Math.Max(SummaryTop, tableBottom + 16.0);
                    if (summaryY + SummaryHeight > SignatureTop - 8) summaryY = SummaryTop;
                    var finalSummary = String.IsNullOrWhiteSpace(footerNote) ? (summary ?? String.Empty) :
                        ((summary ?? String.Empty).Trim() + (String.IsNullOrWhiteSpace(summary) ? String.Empty : "    •    ") + "ملاحظة: " + footerNote);
                    DrawSummaryPanel(dc, finalSummary, summaryY, SummaryHeight);
                    if (showSignatures) DrawSignaturePanel(dc, SignatureTop);
                }

                DrawFooter(dc, userName, pageNumber, pageCount, totalRows);
            }

            var pixelWidth = (int)Math.Ceiling(PageWidth * RenderDpi / 96d);
            var pixelHeight = (int)Math.Ceiling(PageHeight * RenderDpi / 96d);
            var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, RenderDpi, RenderDpi, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new JpegBitmapEncoder { QualityLevel = 94 };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new MemoryStream())
            {
                encoder.Save(stream);
                return stream.ToArray();
            }
        }

        private static void DrawReportHeader(DrawingContext dc, string storeName, string storeAddress,
            string storePhone, string title, string subtitle, string summary, int pageNumber, int pageCount, int totalRows, BitmapSource logo)
        {
            var xLeft = Margin;
            var sideWidth = 292.0;
            var centerWidth = 82.0;
            var xRight = PageWidth - Margin - sideWidth;
            var centerX = (PageWidth - centerWidth) / 2.0;
            var ink = Color.FromRgb(30, 41, 59);
            var muted = Color.FromRgb(71, 85, 105);
            var accent = Color.FromRgb(180, 133, 30);

            // Clean, border-light header: left report details, centered circular logo, right store identity.
            dc.DrawLine(new Pen(Brush(Color.FromRgb(232, 220, 194)), 1.0),
                new Point(Margin, HeaderTop + HeaderCardHeight), new Point(PageWidth - Margin, HeaderTop + HeaderCardHeight));
            dc.DrawLine(new Pen(Brush(Color.FromRgb(235, 238, 242)), 0.8),
                new Point(xLeft + sideWidth + 10, HeaderTop + 8), new Point(xLeft + sideWidth + 10, HeaderTop + HeaderCardHeight - 8));
            dc.DrawLine(new Pen(Brush(Color.FromRgb(235, 238, 242)), 0.8),
                new Point(xRight - 10, HeaderTop + 8), new Point(xRight - 10, HeaderTop + HeaderCardHeight - 8));

            var logoRect = new Rect(centerX + 3, HeaderTop + 20, centerWidth - 6, centerWidth - 6);
            dc.DrawEllipse(Brush(Color.FromRgb(250, 247, 239)), new Pen(Brush(accent), 1.8),
                new Point(logoRect.X + logoRect.Width / 2.0, logoRect.Y + logoRect.Height / 2.0), logoRect.Width / 2.0, logoRect.Height / 2.0);
            if (logo != null)
            {
                var scale = Math.Min((logoRect.Width - 10) / Math.Max(1.0, logo.Width), (logoRect.Height - 10) / Math.Max(1.0, logo.Height));
                var drawWidth = logo.Width * scale;
                var drawHeight = logo.Height * scale;
                var drawRect = new Rect(logoRect.X + (logoRect.Width - drawWidth) / 2.0,
                    logoRect.Y + (logoRect.Height - drawHeight) / 2.0, drawWidth, drawHeight);
                dc.PushClip(new EllipseGeometry(logoRect));
                dc.DrawImage(logo, drawRect);
                dc.Pop();
            }
            else
            {
                DrawText(dc, "RA", logoRect, 18.0, true, accent, TextAlignment.Center, 1);
            }

            DrawText(dc, String.IsNullOrWhiteSpace(title) ? "تقرير" : title,
                new Rect(xLeft, HeaderTop + 10, sideWidth, 25), 14.0, true, ink, TextAlignment.Right, 1);
            DrawText(dc, subtitle ?? String.Empty,
                new Rect(xLeft, HeaderTop + 39, sideWidth, 39), 8.7, false, muted, TextAlignment.Right, 3);
            DrawText(dc, "التاريخ: " + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                new Rect(xLeft, HeaderTop + 82, sideWidth, 17), 9.0, true, ink, TextAlignment.Right, 1);
            DrawText(dc, "عدد البنود: " + totalRows.ToString("N0", CultureInfo.InvariantCulture),
                new Rect(xLeft, HeaderTop + 103, sideWidth, 17), 9.0, true, accent, TextAlignment.Right, 1);

            DrawText(dc, String.IsNullOrWhiteSpace(storeName) ? "محاسب الراشدي" : storeName,
                new Rect(xRight, HeaderTop + 12, sideWidth, 24), 15.0, true, ink, TextAlignment.Right, 1);
            DrawText(dc, String.IsNullOrWhiteSpace(storeAddress) ? "" : storeAddress,
                new Rect(xRight, HeaderTop + 43, sideWidth, 20), 9.0, false, muted, TextAlignment.Right, 2);
            DrawText(dc, String.IsNullOrWhiteSpace(storePhone) ? "" : "الهاتف: " + storePhone,
                new Rect(xRight, HeaderTop + 67, sideWidth, 19), 9.0, false, muted, TextAlignment.Right, 1);
            DrawText(dc, "صفحة " + pageNumber.ToString(CultureInfo.InvariantCulture) + " من " + pageCount.ToString(CultureInfo.InvariantCulture),
                new Rect(xRight, HeaderTop + 101, sideWidth, 18), 9.2, true, accent, TextAlignment.Right, 1);
        }

        private static double DrawFullGridTable(DrawingContext dc, IList<string> headers,
            IList<IList<string>> rows, IList<double> widths, double rowHeight, double headerHeight, bool showEmptyMessage)
        {
            var tableLeft = Margin;
            var tableRight = PageWidth - Margin;
            var tableTop = TableTop;
            var bounds = new List<Rect>();
            var right = tableRight;
            for (var i = 0; i < widths.Count; i++)
            {
                var width = i == widths.Count - 1 ? right - tableLeft : widths[i];
                var rect = new Rect(right - width, tableTop, width, headerHeight);
                bounds.Add(rect);
                right -= width;
            }

            var headerFill = Brush(Color.FromRgb(253, 230, 138));
            var zebraFill = Brush(Color.FromRgb(248, 250, 252));
            var whiteFill = Brushes.White;
            var totalFill = Brush(Color.FromRgb(243, 244, 246));
            var highlightFill = Brush(Color.FromRgb(254, 243, 199));
            var borderPen = new Pen(Brush(Color.FromRgb(0, 0, 0)), 1.60);
            var outerPen = new Pen(Brush(Color.FromRgb(0, 0, 0)), 2.20);

            dc.DrawRectangle(headerFill, null, new Rect(tableLeft, tableTop, tableRight - tableLeft, headerHeight));
            for (var i = 0; i < headers.Count; i++)
            {
                var rect = bounds[i];
                DrawCellText(dc, headers[i], new Rect(rect.X + 3, rect.Y + 2, rect.Width - 6, rect.Height - 4),
                    HeaderFontSize(headers.Count), true, Colors.Black, TextAlignment.Center, 2);
            }

            var bodyY = tableTop + headerHeight;
            if (showEmptyMessage)
            {
                var emptyHeight = Math.Max(42, rowHeight + 8);
                dc.DrawRectangle(whiteFill, null, new Rect(tableLeft, bodyY, tableRight - tableLeft, emptyHeight));
                DrawText(dc, "لا توجد بيانات مسجلة في هذه الفترة", new Rect(tableLeft + 8, bodyY + 2,
                    tableRight - tableLeft - 16, emptyHeight - 4), 10.5, true, Color.FromRgb(71, 85, 105), TextAlignment.Center, 1);
                bodyY += emptyHeight;
            }
            else
            {
                for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
                {
                    var row = rows[rowIndex] ?? new List<string>();
                    var first = row.Count > 0 ? (row[0] ?? String.Empty).Trim() : String.Empty;
                    var isFinal = row.Any(value => value != null && (value.Trim().StartsWith("=", StringComparison.Ordinal) || value.Trim().StartsWith("(=)", StringComparison.Ordinal) || value.Contains("صافي رأس المال")));
                    var isSubtotal = row.Any(value => value != null && (value.Trim() == "*" || value.Contains("إجمالي")));
                    var fill = isFinal ? highlightFill : isSubtotal ? totalFill : (rowIndex % 2 == 0 ? whiteFill : zebraFill);
                    var rowRect = new Rect(tableLeft, bodyY, tableRight - tableLeft, rowHeight);
                    dc.DrawRectangle(fill, null, rowRect);

                    for (var column = 0; column < headers.Count; column++)
                    {
                        var cellRect = new Rect(bounds[column].X + 3, bodyY + 2, bounds[column].Width - 6, rowHeight - 4);
                        var value = column < row.Count ? (row[column] ?? String.Empty) : String.Empty;
                        var alignment = IsCenterAlignedCell(headers[column], value) ? TextAlignment.Center : TextAlignment.Right;
                        DrawCellText(dc, value, cellRect, BodyFontSize(headers.Count), isFinal || isSubtotal,
                            Color.FromRgb(17, 24, 39), alignment, 2);
                    }
                    bodyY += rowHeight;
                }
            }

            var tableBottom = bodyY;
            // Draw all grid rules after the row fills so backgrounds never erase a line.
            for (var rowLine = 0; rowLine <= rows.Count + (showEmptyMessage ? 0 : 0); rowLine++)
            {
                var y = tableTop + headerHeight + rowLine * rowHeight;
                if (y > tableBottom + 0.1) break;
                dc.DrawLine(borderPen, new Point(tableLeft, y), new Point(tableRight, y));
            }
            if (showEmptyMessage)
                dc.DrawLine(borderPen, new Point(tableLeft, tableBottom), new Point(tableRight, tableBottom));

            var x = tableRight;
            dc.DrawLine(borderPen, new Point(x, tableTop), new Point(x, tableBottom));
            for (var i = 0; i < widths.Count; i++)
            {
                x -= widths[i];
                if (i < widths.Count - 1)
                    dc.DrawLine(borderPen, new Point(x, tableTop), new Point(x, tableBottom));
            }
            dc.DrawRectangle(null, outerPen, new Rect(tableLeft, tableTop, tableRight - tableLeft, tableBottom - tableTop));
            return tableBottom;
        }

        private static void DrawSummaryPanel(DrawingContext dc, string summary, double y, double height)
        {
            var rect = new Rect(Margin, y, PageWidth - Margin * 2, height);
            dc.DrawRoundedRectangle(Brush(Color.FromRgb(254, 243, 199)),
                new Pen(Brush(Color.FromRgb(0, 0, 0)), 1.25), rect, 6, 6);
            DrawText(dc, String.IsNullOrWhiteSpace(summary) ? "اكتمل عرض جميع السجلات." : summary,
                new Rect(rect.X + 12, rect.Y + 8, rect.Width - 24, rect.Height - 16), 10.0, true,
                Color.FromRgb(17, 24, 39), TextAlignment.Right, 4);
        }

        private static void DrawSignaturePanel(DrawingContext dc, double y)
        {
            var labels = new[] { "توقيع المحاسب / الإدارة", "الختم والاعتماد" };
            var width = (PageWidth - Margin * 2) / 3.0;
            for (var i = 0; i < labels.Length; i++)
            {
                var x = Margin + i * width;
                var lineY = y + 31;
                dc.DrawLine(new Pen(Brush(Color.FromRgb(15, 23, 42)), 0.9), new Point(x + 18, lineY), new Point(x + width - 18, lineY));
                DrawText(dc, labels[i], new Rect(x + 10, y + 38, width - 20, 15), 8.5, true,
                    Color.FromRgb(51, 65, 85), TextAlignment.Center, 1);
            }
        }

        private static void DrawFooter(DrawingContext dc, string userName, int pageNumber, int pageCount, int totalRows)
        {
            dc.DrawLine(new Pen(Brush(Color.FromRgb(0, 0, 0)), 0.9),
                new Point(Margin, FooterLineY), new Point(PageWidth - Margin, FooterLineY));
            var continuation = pageNumber < pageCount ? "يتبع في الصفحة رقم " + (pageNumber + 1).ToString(CultureInfo.InvariantCulture) + " من " + pageCount.ToString(CultureInfo.InvariantCulture) + "    •    " : String.Empty;
            var footer = continuation + "صفحة " + pageNumber.ToString(CultureInfo.InvariantCulture) + " من " + pageCount.ToString(CultureInfo.InvariantCulture) +
                "    •    عدد السجلات: " + totalRows.ToString("N0", CultureInfo.InvariantCulture) +
                "    •    المستخدم: " + (String.IsNullOrWhiteSpace(userName) ? "غير محدد" : userName) +
                "    •    تاريخ الإصدار: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            DrawText(dc, footer, new Rect(Margin, FooterY, PageWidth - Margin * 2, 16), 8.0, false,
                Color.FromRgb(71, 85, 105), TextAlignment.Center, 1);
            DrawText(dc, "تم إنشاء المستند من محاسب الراشدي", new Rect(Margin, FooterY + 16, PageWidth - Margin * 2, 13), 7.5, false,
                Color.FromRgb(100, 116, 139), TextAlignment.Center, 1);
        }

        private static IList<double> ComputeSmartColumnWidths(IList<string> headers, double totalWidth)
        {
            var weights = new List<double>();
            for (var i = 0; i < headers.Count; i++)
            {
                var header = (headers[i] ?? String.Empty).Trim();
                double weight;
                if (header == "م" || header == "#" || header == "رقم تسلسلي") weight = 0.58;
                else if (ContainsAny(header, "البيان", "التفاصيل", "الوصف", "الصنف", "الحساب", "الاسم", "الطرف", "البند", "العميل", "المورد", "الملاحظات", "المنتج")) weight = 2.35;
                else if (ContainsAny(header, "التاريخ", "الوقت", "المرجع", "الرقم", "الكمية", "الهاتف")) weight = 1.05;
                else if (headers.Count <= 3 && i == 0) weight = 2.0;
                else weight = 1.30;
                weights.Add(weight);
            }
            var totalWeight = weights.Sum();
            if (totalWeight <= 0) totalWeight = 1;
            var widths = weights.Select(weight => totalWidth * weight / totalWeight).ToList();
            if (widths.Count > 0) widths[widths.IndexOf(widths.Max())] += totalWidth - widths.Sum();
            return widths;
        }

        private static bool ContainsAny(string value, params string[] tokens)
        {
            return tokens.Any(token => value.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool IsCenterAlignedCell(string header, string value)
        {
            var h = (header ?? String.Empty).Trim();
            if (h == "م" || h == "#" || ContainsAny(h, "التاريخ", "الوقت", "الكمية", "السعر", "الإجمالي", "التكلفة", "الرصيد", "له", "عليه", "القيمة", "العدد", "الهاتف", "الحالة"))
                return true;
            var text = (value ?? String.Empty).Trim();
            return text == "-" || text == "*" || text == "=" || (text.Length > 0 && text.All(ch => Char.IsDigit(ch) || ".,-+/() %:".IndexOf(ch) >= 0));
        }

        private static double HeaderFontSize(int count)
        {
            return count >= 13 ? 10.0 : count >= 9 ? 11.0 : 11.6;
        }

        private static double BodyFontSize(int count)
        {
            return count >= 13 ? 9.4 : count >= 9 ? 10.4 : 11.2;
        }

        private static void DrawCellText(DrawingContext dc, string value, Rect bounds, double size,
            bool bold, Color color, TextAlignment alignment, int maxLines)
        {
            if (String.IsNullOrWhiteSpace(value)) return;
            value = NormalizePdfText(value);
            var numericOnly = value.Length > 0 && value.All(ch => Char.IsDigit(ch) || ".,-+/() %:".IndexOf(ch) >= 0);
            var drawSize = numericOnly && value.Length > 10 ? Math.Max(6.8, size * 10.0 / value.Length) : size;
            var flow = LooksLikeIsoDate(value) ? FlowDirection.LeftToRight : FlowDirection.RightToLeft;
            var formatted = new FormattedText(value, ArabicCulture, flow,
                bold ? BoldTypeface : RegularTypeface, drawSize, new SolidColorBrush(color));
            formatted.MaxTextWidth = Math.Max(8, bounds.Width);
            formatted.MaxTextHeight = Math.Max(6, bounds.Height);
            formatted.MaxLineCount = Math.Max(1, maxLines);
            formatted.TextAlignment = alignment;
            formatted.Trimming = TextTrimming.None;
            dc.PushClip(new RectangleGeometry(bounds));
            var top = bounds.Y + Math.Max(0, (bounds.Height - formatted.Height) / 2d);
            dc.DrawText(formatted, new Point(bounds.X, top));
            dc.Pop();
        }

        private static void DrawText(DrawingContext dc, string value, Rect bounds, double size,
            bool bold, Color color, TextAlignment alignment, int maxLines)
        {
            DrawCellText(dc, value, bounds, size, bold, color, alignment, maxLines);
        }

        private static string NormalizePdfText(string value)
        {
            if (String.IsNullOrEmpty(value)) return String.Empty;
            var chars = value.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (chars[i] >= '\u0660' && chars[i] <= '\u0669') chars[i] = (char)('0' + chars[i] - '\u0660');
                else if (chars[i] >= '\u06F0' && chars[i] <= '\u06F9') chars[i] = (char)('0' + chars[i] - '\u06F0');
            }
            return new string(chars);
        }

        private static bool LooksLikeIsoDate(string value)
        {
            return value != null && value.Length >= 10 && Char.IsDigit(value[0]) && Char.IsDigit(value[1]) &&
                Char.IsDigit(value[2]) && Char.IsDigit(value[3]) && value[4] == '-' && value[7] == '-';
        }

        private static void EnsureSerialColumn(IList<string> headers, IList<IList<string>> rows)
        {
            if (headers == null || rows == null) return;
            var serialIndex = -1;
            for (var index = 0; index < headers.Count; index++)
                if (String.Equals(headers[index], "م", StringComparison.Ordinal) || String.Equals(headers[index], "#", StringComparison.Ordinal)) { serialIndex = index; break; }
            if (serialIndex < 0)
            {
                headers.Insert(0, "م");
                serialIndex = 0;
            }
            for (var i = 0; i < rows.Count; i++)
                if (rows[i] != null && rows[i].Count == headers.Count - 1)
                    rows[i].Insert(serialIndex, (i + 1).ToString(CultureInfo.InvariantCulture));
        }

        private static bool ReadStoreBool(JObject store, string key, bool fallback)
        {
            if (store == null || store[key] == null || store[key].Type == JTokenType.Null) return fallback;
            bool value; return Boolean.TryParse(store[key].ToString(), out value) ? value : fallback;
        }

        private static BitmapSource DecodeLogo(string dataUrl)
        {
            if (String.IsNullOrWhiteSpace(dataUrl)) return null;
            var marker = dataUrl.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
            if (marker < 0) return null;
            try
            {
                var bytes = Convert.FromBase64String(dataUrl.Substring(marker + 7));
                var image = new BitmapImage();
                using (var stream = new MemoryStream(bytes))
                {
                    image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream;
                    image.DecodePixelWidth = 300; image.EndInit(); image.Freeze();
                }
                return image;
            }
            catch { return null; }
        }

        private static SolidColorBrush Brush(Color color) { return new SolidColorBrush(color); }

        private static void WritePdf(string path, int pageCount, Func<int, byte[]> renderPage)
        {
            if (pageCount < 1 || renderPage == null) throw new InvalidOperationException("لا توجد صفحات لتصديرها.");
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
            var objectCount = 2 + pageCount * 3;
            var offsets = new long[objectCount + 1];
            var pixelWidth = (int)Math.Ceiling(PageWidth * RenderDpi / 96d);
            var pixelHeight = (int)Math.Ceiling(PageHeight * RenderDpi / 96d);
            using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                WriteAscii(file, "%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");
                WriteObject(file, offsets, 1, "<< /Type /Catalog /Pages 2 0 R >>");
                var kids = new StringBuilder();
                for (var i = 0; i < pageCount; i++) kids.Append(3 + i * 3).Append(" 0 R ");
                WriteObject(file, offsets, 2, "<< /Type /Pages /Kids [" + kids + "] /Count " + pageCount.ToString(CultureInfo.InvariantCulture) + " >>");

                // Render one page at a time: memory remains bounded for the required x86 target.
                for (var i = 0; i < pageCount; i++)
                {
                    var pageObject = 3 + i * 3;
                    var imageObject = pageObject + 1;
                    var contentObject = pageObject + 2;
                    WriteObject(file, offsets, pageObject,
                        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /ProcSet [/PDF /ImageC] /XObject << /Im0 " + imageObject.ToString(CultureInfo.InvariantCulture) + " 0 R >> >> /Contents " + contentObject.ToString(CultureInfo.InvariantCulture) + " 0 R >>");

                    var image = renderPage(i);
                    if (image == null || image.Length == 0) throw new InvalidDataException("تعذر رسم صفحة PDF رقم " + (i + 1).ToString(CultureInfo.InvariantCulture));
                    offsets[imageObject] = file.Position;
                    WriteAscii(file, imageObject.ToString(CultureInfo.InvariantCulture) + " 0 obj\n<< /Type /XObject /Subtype /Image /Width " +
                        pixelWidth.ToString(CultureInfo.InvariantCulture) + " /Height " + pixelHeight.ToString(CultureInfo.InvariantCulture) +
                        " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length " + image.Length.ToString(CultureInfo.InvariantCulture) + " >>\nstream\n");
                    file.Write(image, 0, image.Length);
                    WriteAscii(file, "\nendstream\nendobj\n");

                    var content = Encoding.ASCII.GetBytes("q\n595 0 0 842 0 0 cm\n/Im0 Do\nQ\n");
                    offsets[contentObject] = file.Position;
                    WriteAscii(file, contentObject.ToString(CultureInfo.InvariantCulture) + " 0 obj\n<< /Length " + content.Length.ToString(CultureInfo.InvariantCulture) + " >>\nstream\n");
                    file.Write(content, 0, content.Length);
                    WriteAscii(file, "endstream\nendobj\n");
                }

                var xrefOffset = file.Position;
                WriteAscii(file, "xref\n0 " + (objectCount + 1).ToString(CultureInfo.InvariantCulture) + "\n");
                WriteAscii(file, "0000000000 65535 f \n");
                for (var i = 1; i <= objectCount; i++)
                    WriteAscii(file, offsets[i].ToString("0000000000", CultureInfo.InvariantCulture) + " 00000 n \n");
                WriteAscii(file, "trailer\n<< /Size " + (objectCount + 1).ToString(CultureInfo.InvariantCulture) + " /Root 1 0 R >>\nstartxref\n" + xrefOffset.ToString(CultureInfo.InvariantCulture) + "\n%%EOF\n");
            }
        }

        private static void WriteObject(Stream stream, long[] offsets, int objectNumber, string body)
        {
            offsets[objectNumber] = stream.Position;
            WriteAscii(stream, objectNumber.ToString(CultureInfo.InvariantCulture) + " 0 obj\n" + body + "\nendobj\n");
        }

        private static void WriteAscii(Stream stream, string value)
        {
            var bytes = Encoding.ASCII.GetBytes(value);
            stream.Write(bytes, 0, bytes.Length);
        }
    }
}
