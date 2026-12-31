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
    /// WPF shapes Arabic text and turns glyphs into vector outlines. The PDF writer adds
    /// a Unicode ToUnicode text layer, so exported reports are searchable and copyable.
    /// Only the optional shop logo remains a small embedded image; pages are never rasterized.
    /// </summary>
    public static class PdfExportService
    {
        // A4 portrait in WPF DIPs (96 DPI); vector output is scaled to the PDF A4 page.
        private const double PageWidth = 793.70;
        private const double PageHeight = 1122.52;
        // Proportions are scaled from Android's 1190 x 1684 A4 canvas (0.667 DIP per px).
        private const double Margin = 26.67;
        private const double HeaderTop = 24.0;
        private const double HeaderCardHeight = 129.33;
        private const double TableTop = 165.33;
        private const double TableHeaderHeight = 30.67;
        private const double FooterLineY = 1080.0;
        private const double FooterY = 1084.0;
        private const double AndroidRowHeight = 29.33;
        private const int MaxRowsPerPage = 24;
        private const int MaxReportRowsX86 = 12000;
        private const int MaxReportPagesX86 = 500;

        private static readonly CultureInfo ArabicCulture = CultureInfo.InvariantCulture; // أرقام 0-9 كما في أندرويد
        private static readonly FontFamily ArabicFontFamily = new FontFamily("Tahoma, Arial, Segoe UI, Microsoft Sans Serif");
        private static readonly Typeface RegularTypeface = new Typeface(ArabicFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        private static readonly Typeface BoldTypeface = new Typeface(ArabicFontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        [ThreadStatic]
        private static List<VectorPdfDocumentWriter.TextFragment> _activeTextFragments;

        /// <summary>
        /// Uses the machine clock when it is plausible. On PCs with a reset CMOS clock
        /// (for example 2007-01-01), use the latest valid transaction date in the report
        /// instead of printing an obviously unrelated issue date on the statement.
        /// This is a display fallback only; it does not alter transaction dates.
        /// </summary>
        public static DateTime ResolveReportDate(DateTime systemDate, IList<string> headers, IList<IList<string>> rows)
        {
            if (systemDate.Year >= 2020 && systemDate.Year <= 2099) return systemDate;
            if (headers == null || rows == null) return systemDate;

            var dateColumn = -1;
            for (var i = 0; i < headers.Count; i++)
            {
                var header = (headers[i] ?? String.Empty).Trim();
                if (header == "التاريخ" || header.IndexOf("التاريخ", StringComparison.Ordinal) >= 0 ||
                    header.Equals("date", StringComparison.OrdinalIgnoreCase))
                { dateColumn = i; break; }
            }
            if (dateColumn < 0) return systemDate;

            var formats = new[]
            {
                "yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss",
                "yyyy/MM/dd", "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy",
                "yyyyMMdd"
            };
            DateTime latest = DateTime.MinValue;
            foreach (var row in rows)
            {
                if (row == null || dateColumn >= row.Count) continue;
                var raw = (row[dateColumn] ?? String.Empty).Trim();
                if (raw.Length > 10 && raw.Length >= 10) raw = raw.Substring(0, 10);
                DateTime parsed;
                if (!DateTime.TryParseExact(raw, formats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces, out parsed))
                {
                    if (!DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out parsed))
                        continue;
                }
                if (parsed.Year < 2020 || parsed.Year > 2099) continue;
                if (parsed > latest) latest = parsed;
            }
            return latest == DateTime.MinValue ? systemDate : latest;
        }

        public sealed class StatementRow
        {
            public string Number { get; set; }
            public string Date { get; set; }
            public string Reference { get; set; }
            public string Type { get; set; }
            public string Description { get; set; }
            public string Counterpart { get; set; }
            public string UserName { get; set; }
            public string Lahu { get; set; }
            public string Alayh { get; set; }
            public string Balance { get; set; }
            public string BalanceStatus { get; set; }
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
            string accountName, string accountCategory, string periodText, string statementSummary,
            string currency, string userName, IList<StatementRow> rows, JObject storeSettings = null)
        {
            var safeRows = rows ?? new List<StatementRow>();
            // Android flips the labels only for bank and wallet asset accounts.
            var isBankWalletStatement = String.Equals(accountCategory, "bank", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(accountCategory, "wallet", StringComparison.OrdinalIgnoreCase);
            var showBalance = ReadStoreBool(storeSettings, "showRemainingBalanceOnPrint", true);
            var headers = new List<string>
            {
                "م", "التاريخ", "البيان / التفاصيل",
                isBankWalletStatement ? "لـه (-)" : "لـه (+)",
                isBankWalletStatement ? "عليـه (+)" : "عليـه (-)"
            };
            if (showBalance) headers.Add("الرصيد");

            var gridRows = safeRows.Select((row, index) =>
            {
                var values = new List<string>
                {
                    row == null || String.IsNullOrWhiteSpace(row.Number) ? (index + 1).ToString(CultureInfo.InvariantCulture) : row.Number,
                    row == null ? "-" : (String.IsNullOrWhiteSpace(row.Date) ? "-" : row.Date),
                    row == null || String.IsNullOrWhiteSpace(row.Description) ? "-" : row.Description,
                    row == null ? "-" : (String.IsNullOrWhiteSpace(row.Lahu) ? "-" : row.Lahu),
                    row == null ? "-" : (String.IsNullOrWhiteSpace(row.Alayh) ? "-" : row.Alayh)
                };
                if (showBalance)
                    values.Add(row == null ? "-" : ((row.Balance ?? "-") + (String.IsNullOrWhiteSpace(row.BalanceStatus) ? String.Empty : " (" + row.BalanceStatus + ")")));
                return (IList<string>)values;
            }).ToList();

            var summary = statementSummary ?? String.Empty;
            if (String.IsNullOrWhiteSpace(summary)) summary = "اكتمل عرض جميع السجلات.";
            ExportGridReport(filePath, storeName, storeAddress, storePhone,
                "كشف حساب: " + (accountName ?? "حساب"),
                String.IsNullOrWhiteSpace(periodText) ? "كل الفترات" : periodText,
                summary, userName, headers, gridRows, storeSettings);
        }

        /// <summary>
        /// Returns the same store/bundled/fallback logo chain used by the PDF exporter.
        /// Preview used to decode only logoDataUrl, so it silently hid the bundled logo.
        /// </summary>
        public static BitmapSource ResolveLogoForPreview(JObject storeSettings)
        {
            return DecodeLogo(storeSettings == null ? null : storeSettings["logoDataUrl"]?.ToString())
                ?? LoadBundledLogo()
                ?? CreateFallbackLogo();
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

            var safeHeaders = headers.Select(value => value ?? String.Empty).ToList();
            var safeRows = rows == null
                ? new List<IList<string>>()
                : rows.Where(row => row != null).Select(row => (IList<string>)row.ToList()).ToList();

            if (safeRows.Count > MaxReportRowsX86) throw new InvalidOperationException("عدد صفوف التقرير يتجاوز الحد الآمن لتصدير PDF على نظام 32-bit (12,000 صف).");
            var rowHeight = AndroidRowHeight;
            var headerHeight = TableHeaderHeight;
            var rowsPerPage = MaxRowsPerPage;
            var dataPageCount = Math.Max(1, (int)Math.Ceiling(Math.Max(1, safeRows.Count) / (double)rowsPerPage));
            if (dataPageCount > MaxReportPagesX86) throw new InvalidOperationException("عدد صفحات التقرير يتجاوز الحد الآمن على نظام 32-bit.");
            var logo = DecodeLogo(storeSettings == null ? null : storeSettings["logoDataUrl"]?.ToString()) ?? LoadBundledLogo() ?? CreateFallbackLogo();
            var footerNote = storeSettings == null ? String.Empty : (storeSettings["invoiceFooterNote"]?.ToString() ?? String.Empty).Trim();
            var showSignatures = ReadStoreBool(storeSettings, "showPdfSignatures", true);
            var finalSummary = String.IsNullOrWhiteSpace(footerNote) ? (summary ?? String.Empty) :
                ((summary ?? String.Empty).Trim() + (String.IsNullOrWhiteSpace(summary) ? String.Empty : "    •    ") + "ملاحظة: " + footerNote);
            var lastRowCount = safeRows.Count == 0 ? 0 : safeRows.Count - ((dataPageCount - 1) * rowsPerPage);
            var estimatedTableBottom = TableTop + headerHeight + (lastRowCount == 0 ? 42.0 : lastRowCount * rowHeight);
            var summaryHeight = EstimateSummaryHeight(finalSummary, PageWidth - Margin * 2 - 24.0);
            var summaryY = estimatedTableBottom + 16.0;
            var signatureBottom = summaryY + summaryHeight + (showSignatures ? 57.0 : 0.0);
            var summaryOnExtraPage = signatureBottom > FooterLineY - 8.0;
            var pageCount = dataPageCount + (summaryOnExtraPage ? 1 : 0);
            var generatedAt = ResolveReportDate(DateTime.Now, safeHeaders, safeRows);
            var safeTitle = String.IsNullOrWhiteSpace(title) ? "التقرير" : title;
            var safeSubtitle = String.IsNullOrWhiteSpace(subtitle) ? "كل الفترات" : subtitle;
            var isAccountStatement = safeTitle.StartsWith("كشف حساب:", StringComparison.Ordinal);
            var safeStoreName = String.IsNullOrWhiteSpace(storeName) ? "مكتبة واتصالات الراشدي" : storeName;
            var safeAddress = String.IsNullOrWhiteSpace(storeAddress) ? "—" : storeAddress;
            var safePhone = String.IsNullOrWhiteSpace(storePhone) ? "—" : storePhone;
            var safeUser = String.IsNullOrWhiteSpace(userName) ? "غير محدد" : userName;
            var allText = BuildTextIndex(safeHeaders, safeRows, safeTitle, safeSubtitle, finalSummary,
                safeStoreName, safeAddress, safePhone, safeUser, generatedAt, pageCount, safeRows.Count, logo == null);

            VectorPdfDocumentWriter.Write(filePath, pageCount, pageIndex =>
            {
                var summaryOnlyPage = summaryOnExtraPage && pageIndex == dataPageCount;
                var pageRows = summaryOnlyPage ? new List<IList<string>>() : safeRows.Skip(pageIndex * rowsPerPage).Take(rowsPerPage).ToList();
                var showSummary = summaryOnlyPage || (!summaryOnExtraPage && pageIndex == dataPageCount - 1);
                return RenderGridReportPage(safeStoreName, safeAddress, safePhone, safeTitle, safeSubtitle, finalSummary,
                    safeUser, safeHeaders, pageRows, safeRows.Count, pageIndex + 1, pageCount,
                    rowHeight, headerHeight, pageRows.Count == 0 && safeRows.Count == 0,
                    logo, String.Empty, showSignatures && showSummary, showSummary, summaryOnlyPage,
                    summaryOnlyPage ? 260.0 : summaryY, summaryHeight, generatedAt, isAccountStatement);
            }, allText, safeTitle);
        }

        private static IList<string> BuildTextIndex(IList<string> headers, IList<IList<string>> rows,
            string title, string subtitle, string summary, string storeName, string storeAddress, string storePhone,
            string userName, DateTime generatedAt, int pageCount, int totalRows, bool logoMissing)
        {
            var values = new List<string>();
            if (headers != null) values.AddRange(headers);
            if (rows != null) values.AddRange(rows.Where(row => row != null).SelectMany(row => row));
            values.AddRange(new[]
            {
                title, subtitle, summary, storeName, storeAddress, storePhone, userName,
                "العنوان: " + storeAddress, "الهاتف: " + storePhone,
                "تاريخ الإصدار: " + generatedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                "صفحة المعاينة", "عدد البنود: " + totalRows.ToString("N0", CultureInfo.InvariantCulture),
                "عدد السجلات: " + totalRows.ToString("N0", CultureInfo.InvariantCulture),
                "لا توجد بيانات مسجلة في هذه الفترة", "اكتمل عرض جميع السجلات.",
                "المحاسب", "المستلم", "الاعتماد", "الختم والاعتماد:", "توقيع المحاسب / الإدارة:",
                "— يتبع في الصفحة رقم —", "التاريخ: " + generatedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                "تم إنشاء المستند من محاسب الراشدي", "الراشدي", "ملاحظة: " + summary
            });
            if (logoMissing) values.Add("الراشدي");
            for (var page = 1; page <= pageCount; page++)
            {
                values.Add("صفحة " + page.ToString(CultureInfo.InvariantCulture) + " من " + pageCount.ToString(CultureInfo.InvariantCulture));
                values.Add("صفحة " + page.ToString(CultureInfo.InvariantCulture) + " من " + pageCount.ToString(CultureInfo.InvariantCulture) +
                    "    •    عدد السجلات: " + totalRows.ToString("N0", CultureInfo.InvariantCulture) +
                    "    •    المستخدم: " + userName + "    •    تاريخ الإصدار: " + generatedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            }
            return values;
        }

        private static VectorPdfDocumentWriter.Page RenderGridReportPage(string storeName, string storeAddress, string storePhone,
            string title, string subtitle, string summary, string userName, IList<string> headers,
            IList<IList<string>> rows, int totalRows, int pageNumber, int pageCount,
            double rowHeight, double headerHeight, bool showEmptyMessage, BitmapSource logo, string footerNote,
            bool showSignatures, bool showSummary, bool summaryOnlyPage, double summaryY, double summaryHeight,
            DateTime generatedAt, bool isAccountStatement)
        {
            var drawing = new DrawingGroup();
            var textFragments = new List<VectorPdfDocumentWriter.TextFragment>();
            _activeTextFragments = textFragments;
            try
            {
                using (var dc = drawing.Open())
                {
                    dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, PageWidth, PageHeight));
                    DrawReportHeader(dc, storeName, storeAddress, storePhone, title, subtitle, summary, pageNumber, pageCount, totalRows, logo, generatedAt, isAccountStatement);

                    if (!summaryOnlyPage)
                    {
                        var widths = ComputeSmartColumnWidths(headers, PageWidth - Margin * 2);
                        DrawFullGridTable(dc, headers, rows, widths, rowHeight, headerHeight, showEmptyMessage);
                    }

                    if (showSummary)
                    {
                        DrawSummaryPanel(dc, summary, summaryY, summaryHeight);
                        if (showSignatures) DrawSignaturePanel(dc, summaryY + summaryHeight + 5.0, isAccountStatement);
                    }

                    if (isAccountStatement)
                    {
                        if (pageNumber < pageCount) DrawStatementContinuation(dc, pageNumber + 1, pageCount);
                    }
                    else
                    {
                        DrawFooter(dc, userName, pageNumber, pageCount, totalRows, generatedAt);
                    }
                }
            }
            finally { _activeTextFragments = null; }
            return new VectorPdfDocumentWriter.Page(drawing, textFragments);
        }

        private static void DrawReportHeader(DrawingContext dc, string storeName, string storeAddress,
            string storePhone, string title, string subtitle, string summary, int pageNumber, int pageCount, int totalRows,
            BitmapSource logo, DateTime generatedAt, bool isAccountStatement)
        {
            // Three balanced lanes mirror Android: report data on the left, a protected
            // 208 px logo lane in the centre, and store metadata on the right.
            var headerRect = new Rect(Margin, HeaderTop, PageWidth - Margin * 2, HeaderCardHeight);
            dc.DrawRoundedRectangle(Brushes.White, FrozenPen(Colors.Black, 1.4), headerRect, 10, 10);
            var centerX = PageWidth / 2.0;
            var logoLane = 138.67;
            var leftRect = new Rect(headerRect.X + 8, headerRect.Y + 9, centerX - logoLane / 2.0 - headerRect.X - 14, headerRect.Height - 18);
            var rightRect = new Rect(centerX + logoLane / 2.0 + 6, headerRect.Y + 9,
                headerRect.Right - (centerX + logoLane / 2.0 + 6) - 8, headerRect.Height - 18);

            DrawText(dc, String.IsNullOrWhiteSpace(title) ? "التقرير" : title,
                new Rect(leftRect.X, leftRect.Y, leftRect.Width, 23), 14.5, true,
                Color.FromRgb(17, 24, 39), TextAlignment.Center, 1);
            var sectionUnderline = FrozenPen(Color.FromRgb(32, 32, 32), 1.15);
            sectionUnderline.Freeze();
            dc.DrawLine(sectionUnderline, new Point(leftRect.X, leftRect.Y + 23.5), new Point(leftRect.Right, leftRect.Y + 23.5));
            DrawText(dc, String.IsNullOrWhiteSpace(subtitle) ? "كل الفترات" : subtitle,
                new Rect(leftRect.X, leftRect.Y + 26, leftRect.Width, 25), 11.5, false,
                Color.FromRgb(51, 65, 85), TextAlignment.Center, 2);
            DrawText(dc, (isAccountStatement ? "التاريخ: " : "تاريخ الإصدار: ") + generatedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                new Rect(leftRect.X, leftRect.Bottom - 36, leftRect.Width, 15), 11.0, false,
                Color.FromRgb(71, 85, 105), TextAlignment.Center, 1);
            DrawText(dc, "عدد البنود: " + totalRows.ToString("N0", CultureInfo.InvariantCulture),
                new Rect(leftRect.X, leftRect.Bottom - 18, leftRect.Width, 15), 11.0, true,
                Color.FromRgb(51, 65, 85), TextAlignment.Center, 1);

            var name = String.IsNullOrWhiteSpace(storeName) ? "مكتبة واتصالات الراشدي" : storeName;
            DrawText(dc, name, new Rect(rightRect.X, rightRect.Y, rightRect.Width, 23), 14.5, true,
                Color.FromRgb(17, 24, 39), TextAlignment.Right, 1);
            dc.DrawLine(sectionUnderline, new Point(rightRect.X, rightRect.Y + 23.5), new Point(rightRect.Right, rightRect.Y + 23.5));
            DrawText(dc, "العنوان: " + (String.IsNullOrWhiteSpace(storeAddress) ? "—" : storeAddress),
                new Rect(rightRect.X, rightRect.Y + 26, rightRect.Width, 22), 11.5, false,
                Color.FromRgb(51, 65, 85), TextAlignment.Right, 2);
            DrawText(dc, "الهاتف: " + (String.IsNullOrWhiteSpace(storePhone) ? "—" : storePhone),
                new Rect(rightRect.X, rightRect.Y + 52, rightRect.Width, 18), 11.5, false,
                Color.FromRgb(51, 65, 85), TextAlignment.Right, 1);
            DrawText(dc, "صفحة " + pageNumber.ToString(CultureInfo.InvariantCulture) + " من " + pageCount.ToString(CultureInfo.InvariantCulture),
                new Rect(rightRect.X, rightRect.Bottom - 18, rightRect.Width, 15), 11.0, true,
                Color.FromRgb(71, 85, 105), TextAlignment.Right, 1);

            if (logo != null)
            {
                var boxSize = 125.33;
                var sourceWidth = Math.Max(1.0, logo.Width);
                var sourceHeight = Math.Max(1.0, logo.Height);
                var scale = Math.Min(boxSize / sourceWidth, boxSize / sourceHeight);
                var drawWidth = sourceWidth * scale;
                var drawHeight = sourceHeight * scale;
                dc.DrawImage(logo, new Rect(centerX - drawWidth / 2.0,
                    headerRect.Y + (headerRect.Height - drawHeight) / 2.0, drawWidth, drawHeight));
            }
            else
            {
                DrawText(dc, "الراشدي", new Rect(centerX - 58, headerRect.Y + 48, 116, 24), 12.0, true,
                    Color.FromRgb(156, 111, 6), TextAlignment.Center, 1);
            }
        }

        /// <summary>لوحة بيانات صغيرة داخل الترويسة: عنوان ذهبي وسطور مقروءة.</summary>
        private static void DrawColumnBlock(DrawingContext dc, string label, Rect bounds, string[] lines)
        {
            dc.DrawRoundedRectangle(Brush(Color.FromRgb(252, 249, 243)),
                FrozenPen(Color.FromRgb(214, 162, 42), 0.9), bounds, 5, 5);
            DrawText(dc, label, new Rect(bounds.X + 7, bounds.Y + 3, bounds.Width - 14, 14), 8.6, true,
                Color.FromRgb(156, 111, 6), TextAlignment.Right, 1);
            var y = bounds.Y + 18.0;
            var lineHeight = 14.0;
            var available = Math.Max(1, (int)Math.Floor((bounds.Height - 22.0) / lineHeight));
            for (var index = 0; index < lines.Length && index < available; index++)
            {
                var bold = index == 0;
                DrawText(dc, lines[index],
                    new Rect(bounds.X + 7, y + index * lineHeight, bounds.Width - 14, lineHeight - 2),
                    bold ? 9.4 : 8.7, bold, Color.FromRgb(17, 24, 39), TextAlignment.Right, 1);
            }
        }

        /// <summary>يحوّل وصف الحساب/الفترة إلى سطور قصيرة صالحة للوحة البيانات.</summary>
        private static IList<string> SplitPartyMeta(string meta)
        {
            var result = new List<string>();
            foreach (var part in (meta ?? String.Empty).Split(new[] { '•' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var clean = part.Trim();
                if (clean.Length > 0) result.Add(clean);
            }
            if (result.Count == 0) result.Add("لا توجد بيانات طرف محددة");
            return result;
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
            // Full black rules are deliberate: every cell is separated horizontally and vertically,
            // including empty cells, to keep the Android-style printed ledger readable.
            // Android uses 2.4 px inner rules and 3.3 px outer rules on a 1190 px A4 page.
            // The WPF renderer uses 793.7 DIP, so scale those exact stroke widths by 793.7 / 1190.
            var borderPen = FrozenPen(Color.FromRgb(0, 0, 0), 1.60);
            var outerPen = FrozenPen(Color.FromRgb(0, 0, 0), 2.20);
            borderPen.Freeze(); outerPen.Freeze();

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
                    var isFinal = first.StartsWith("=", StringComparison.Ordinal) || first.StartsWith("(=)", StringComparison.Ordinal) ||
                        row.Any(value => value != null && value.Contains("صافي رأس المال"));
                    var isSubtotal = first == "★" || row.Any(value => value != null && value.Contains("إجمالي"));
                    var fill = isFinal ? highlightFill : isSubtotal ? totalFill : (rowIndex % 2 == 0 ? whiteFill : zebraFill);
                    var rowRect = new Rect(tableLeft, bodyY, tableRight - tableLeft, rowHeight);
                    dc.DrawRectangle(fill, null, rowRect);

                    for (var column = 0; column < headers.Count; column++)
                    {
                        var cellRect = new Rect(bounds[column].X + 3, bodyY + 2, bounds[column].Width - 6, rowHeight - 4);
                        var value = column < row.Count ? (row[column] ?? String.Empty) : String.Empty;
                        var alignment = IsCenterAlignedCell(headers[column], value) ? TextAlignment.Center : TextAlignment.Right;
                        DrawCellText(dc, value, cellRect, BodyFontSize(headers.Count), isFinal || isSubtotal,
                            Colors.Black, alignment, 2);
                    }
                    bodyY += rowHeight;
                }
            }

            var tableBottom = bodyY;
            // Draw all grid rules after the row fills so backgrounds never erase a line.
            for (var rowLine = 0; rowLine <= rows.Count; rowLine++)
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

        private static double EstimateSummaryHeight(string summary, double width)
        {
            var text = String.IsNullOrWhiteSpace(summary) ? "اكتمل عرض جميع السجلات." : summary;
            var formatted = new FormattedText(text, ArabicCulture, FlowDirection.RightToLeft,
                BoldTypeface, 10.0, Brushes.Black);
            formatted.MaxTextWidth = Math.Max(100.0, width);
            formatted.MaxTextHeight = PageHeight;
            formatted.MaxLineCount = 18;
            formatted.Trimming = TextTrimming.CharacterEllipsis;
            return Math.Max(64.0, formatted.Height + 20.0);
        }

        private static void DrawSummaryPanel(DrawingContext dc, string summary, double y, double height)
        {
            var rect = new Rect(Margin, y, PageWidth - Margin * 2, height);
            dc.DrawRoundedRectangle(Brush(Color.FromRgb(254, 243, 199)),
                FrozenPen(Color.FromRgb(0, 0, 0), 1.25), rect, 6, 6);
            DrawText(dc, String.IsNullOrWhiteSpace(summary) ? "اكتمل عرض جميع السجلات." : summary,
                new Rect(rect.X + 12, rect.Y + 8, rect.Width - 24, rect.Height - 16), 10.0, true,
                Color.FromRgb(17, 24, 39), TextAlignment.Right, 18);
        }

        private static void DrawSignaturePanel(DrawingContext dc, double y, bool isAccountStatement)
        {
            if (isAccountStatement)
            {
                var labels = new[]
                {
                    "الختم والاعتماد: ............................",
                    "توقيع المحاسب / الإدارة: ............................"
                };
                var width = (PageWidth - Margin * 2) / 2.0;
                for (var i = 0; i < labels.Length; i++)
                    DrawText(dc, labels[i], new Rect(Margin + i * width + 7, y + 31, width - 14, 18),
                        9.0, false, Color.FromRgb(17, 24, 39), TextAlignment.Center, 1);
                return;
            }

            var generalLabels = new[] { "المحاسب", "المستلم", "الاعتماد" };
            var generalWidth = (PageWidth - Margin * 2) / 3.0;
            for (var i = 0; i < generalLabels.Length; i++)
            {
                var x = Margin + i * generalWidth;
                var lineY = y + 31;
                dc.DrawLine(FrozenPen(Color.FromRgb(15, 23, 42), 0.9), new Point(x + 18, lineY), new Point(x + generalWidth - 18, lineY));
                DrawText(dc, generalLabels[i], new Rect(x + 10, y + 38, generalWidth - 20, 15), 8.5, true,
                    Color.FromRgb(51, 65, 85), TextAlignment.Center, 1);
            }
        }

        private static void DrawStatementContinuation(DrawingContext dc, int nextPage, int pageCount)
        {
            var text = "— يتبع في الصفحة رقم " + nextPage.ToString(CultureInfo.InvariantCulture) +
                " من " + pageCount.ToString(CultureInfo.InvariantCulture) + " —";
            DrawText(dc, text, new Rect(Margin, FooterY, PageWidth - Margin * 2, 20), 10.0,
                true, Color.FromRgb(17, 24, 39), TextAlignment.Center, 1);
        }

        private static void DrawFooter(DrawingContext dc, string userName, int pageNumber, int pageCount, int totalRows, DateTime generatedAt)
        {
            dc.DrawLine(FrozenPen(Color.FromRgb(0, 0, 0), 0.9),
                new Point(Margin, FooterLineY), new Point(PageWidth - Margin, FooterLineY));
            var footer = "صفحة " + pageNumber.ToString(CultureInfo.InvariantCulture) + " من " + pageCount.ToString(CultureInfo.InvariantCulture) +
                "    •    عدد السجلات: " + totalRows.ToString("N0", CultureInfo.InvariantCulture) +
                "    •    المستخدم: " + (String.IsNullOrWhiteSpace(userName) ? "غير محدد" : userName) +
                "    •    تاريخ الإصدار: " + generatedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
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
                if (header == "م" || header == "#" || header == "رقم تسلسلي") weight = 0.55;
                else if (ContainsAny(header, "البيان", "التفاصيل", "الوصف", "الصنف", "الحساب", "الاسم", "الطرف", "البند", "العميل", "المورد", "الملاحظات", "المنتج")) weight = 2.45;
                else if (ContainsAny(header, "التاريخ", "الوقت", "المرجع", "الرقم", "الكمية", "الهاتف")) weight = 1.05;
                else if (headers.Count <= 3 && i == 0) weight = 2.2;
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
            if (h == "م" || h == "#" || ContainsAny(h, "التاريخ", "الوقت", "الكمية", "السعر", "الإجمالي", "التكلفة", "الرصيد", "له", "لـه", "عليه", "عليـه", "القيمة", "العدد", "الهاتف", "الحالة"))
                return true;
            var text = (value ?? String.Empty).Trim();
            return text == "-" || text == "★" || text == "=" || (text.Length > 0 && text.All(ch => Char.IsDigit(ch) || ".,-+/() %:".IndexOf(ch) >= 0));
        }

        private static double HeaderFontSize(int count)
        {
            return count >= 13 ? 10.6 : count >= 9 ? 11.4 : 12.5;
        }

        private static double BodyFontSize(int count)
        {
            return count >= 13 ? 10.2 : count >= 9 ? 11.1 : 12.0;
        }

        private static void DrawCellText(DrawingContext dc, string value, Rect bounds, double size,
            bool bold, Color color, TextAlignment alignment, int maxLines)
        {
            if (String.IsNullOrWhiteSpace(value)) return;
            value = System.Text.RegularExpressions.Regex.Replace(value, @"(?<=\d)\.00(?!\d)", "");
            var brush = Brush(color);
            var formatted = new FormattedText(value, ArabicCulture, FlowDirection.RightToLeft,
                bold ? BoldTypeface : RegularTypeface, size, brush);
            formatted.MaxTextWidth = Math.Max(8, bounds.Width);
            formatted.MaxTextHeight = Math.Max(6, bounds.Height);
            formatted.MaxLineCount = Math.Max(1, maxLines);
            formatted.TextAlignment = alignment;
            // Android's table cells keep at most two visual lines and end the second line
            // with an ellipsis. CharacterEllipsis is important here: None silently clips
            // long Arabic labels when a narrow column wraps beyond the allowed row height.
            formatted.Trimming = maxLines > 1 ? TextTrimming.CharacterEllipsis : TextTrimming.None;
            var top = bounds.Y + Math.Max(0, (bounds.Height - formatted.Height) / 2d);
            var glyphGeometry = formatted.BuildGeometry(new Point(bounds.X, top));
            dc.PushClip(new RectangleGeometry(bounds));
            dc.DrawGeometry(brush, null, glyphGeometry);
            dc.Pop();
            if (_activeTextFragments != null)
                _activeTextFragments.Add(new VectorPdfDocumentWriter.TextFragment(value, bounds.X, top + formatted.Baseline, size));
        }

        private static void DrawText(DrawingContext dc, string value, Rect bounds, double size,
            bool bold, Color color, TextAlignment alignment, int maxLines)
        {
            DrawCellText(dc, value, bounds, size, bold, color, alignment, maxLines);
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
            if (marker < 0 || dataUrl.Length - marker - 7 > 4 * 1024 * 1024) return null;
            try
            {
                var bytes = Convert.FromBase64String(dataUrl.Substring(marker + 7));
                if (bytes.Length == 0 || bytes.Length > 3 * 1024 * 1024) return null;
                using (var probe = new MemoryStream(bytes, false))
                {
                    var decoder = BitmapDecoder.Create(probe, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    if (decoder.Frames.Count == 0 || decoder.Frames[0].PixelWidth < 1 || decoder.Frames[0].PixelHeight < 1 ||
                        decoder.Frames[0].PixelWidth > 5000 || decoder.Frames[0].PixelHeight > 5000 ||
                        (long)decoder.Frames[0].PixelWidth * decoder.Frames[0].PixelHeight > 16000000L) return null;
                }
                var image = new BitmapImage();
                using (var stream = new MemoryStream(bytes))
                {
                    image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream;
                    image.DecodePixelWidth = 300; image.EndInit(); image.Freeze();
                }
                return image;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("PDF logo decode warning: " + ex.GetType().Name + ": " + ex.Message);
                return null;
            }
        }

        private static BitmapSource LoadBundledLogo()
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri("pack://application:,,,/Assets/rashidi_logo.png", UriKind.Absolute);
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Bundled logo: " + ex); return null; }
        }

        private static BitmapSource CreateFallbackLogo()
        {
            const int width = 360;
            const int height = 132;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var gold = new SolidColorBrush(Color.FromRgb(190, 142, 29));
                var dark = new SolidColorBrush(Color.FromRgb(30, 42, 56));
                gold.Freeze(); dark.Freeze();
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(255, 250, 235)), null, new Rect(2, 2, width - 4, height - 4), 18, 18);
                dc.DrawRoundedRectangle(null, new Pen(gold, 4), new Rect(4, 4, width - 8, height - 8), 16, 16);
                dc.DrawEllipse(gold, null, new Point(66, 66), 37, 37);
                dc.DrawEllipse(dark, null, new Point(66, 66), 25, 25);
                dc.DrawText(new FormattedText("ر", CultureInfo.GetCultureInfo("ar"), FlowDirection.RightToLeft,
                    new Typeface(new FontFamily("Arial"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), 31, Brushes.White), new Point(53, 42));
                dc.DrawText(new FormattedText("محاسب الراشدي", CultureInfo.GetCultureInfo("ar"), FlowDirection.RightToLeft,
                    new Typeface(new FontFamily("Arial"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), 29, dark), new Point(116, 42));
                dc.DrawText(new FormattedText("نظام المحاسبة وإدارة المخزون", CultureInfo.GetCultureInfo("ar"), FlowDirection.RightToLeft,
                    new Typeface(new FontFamily("Arial"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 15, gold), new Point(122, 82));
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }

        private static SolidColorBrush Brush(Color color) { var b = new SolidColorBrush(color); b.Freeze(); return b; }
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Pen> PenCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, Pen>(StringComparer.Ordinal);
        private static Pen FrozenPen(Color color, double thickness)
        {
            var key = color.ToString() + ":" + thickness.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            return PenCache.GetOrAdd(key, _ =>
            {
                var pen = new Pen(Brush(color), thickness);
                pen.Freeze();
                return pen;
            });
        }

    }
}
