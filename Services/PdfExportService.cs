using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Rashidi.Accountant.Windows.Services
{
    /// <summary>
    /// Dependency-free PDF exporter for Windows 7 / .NET Framework 4.8 / x86.
    /// Pages are rendered by WPF first so Arabic shaping and RTL are performed by
    /// the Windows text stack, then embedded as high-resolution JPEG page images
    /// in a standards-compliant PDF 1.4 file. The PDF is visually faithful but
    /// its text is rasterized (not selectable/searchable).
    /// </summary>
    public static class PdfExportService
    {
        private const double PageWidth = 1122.52;   // A4 landscape, 96 DPI DIPs
        private const double PageHeight = 793.70;
        private const double RenderDpi = 144.0;
        private const double Margin = 38.0;
        private const double TableTop = 170.0;
        private const double HeaderHeight = 32.0;
        private const double RowHeight = 28.0;
        private const double FooterY = 748.0;

        private static readonly CultureInfo ArabicCulture = CultureInfo.GetCultureInfo("ar-YE");
        private static readonly Typeface RegularTypeface = new Typeface(new FontFamily("Tahoma"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private static readonly Typeface BoldTypeface = new Typeface(new FontFamily("Tahoma"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        private static readonly double[] ColumnWidths = new[] { 82d, 93d, 80d, 210d, 140d, 75d, 95d, 95d, 135d };
        private static readonly string[] ColumnHeaders = new[] { "التاريخ والوقت", "رقم المرجع", "نوع الحركة", "البيان والتفاصيل", "الحساب المقابل", "المستخدم", "مدين / عليه", "دائن / له", "الرصيد التراكمي" };

        public sealed class StatementRow
        {
            public string Date { get; set; }
            public string Reference { get; set; }
            public string Type { get; set; }
            public string Description { get; set; }
            public string Counterpart { get; set; }
            public string UserName { get; set; }
            public string Debit { get; set; }
            public string Credit { get; set; }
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

        private static readonly double[] DirectoryColumnWidths = new[] { 42d, 230d, 130d, 135d, 115d, 175d, 100d };
        private static readonly string[] DirectoryColumnHeaders = new[] { "م", "اسم الحساب", "التصنيف", "الهاتف", "رقم الحساب", "الرصيد / طبيعته", "الحالة" };

        public static void ExportAccountDirectory(string filePath, string storeName, string storeAddress, string storePhone,
            string categoryTitle, string userName, IList<AccountDirectoryRow> rows)
        {
            if (String.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("مسار ملف PDF مطلوب.", "filePath");
            var safeRows = rows ?? new List<AccountDirectoryRow>();
            var totalRows = safeRows.Count;
            var contentRows = totalRows == 0
                ? new List<AccountDirectoryRow> { new AccountDirectoryRow { Name = "لا توجد حسابات مطابقة للتصفية" } }
                : safeRows.ToList();
            const double directoryRowHeight = 30d;
            var rowsPerPage = Math.Max(1, (int)Math.Floor((FooterY - TableTop - HeaderHeight - 24d) / directoryRowHeight));
            var pageCount = Math.Max(1, (int)Math.Ceiling(contentRows.Count / (double)rowsPerPage));
            WritePdf(filePath, pageCount, pageIndex =>
            {
                var pageRows = contentRows.Skip(pageIndex * rowsPerPage).Take(rowsPerPage).ToList();
                return RenderDirectoryPage(storeName, storeAddress, storePhone, categoryTitle, userName,
                    pageRows, totalRows, pageIndex + 1, pageCount, directoryRowHeight);
            });
        }

        public static void ExportAccountStatement(string filePath, string storeName, string storeAddress, string storePhone,
            string accountName, string accountMeta, string periodSummary, string previousBalance, string currentBalance,
            string balanceStatus, string currency, string userName, IList<StatementRow> rows)
        {
            if (String.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("مسار ملف PDF مطلوب.", "filePath");
            var safeRows = rows ?? new List<StatementRow>();
            var contentRows = safeRows.Count == 0 ? new List<StatementRow> { new StatementRow { Description = "لا توجد حركات ضمن الفترة المحددة" } } : safeRows.ToList();
            var rowsPerPage = Math.Max(1, (int)Math.Floor((FooterY - TableTop - HeaderHeight - 24d) / RowHeight));
            var pageCount = Math.Max(1, (int)Math.Ceiling(contentRows.Count / (double)rowsPerPage));
            WritePdf(filePath, pageCount, pageIndex =>
            {
                var pageRows = contentRows.Skip(pageIndex * rowsPerPage).Take(rowsPerPage).ToList();
                return RenderPage(storeName, storeAddress, storePhone, accountName, accountMeta, periodSummary,
                    previousBalance, currentBalance, balanceStatus, currency, userName, pageRows, pageIndex + 1, pageCount);
            });
        }


        /// <summary>
        /// Exports a general Arabic RTL report with repeated headers, alternating rows and
        /// visible vertical/horizontal table rules (Android-style lined report layout).
        /// </summary>
        public static void ExportGridReport(string filePath, string storeName, string storeAddress, string storePhone,
            string title, string subtitle, string summary, string userName, IList<string> headers,
            IList<IList<string>> rows)
        {
            if (String.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("مسار ملف PDF مطلوب.", "filePath");
            if (headers == null || headers.Count == 0) throw new ArgumentException("يجب تحديد أعمدة التقرير.", "headers");
            var safeRows = rows ?? new List<IList<string>>();
            var contentRows = safeRows.Count == 0
                ? new List<IList<string>> { new List<string> { "لا توجد سجلات مطابقة للفترة أو التصفية الحالية" } }
                : safeRows.ToList();
            var availableWidth = PageWidth - Margin * 2;
            var columnWidth = availableWidth / headers.Count;
            var rowHeight = headers.Count >= 14 ? 24d : headers.Count >= 10 ? 26d : 29d;
            var rowsPerPage = Math.Max(1, (int)Math.Floor((FooterY - TableTop - HeaderHeight - 24d) / rowHeight));
            var pageCount = Math.Max(1, (int)Math.Ceiling(contentRows.Count / (double)rowsPerPage));
            WritePdf(filePath, pageCount, pageIndex => RenderGridReportPage(storeName, storeAddress, storePhone,
                title, subtitle, summary, userName, headers, contentRows.Skip(pageIndex * rowsPerPage).Take(rowsPerPage).ToList(),
                contentRows.Count, pageIndex + 1, pageCount, columnWidth, rowHeight));
        }

        private static byte[] RenderGridReportPage(string storeName, string storeAddress, string storePhone,
            string title, string subtitle, string summary, string userName, IList<string> headers,
            IList<IList<string>> rows, int totalRows, int pageNumber, int pageCount, double columnWidth, double rowHeight)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, PageWidth, PageHeight));
                DrawText(dc, String.IsNullOrWhiteSpace(storeName) ? "محاسب الراشدي" : storeName,
                    new Rect(Margin, 16, PageWidth - Margin * 2, 26), 17, true, Color.FromRgb(15, 23, 42), TextAlignment.Center);
                var contact = String.Join(" • ", new[] { storeAddress, storePhone }.Where(x => !String.IsNullOrWhiteSpace(x)));
                DrawText(dc, contact, new Rect(Margin, 43, PageWidth - Margin * 2, 16), 8, false, Color.FromRgb(71, 85, 105), TextAlignment.Center);
                DrawText(dc, title ?? "تقرير", new Rect(Margin, 63, PageWidth - Margin * 2, 28), 16, true, Color.FromRgb(30, 64, 175), TextAlignment.Center);
                DrawText(dc, subtitle ?? String.Empty, new Rect(Margin, 92, PageWidth - Margin * 2, 20), 8.5, false, Color.FromRgb(51, 65, 85), TextAlignment.Center);
                DrawText(dc, summary ?? ("عدد السجلات: " + totalRows.ToString("N0", CultureInfo.InvariantCulture)),
                    new Rect(Margin, 116, PageWidth - Margin * 2, 28), 8.1, true, Color.FromRgb(30, 41, 59), TextAlignment.Right);

                var right = PageWidth - Margin;
                DrawDynamicGridRow(dc, ref right, TableTop, HeaderHeight, headers, true, 0, columnWidth, headers.Count);
                var y = TableTop + HeaderHeight;
                for (var i = 0; i < rows.Count; i++)
                {
                    var row = rows[i] ?? new List<string>();
                    right = PageWidth - Margin;
                    DrawDynamicGridRow(dc, ref right, y, rowHeight, row, false, i, columnWidth, headers.Count);
                    y += rowHeight;
                }
                var footerLine = new Pen(new SolidColorBrush(Color.FromRgb(203, 213, 225)), 0.8);
                dc.DrawLine(footerLine, new Point(Margin, FooterY - 8), new Point(PageWidth - Margin, FooterY - 8));
                var footer = "صفحة " + pageNumber.ToString(CultureInfo.InvariantCulture) + " من " + pageCount.ToString(CultureInfo.InvariantCulture) +
                    "    •    السجلات: " + totalRows.ToString("N0", CultureInfo.InvariantCulture) +
                    "    •    المستخدم: " + (String.IsNullOrWhiteSpace(userName) ? "غير محدد" : userName) +
                    "    •    تاريخ الإصدار: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                DrawText(dc, footer, new Rect(Margin, FooterY, PageWidth - Margin * 2, 20), 7.4, false, Color.FromRgb(100, 116, 139), TextAlignment.Center);
                DrawText(dc, "تم إنشاء التقرير من محاسب الراشدي", new Rect(Margin, FooterY + 19, PageWidth - Margin * 2, 14), 6.8, false, Color.FromRgb(148, 163, 184), TextAlignment.Center);
            }

            var pixelWidth = (int)Math.Ceiling(PageWidth * RenderDpi / 96d);
            var pixelHeight = (int)Math.Ceiling(PageHeight * RenderDpi / 96d);
            var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, RenderDpi, RenderDpi, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new MemoryStream()) { encoder.Save(stream); return stream.ToArray(); }
        }

        private static void DrawDynamicGridRow(DrawingContext dc, ref double right, double y, double height,
            IList<string> cells, bool header, int rowIndex, double columnWidth, int columnCount)
        {
            var background = header ? Color.FromRgb(30, 58, 138) :
                (rowIndex % 2 == 0 ? Color.FromRgb(248, 250, 252) : Colors.White);
            var border = new Pen(new SolidColorBrush(Color.FromRgb(203, 213, 225)), 0.75);
            var fontSize = header ? (columnCount >= 14 ? 6.3 : columnCount >= 10 ? 7.0 : 8.1) :
                (columnCount >= 14 ? 5.9 : columnCount >= 10 ? 6.5 : 7.6);
            for (var i = 0; i < columnCount; i++)
            {
                var width = i == columnCount - 1 ? right - Margin : columnWidth;
                var rect = new Rect(right - width, y, width, height);
                dc.DrawRectangle(new SolidColorBrush(background), border, rect);
                var value = cells != null && i < cells.Count ? cells[i] : String.Empty;
                DrawText(dc, value ?? String.Empty, new Rect(rect.X + 3, rect.Y + 2, Math.Max(4, rect.Width - 6), rect.Height - 4),
                    fontSize, header, header ? Colors.White : Color.FromRgb(30, 41, 59), TextAlignment.Center);
                right -= width;
            }
        }

        private static byte[] RenderPage(string storeName, string storeAddress, string storePhone, string accountName,
            string accountMeta, string periodSummary, string previousBalance, string currentBalance, string balanceStatus,
            string currency, string userName, IList<StatementRow> rows, int pageNumber, int pageCount)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, PageWidth, PageHeight));
                DrawText(dc, storeName ?? "محاسب الراشدي", new Rect(Margin, 18, PageWidth - Margin * 2, 28), 18, true, Color.FromRgb(15, 23, 42), TextAlignment.Center);
                var contact = String.Join(" • ", new[] { storeAddress, storePhone }.Where(part => !String.IsNullOrWhiteSpace(part)));
                DrawText(dc, contact, new Rect(Margin, 48, PageWidth - Margin * 2, 18), 8.5, false, Color.FromRgb(71, 85, 105), TextAlignment.Center);
                DrawText(dc, "كشف حساب", new Rect(Margin, 72, PageWidth - Margin * 2, 30), 17, true, Color.FromRgb(30, 64, 175), TextAlignment.Center);
                DrawText(dc, accountName ?? "حساب", new Rect(Margin, 103, PageWidth - Margin * 2, 24), 13, true, Color.FromRgb(15, 23, 42), TextAlignment.Center);
                DrawText(dc, accountMeta ?? String.Empty, new Rect(Margin, 128, PageWidth - Margin * 2, 18), 8, false, Color.FromRgb(71, 85, 105), TextAlignment.Center);
                var summary = String.Join("    •    ", new[] { previousBalance, periodSummary, "الرصيد الحالي: " + (currentBalance ?? "0") + " " + (currency ?? "ر.ي") + " • " + (balanceStatus ?? String.Empty) }.Where(part => !String.IsNullOrWhiteSpace(part)));
                DrawText(dc, summary, new Rect(Margin, 147, PageWidth - Margin * 2, 20), 8.2, true, Color.FromRgb(30, 41, 59), TextAlignment.Right);

                var right = (PageWidth + ColumnWidths.Sum()) / 2d;
                var x = right;
                DrawTableRow(dc, ref x, TableTop, HeaderHeight, ColumnHeaders, true, 0);
                var y = TableTop + HeaderHeight;
                for (var index = 0; index < rows.Count; index++)
                {
                    var row = rows[index] ?? new StatementRow();
                    var cells = new[] { row.Date, row.Reference, row.Type, row.Description, row.Counterpart, row.UserName, row.Debit, row.Credit, row.Balance };
                    x = right;
                    DrawTableRow(dc, ref x, y, RowHeight, cells, false, index);
                    y += RowHeight;
                }
                if (rows.Count == 0)
                    DrawText(dc, "لا توجد حركات ضمن الفترة المحددة", new Rect(Margin, y + 14, PageWidth - Margin * 2, 26), 11, true, Color.FromRgb(100, 116, 139), TextAlignment.Center);

                var footerLine = new Pen(new SolidColorBrush(Color.FromRgb(203, 213, 225)), 0.7);
                dc.DrawLine(footerLine, new Point(Margin, FooterY - 8), new Point(PageWidth - Margin, FooterY - 8));
                var footer = "صفحة " + pageNumber.ToString(CultureInfo.InvariantCulture) + " من " + pageCount.ToString(CultureInfo.InvariantCulture) +
                    "    •    المستخدم: " + (String.IsNullOrWhiteSpace(userName) ? "غير محدد" : userName) +
                    "    •    تاريخ الإصدار: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                DrawText(dc, footer, new Rect(Margin, FooterY, PageWidth - Margin * 2, 22), 7.6, false, Color.FromRgb(100, 116, 139), TextAlignment.Center);
                DrawText(dc, "تم إنشاء هذا الكشف من محاسب الراشدي", new Rect(Margin, FooterY + 21, PageWidth - Margin * 2, 15), 7, false, Color.FromRgb(148, 163, 184), TextAlignment.Center);
            }

            var pixelWidth = (int)Math.Ceiling(PageWidth * RenderDpi / 96d);
            var pixelHeight = (int)Math.Ceiling(PageHeight * RenderDpi / 96d);
            var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, RenderDpi, RenderDpi, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new MemoryStream())
            {
                encoder.Save(stream);
                return stream.ToArray();
            }
        }

        private static byte[] RenderDirectoryPage(string storeName, string storeAddress, string storePhone,
            string categoryTitle, string userName, IList<AccountDirectoryRow> rows, int totalRows,
            int pageNumber, int pageCount, double rowHeight)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, PageWidth, PageHeight));
                DrawText(dc, storeName ?? "محاسب الراشدي", new Rect(Margin, 18, PageWidth - Margin * 2, 28),
                    18, true, Color.FromRgb(15, 23, 42), TextAlignment.Center);
                var contact = String.Join(" • ", new[] { storeAddress, storePhone }.Where(part => !String.IsNullOrWhiteSpace(part)));
                DrawText(dc, contact, new Rect(Margin, 48, PageWidth - Margin * 2, 18),
                    8.5, false, Color.FromRgb(71, 85, 105), TextAlignment.Center);
                DrawText(dc, "دليل الحسابات المالية", new Rect(Margin, 72, PageWidth - Margin * 2, 30),
                    17, true, Color.FromRgb(30, 64, 175), TextAlignment.Center);
                DrawText(dc, "التصنيف: " + (String.IsNullOrWhiteSpace(categoryTitle) ? "جميع الحسابات" : categoryTitle),
                    new Rect(Margin, 105, PageWidth - Margin * 2, 22), 12, true,
                    Color.FromRgb(15, 23, 42), TextAlignment.Center);
                var summary = "عدد الحسابات في الكشف: " + totalRows.ToString("N0", CultureInfo.InvariantCulture) +
                    "    •    المستخدم: " + (String.IsNullOrWhiteSpace(userName) ? "غير محدد" : userName) +
                    "    •    تاريخ الإصدار: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                DrawText(dc, summary, new Rect(Margin, 132, PageWidth - Margin * 2, 20),
                    8.2, true, Color.FromRgb(30, 41, 59), TextAlignment.Right);

                var right = (PageWidth + DirectoryColumnWidths.Sum()) / 2d;
                var x = right;
                DrawDirectoryTableRow(dc, ref x, TableTop, HeaderHeight, DirectoryColumnHeaders, true, 0);
                var y = TableTop + HeaderHeight;
                for (var index = 0; index < rows.Count; index++)
                {
                    var row = rows[index] ?? new AccountDirectoryRow();
                    var cells = new[]
                    {
                        row.Number, row.Name, row.Category, row.Phone, row.AccountNumber, row.Balance, row.Status
                    };
                    x = right;
                    DrawDirectoryTableRow(dc, ref x, y, rowHeight, cells, false, index);
                    y += rowHeight;
                }

                var footerLine = new Pen(new SolidColorBrush(Color.FromRgb(203, 213, 225)), 0.7);
                dc.DrawLine(footerLine, new Point(Margin, FooterY - 8), new Point(PageWidth - Margin, FooterY - 8));
                var footer = "صفحة " + pageNumber.ToString(CultureInfo.InvariantCulture) + " من " + pageCount.ToString(CultureInfo.InvariantCulture) +
                    "    •    إجمالي الحسابات: " + totalRows.ToString("N0", CultureInfo.InvariantCulture);
                DrawText(dc, footer, new Rect(Margin, FooterY, PageWidth - Margin * 2, 22),
                    7.6, false, Color.FromRgb(100, 116, 139), TextAlignment.Center);
                DrawText(dc, "تم إنشاء هذا التقرير من محاسب الراشدي", new Rect(Margin, FooterY + 21, PageWidth - Margin * 2, 15),
                    7, false, Color.FromRgb(148, 163, 184), TextAlignment.Center);
            }

            var pixelWidth = (int)Math.Ceiling(PageWidth * RenderDpi / 96d);
            var pixelHeight = (int)Math.Ceiling(PageHeight * RenderDpi / 96d);
            var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, RenderDpi, RenderDpi, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new MemoryStream())
            {
                encoder.Save(stream);
                return stream.ToArray();
            }
        }

        private static void DrawDirectoryTableRow(DrawingContext dc, ref double right, double y,
            double height, string[] cells, bool header, int rowIndex)
        {
            var background = header ? Color.FromRgb(30, 58, 138) :
                (rowIndex % 2 == 0 ? Color.FromRgb(248, 250, 252) : Colors.White);
            var border = new Pen(new SolidColorBrush(Color.FromRgb(203, 213, 225)), 0.75);
            for (var i = 0; i < DirectoryColumnWidths.Length; i++)
            {
                var width = DirectoryColumnWidths[i];
                var rect = new Rect(right - width, y, width, height);
                dc.DrawRectangle(new SolidColorBrush(background), border, rect);
                var alignment = i == 1 || i == 2 ? TextAlignment.Right : TextAlignment.Center;
                DrawText(dc, i < cells.Length ? cells[i] : String.Empty,
                    new Rect(rect.X + 4, rect.Y + 2, rect.Width - 8, rect.Height - 4),
                    header ? 8.5 : 8, header, header ? Colors.White : Color.FromRgb(30, 41, 59), alignment);
                right -= width;
            }
        }

        private static void DrawTableRow(DrawingContext dc, ref double right, double y, double height, string[] cells, bool header, int rowIndex)
        {
            var background = header ? Color.FromRgb(30, 58, 138) : (rowIndex % 2 == 0 ? Color.FromRgb(248, 250, 252) : Colors.White);
            var border = new Pen(new SolidColorBrush(Color.FromRgb(203, 213, 225)), 0.65);
            for (var i = 0; i < ColumnWidths.Length; i++)
            {
                var width = ColumnWidths[i];
                var rect = new Rect(right - width, y, width, height);
                dc.DrawRectangle(new SolidColorBrush(background), border, rect);
                DrawText(dc, i < cells.Length ? cells[i] : String.Empty,
                    new Rect(rect.X + 3, rect.Y + 2, rect.Width - 6, rect.Height - 4),
                    header ? 8.1 : 7.6, header, header ? Colors.White : Color.FromRgb(30, 41, 59), i == 3 || i == 4 ? TextAlignment.Right : TextAlignment.Center);
                right -= width;
            }
        }

        private static void DrawText(DrawingContext dc, string value, Rect bounds, double size, bool bold, Color color, TextAlignment alignment)
        {
            if (String.IsNullOrEmpty(value)) return;
            var formatted = new FormattedText(value, ArabicCulture, FlowDirection.RightToLeft,
                bold ? BoldTypeface : RegularTypeface, size, new SolidColorBrush(color));
            formatted.MaxTextWidth = Math.Max(8, bounds.Width);
            formatted.MaxTextHeight = Math.Max(6, bounds.Height);
            formatted.TextAlignment = alignment;
            formatted.Trimming = TextTrimming.CharacterEllipsis;
            dc.PushClip(new RectangleGeometry(bounds));
            dc.DrawText(formatted, new Point(bounds.X, bounds.Y + Math.Max(0, (bounds.Height - formatted.Height) / 2d)));
            dc.Pop();
        }

        private static void WritePdf(string path, int pageCount, Func<int, byte[]> renderPage)
        {
            if (pageCount < 1 || renderPage == null) throw new InvalidOperationException("لا توجد صفحات لتصديرها.");
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
            var objectCount = 2 + pageCount * 3;
            var offsets = new long[objectCount + 1];
            using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                WriteAscii(file, "%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");
                WriteObject(file, offsets, 1, "<< /Type /Catalog /Pages 2 0 R >>");
                var kids = new StringBuilder();
                for (var i = 0; i < pageCount; i++) kids.Append(3 + i * 3).Append(" 0 R ");
                WriteObject(file, offsets, 2, "<< /Type /Pages /Kids [" + kids + "] /Count " + pageCount.ToString(CultureInfo.InvariantCulture) + " >>");

                // Render and write one page at a time. This keeps peak memory bounded on x86 machines.
                for (var i = 0; i < pageCount; i++)
                {
                    var pageObject = 3 + i * 3;
                    var imageObject = pageObject + 1;
                    var contentObject = pageObject + 2;
                    WriteObject(file, offsets, pageObject,
                        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 842 595] /Resources << /ProcSet [/PDF /ImageC] /XObject << /Im0 " + imageObject.ToString(CultureInfo.InvariantCulture) + " 0 R >> >> /Contents " + contentObject.ToString(CultureInfo.InvariantCulture) + " 0 R >>");

                    var image = renderPage(i);
                    if (image == null || image.Length == 0) throw new InvalidDataException("تعذر رسم صفحة PDF رقم " + (i + 1).ToString(CultureInfo.InvariantCulture));
                    offsets[imageObject] = file.Position;
                    WriteAscii(file, imageObject.ToString(CultureInfo.InvariantCulture) + " 0 obj\n<< /Type /XObject /Subtype /Image /Width " +
                        ((int)Math.Ceiling(PageWidth * RenderDpi / 96d)).ToString(CultureInfo.InvariantCulture) + " /Height " +
                        ((int)Math.Ceiling(PageHeight * RenderDpi / 96d)).ToString(CultureInfo.InvariantCulture) +
                        " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length " + image.Length.ToString(CultureInfo.InvariantCulture) + " >>\nstream\n");
                    file.Write(image, 0, image.Length);
                    WriteAscii(file, "\nendstream\nendobj\n");

                    var content = Encoding.ASCII.GetBytes("q\n842 0 0 595 0 0 cm\n/Im0 Do\nQ\n");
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
