using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Markup;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>
    /// Shared document preview used before every PDF export and print action.
    /// The same immutable row snapshot is used for the on-screen preview and PDF export callback.
    /// Printing paginates the reviewed FlowDocument through WPF's document paginator.
    /// </summary>
    public sealed class PdfDocumentPreviewWindow : Window
    {
        private readonly FlowDocument _document;
        private readonly Action<string> _exportPdf;
        private readonly string _defaultFileName;

        public PdfDocumentPreviewWindow(string title, string subtitle, string summary,
            IList<string> headers, IList<IList<string>> rows, string defaultFileName, Action<string> exportPdf, JObject storeSettings = null)
        {
            Title = "معاينة المستند — " + (title ?? "تقرير");
            Width = 1180;
            Height = 820;
            MinWidth = 860;
            MinHeight = 620;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FlowDirection = FlowDirection.RightToLeft;
            Background = Brush("#EEF2F7");
            FontFamily = new FontFamily("Segoe UI");
            _exportPdf = exportPdf;
            _defaultFileName = SafeFileName(defaultFileName);
            _document = BuildDocument(title, subtitle, summary, headers, rows, storeSettings);
            System.Windows.Media.NumberSubstitution.SetSubstitution(_document, System.Windows.Media.NumberSubstitutionMethod.European);

            var root = new Grid { Margin = new Thickness(14) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var heading = new Border { Background = Brush("#10233F"), CornerRadius = new CornerRadius(12), Padding = new Thickness(15), Margin = new Thickness(0, 0, 0, 8) };
            var headingStack = new StackPanel();
            headingStack.Children.Add(new TextBlock { Text = title ?? "تقرير", FontSize = 21, FontWeight = FontWeights.Bold, Foreground = Brushes.White });
            headingStack.Children.Add(new TextBlock { Text = subtitle ?? String.Empty, FontSize = 11, Foreground = Brush("#D8E4F2"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            headingStack.Children.Add(new TextBlock { Text = summary ?? String.Empty, FontSize = 11, Foreground = Brush("#FBBF24"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) });
            heading.Child = headingStack;
            Grid.SetRow(heading, 0);
            root.Children.Add(heading);

            var actions = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
            var rightActions = new StackPanel { Orientation = Orientation.Horizontal };
            var print = new Button { Content = "معاينة ثم طباعة", Padding = new Thickness(18, 9, 18, 9), Margin = new Thickness(3), Background = Brush("#0F172A"), Foreground = Brushes.White, FontWeight = FontWeights.Bold };
            print.Click += Print_Click;
            rightActions.Children.Add(print);
            if (_exportPdf != null)
            {
                var save = new Button { Content = "حفظ PDF", Padding = new Thickness(18, 9, 18, 9), Margin = new Thickness(3), Background = Brush("#1D4ED8"), Foreground = Brushes.White, FontWeight = FontWeights.Bold };
                save.Click += SavePdf_Click;
                rightActions.Children.Add(save);
            }
            DockPanel.SetDock(rightActions, Dock.Right);
            actions.Children.Add(rightActions);
            var close = new Button { Content = "إغلاق المعاينة", Padding = new Thickness(16, 9, 16, 9), Margin = new Thickness(3), Background = Brush("#E2E8F0"), Foreground = Brush("#0F172A") };
            close.Click += (sender, args) => Close();
            DockPanel.SetDock(close, Dock.Left);
            actions.Children.Add(close);
            Grid.SetRow(actions, 1);
            root.Children.Add(actions);

            // Scroll mode renders the A4 document at a readable native size and allows
            // continuous vertical reading. Keep FlowDocumentReader so Find and the
            // existing print/zoom toolbar remain available to the user.
            var viewer = new FlowDocumentReader
            {
                Document = _document,
                ViewingMode = FlowDocumentReaderViewingMode.Scroll,
                Zoom = 110,
                MinZoom = 70,
                MaxZoom = 200,
                ZoomIncrement = 10,
                IsFindEnabled = true,
                IsPrintEnabled = false,
                IsPageViewEnabled = true,
                IsScrollViewEnabled = true,
                IsTwoPageViewEnabled = true,
                Background = Brushes.White,
                BorderBrush = Brush("#CBD5E1"),
                BorderThickness = new Thickness(1)
            };
            Grid.SetRow(viewer, 2);
            root.Children.Add(viewer);
            Content = root;
        }

        public static void ShowPreview(Window owner, string title, string subtitle, string summary,
            IList<string> headers, IList<IList<string>> rows, string defaultFileName, Action<string> exportPdf, JObject storeSettings = null)
        {
            var window = new PdfDocumentPreviewWindow(title, subtitle, summary, headers, rows, defaultFileName, exportPdf, storeSettings);
            // WPF يرفض إسناد Owner لنافذة لم تُعرض بعد (كصفحة كشف الحساب المدمجة)،
            // وهذا كان سبب خطأ تصدير PDF من شاشة الحسابات. نجرب المالك ثم الشاشة الرئيسية بهدوء.
            var candidates = new List<Window>();
            if (owner != null) candidates.Add(owner);
            if (Application.Current != null && Application.Current.MainWindow != null) candidates.Add(Application.Current.MainWindow);
            candidates.AddRange(Application.Current == null ? new List<Window>() : Application.Current.Windows.OfType<Window>());
            foreach (var candidate in candidates)
            {
                if (candidate == null || ReferenceEquals(candidate, window)) continue;
                if (!candidate.IsLoaded && !candidate.IsVisible) continue;
                try { window.Owner = candidate; break; } catch (InvalidOperationException ownerError) { System.Diagnostics.Trace.TraceInformation("PDF preview opened without an owner window: " + ownerError.Message); }
            }
            window.ShowDialog();
        }

        private FlowDocument BuildDocument(string title, string subtitle, string summary, IList<string> headers, IList<IList<string>> rows, JObject storeSettings)
        {
            const int rowsPerPage = 24;
            const double contentWidth = 737.70;
            var document = new FlowDocument
            {
                FlowDirection = FlowDirection.RightToLeft,
                FontFamily = new FontFamily("Tahoma"),
                FontSize = 10.5,
                PageWidth = 793.70,
                PageHeight = 1122.52,
                PagePadding = new Thickness(26.67, 24, 26.67, 36),
                ColumnWidth = contentWidth,
                IsColumnWidthFlexible = false,
                Background = Brushes.White
            };

            var safeTitle = String.IsNullOrWhiteSpace(title) ? "التقرير" : title.Trim();
            var safeSubtitle = String.IsNullOrWhiteSpace(subtitle) ? "كل الفترات" : subtitle.Trim();
            var isAccountStatement = safeTitle.StartsWith("كشف حساب:", StringComparison.Ordinal);
            var safeHeaders = headers == null || headers.Count == 0 ? new List<string> { "البيان" } : headers.Select(x => x ?? String.Empty).ToList();
            var safeRows = rows == null ? new List<IList<string>>() : rows.Where(x => x != null)
                .Select(x => (IList<string>)x.Select(v => v ?? String.Empty).ToList()).ToList();
            if (safeRows.Count > 12000) throw new InvalidOperationException("عدد صفوف المعاينة يتجاوز الحد الآمن على Windows 32-bit (12,000 صف).");
            var chunks = new List<IList<IList<string>>>();
            if (safeRows.Count == 0) chunks.Add(new List<IList<string>>());
            else
            {
                for (var start = 0; start < safeRows.Count; start += rowsPerPage)
                    chunks.Add(safeRows.Skip(start).Take(rowsPerPage).ToList());
            }

            var storeName = First(storeSettings, "name", "storeName");
            if (String.IsNullOrWhiteSpace(storeName)) storeName = "مكتبة واتصالات الراشدي";
            var storeAddress = First(storeSettings, "address");
            var storePhone = First(storeSettings, "phone");
            // Reuse the exporter's exact logo fallback chain so the preview never
            // shows a blank/text-only logo when the bundled store logo is available.
            var logo = Rashidi.Accountant.Windows.Services.PdfExportService.ResolveLogoForPreview(storeSettings);
            var footerNote = First(storeSettings, "invoiceFooterNote");
            var finalSummary = String.IsNullOrWhiteSpace(footerNote)
                ? (summary ?? String.Empty)
                : ((summary ?? String.Empty).Trim() + (String.IsNullOrWhiteSpace(summary) ? String.Empty : "    •    ") + "ملاحظة: " + footerNote);
            if (String.IsNullOrWhiteSpace(finalSummary)) finalSummary = "اكتمل عرض جميع السجلات.";
            var showSignatures = ReadStoreBool(storeSettings, "showPdfSignatures", true);
            var generatedAt = Rashidi.Accountant.Windows.Services.PdfExportService.ResolveReportDate(DateTime.Now, safeHeaders, safeRows);

            // Match Android's 24-row A4 chunks and decide before rendering whether the
            // summary/signature block needs a dedicated final page.
            var lastChunkRows = chunks[chunks.Count - 1].Count;
            var tableBottom = 165.33 + 30.67 + (lastChunkRows == 0 ? 42.0 : lastChunkRows * 29.33);
            var summaryTop = tableBottom + 16.0;
            var summaryHeight = MeasureSummaryHeight(finalSummary, contentWidth);
            var summaryNeedsOwnPage = summaryTop + summaryHeight + (showSignatures ? 57.0 : 0.0) > 1072.0;
            var pageCount = chunks.Count + (summaryNeedsOwnPage ? 1 : 0);
            if (pageCount > 500) throw new InvalidOperationException("عدد صفحات معاينة PDF يتجاوز الحد الآمن على Windows 32-bit (500 صفحة). قلّل نطاق التقرير.");

            for (var pageIndex = 0; pageIndex < chunks.Count; pageIndex++)
            {
                if (pageIndex > 0) AddPageBreak(document);
                document.Blocks.Add(new BlockUIContainer(CreateLetterhead(safeTitle, safeSubtitle,
                    storeName, storeAddress, storePhone, logo, safeRows.Count, pageIndex + 1, pageCount, generatedAt))
                { Margin = new Thickness(0) });
                document.Blocks.Add(CreatePreviewTable(safeHeaders, chunks[pageIndex], contentWidth));

                if (pageIndex < chunks.Count - 1 || (isAccountStatement && summaryNeedsOwnPage))
                {
                    var continuation = "— يتبع في الصفحة رقم " + (pageIndex + 2).ToString() + " من " + pageCount.ToString() + " —";
                    var pageNote = isAccountStatement ? continuation : continuation + "    •    عدد السجلات: " + safeRows.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
                    document.Blocks.Add(CreatePageFooter(pageNote));
                }
                else if (!summaryNeedsOwnPage)
                {
                    AddSummaryAndSignatures(document, finalSummary, showSignatures, contentWidth, isAccountStatement);
                    if (!isAccountStatement)
                        document.Blocks.Add(CreatePageFooter("صفحة " + (pageIndex + 1).ToString() + " من " + pageCount.ToString() + "    •    تاريخ المعاينة: " + generatedAt.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)));
                }
            }

            if (summaryNeedsOwnPage)
            {
                AddPageBreak(document);
                document.Blocks.Add(new BlockUIContainer(CreateLetterhead(safeTitle, safeSubtitle,
                    storeName, storeAddress, storePhone, logo, safeRows.Count, pageCount, pageCount, generatedAt))
                { Margin = new Thickness(0) });
                AddSummaryAndSignatures(document, finalSummary, showSignatures, contentWidth, isAccountStatement);
                if (!isAccountStatement)
                    document.Blocks.Add(CreatePageFooter("صفحة " + pageCount.ToString() + " من " + pageCount.ToString() + "    •    تاريخ المعاينة: " + generatedAt.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)));
            }
            return document;
        }

        private static void AddPageBreak(FlowDocument document)
        {
            var pageBreak = new Paragraph(new Run(" "))
            {
                BreakPageBefore = true,
                FontSize = 1,
                LineHeight = 1,
                Margin = new Thickness(0),
                Padding = new Thickness(0)
            };
            document.Blocks.Add(pageBreak);
        }

        private static Border CreateLetterhead(string title, string subtitle, string storeName,
            string storeAddress, string storePhone, BitmapSource logo, int totalRows, int pageNumber, int pageCount, DateTime generatedAt)
        {
            var letterheadGrid = new Grid
            {
                Width = 737.70,
                Height = 129.33,
                FlowDirection = FlowDirection.LeftToRight,
                Background = Brushes.White
            };
            letterheadGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            letterheadGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(138.67) });
            letterheadGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var reportStack = new StackPanel { Margin = new Thickness(8, 8, 6, 8), FlowDirection = FlowDirection.RightToLeft };
            reportStack.Children.Add(new TextBlock { Text = title, FontSize = 12.3, FontWeight = FontWeights.Bold, Foreground = Brush("#111827"), TextWrapping = TextWrapping.Wrap, MaxHeight = 28 });
            reportStack.Children.Add(new Border { Height = 1.3, Background = Brushes.Black, Margin = new Thickness(0, 2, 0, 1) });
            reportStack.Children.Add(new TextBlock { Text = subtitle, FontSize = 9.2, Foreground = Brush("#334155"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), MaxHeight = 38 });
            var dateLabel = (title ?? String.Empty).StartsWith("كشف حساب:", StringComparison.Ordinal) ? "التاريخ: " : "تاريخ الإصدار: ";
            reportStack.Children.Add(new TextBlock { Text = dateLabel + generatedAt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), FontSize = 8.7, Foreground = Brush("#475569"), Margin = new Thickness(0, 3, 0, 0) });
            reportStack.Children.Add(new TextBlock { Text = "عدد البنود: " + totalRows.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + "    •    صفحة " + pageNumber.ToString() + " من " + pageCount.ToString(), FontSize = 8.4, FontWeight = FontWeights.Bold, Foreground = Brush("#334155"), TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(reportStack, 0);
            letterheadGrid.Children.Add(reportStack);

            var logoHost = new Grid { FlowDirection = FlowDirection.LeftToRight, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            if (logo != null)
                logoHost.Children.Add(new Image { Source = logo, Width = 125.33, Height = 125.33, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            else
                logoHost.Children.Add(new TextBlock { Text = "الراشدي", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = Brush("#9C6F06"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(logoHost, 1);
            letterheadGrid.Children.Add(logoHost);

            var storeStack = new StackPanel { Margin = new Thickness(6, 8, 8, 8), FlowDirection = FlowDirection.RightToLeft };
            storeStack.Children.Add(new TextBlock { Text = storeName, FontSize = 12, FontWeight = FontWeights.Bold, Foreground = Brush("#111827"), TextWrapping = TextWrapping.Wrap, MaxHeight = 28 });
            storeStack.Children.Add(new Border { Height = 1.3, Background = Brushes.Black, Margin = new Thickness(0, 2, 0, 1) });
            storeStack.Children.Add(new TextBlock { Text = "العنوان: " + (String.IsNullOrWhiteSpace(storeAddress) ? "—" : storeAddress), FontSize = 9.1, Foreground = Brush("#334155"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0), MaxHeight = 37 });
            storeStack.Children.Add(new TextBlock { Text = "الهاتف: " + (String.IsNullOrWhiteSpace(storePhone) ? "—" : storePhone), FontSize = 9.1, Foreground = Brush("#334155"), Margin = new Thickness(0, 3, 0, 0) });
            Grid.SetColumn(storeStack, 2);
            letterheadGrid.Children.Add(storeStack);

            return new Border
            {
                Width = 737.70,
                Height = 129.33,
                BorderBrush = Brushes.Black,
                BorderThickness = new Thickness(1.1),
                Background = Brushes.White,
                Child = letterheadGrid,
                Margin = new Thickness(0, 0, 0, 8)
            };
        }

        private static Table CreatePreviewTable(IList<string> headers, IList<IList<string>> rows, double contentWidth)
        {
            var weights = headers.Select((header, index) => ColumnWeight(header, index, headers.Count)).ToList();
            var totalWeight = Math.Max(1.0, weights.Sum());
            var table = new Table
            {
                CellSpacing = 0,
                BorderBrush = Brush("#000000"),
                BorderThickness = new Thickness(1.6),
                FlowDirection = FlowDirection.RightToLeft
            };
            for (var i = 0; i < headers.Count; i++)
                table.Columns.Add(new TableColumn { Width = new GridLength(contentWidth * weights[i] / totalWeight) });
            var headerGroup = new TableRowGroup();
            headerGroup.Rows.Add(CreateRow(headers, headers, true, 0, headers.Count));
            table.RowGroups.Add(headerGroup);
            var bodyGroup = new TableRowGroup();
            if (rows == null || rows.Count == 0)
                bodyGroup.Rows.Add(CreateEmptyRow(headers.Count));
            else
                for (var i = 0; i < rows.Count; i++) bodyGroup.Rows.Add(CreateRow(rows[i], headers, false, i, headers.Count));
            table.RowGroups.Add(bodyGroup);
            return table;
        }

        private static TableRow CreateEmptyRow(int columnCount)
        {
            var row = new TableRow { Background = Brushes.White, FontWeight = FontWeights.Bold };
            var paragraph = new Paragraph(new Run("لا توجد بيانات مسجلة في هذه الفترة"))
            {
                Margin = new Thickness(0), FontSize = 10.5, LineHeight = 14,
                FontWeight = FontWeights.Bold, TextAlignment = TextAlignment.Center,
                Foreground = Brush("#475569")
            };
            row.Cells.Add(new TableCell(paragraph)
            {
                ColumnSpan = Math.Max(1, columnCount),
                Padding = new Thickness(5),
                BorderBrush = Brushes.Black,
                BorderThickness = new Thickness(0.9),
                Background = Brushes.White
            });
            return row;
        }

        private static void AddSummaryAndSignatures(FlowDocument document, string summary, bool showSignatures,
            double contentWidth, bool isAccountStatement)
        {
            var summaryCard = new Border
            {
                Width = contentWidth,
                BorderBrush = Brushes.Black,
                BorderThickness = new Thickness(1.1),
                Background = Brush("#FEF3C7"),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 12, 0, 8),
                Child = new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brush("#111827"), TextAlignment = TextAlignment.Right, FlowDirection = FlowDirection.RightToLeft }
            };
            document.Blocks.Add(new BlockUIContainer(summaryCard) { Margin = new Thickness(0) });
            if (!showSignatures) return;

            var signatureGrid = new Grid { Width = contentWidth, Margin = new Thickness(0, 12, 0, 8), FlowDirection = FlowDirection.RightToLeft };
            var signatureLabels = isAccountStatement
                ? new[] { "توقيع المحاسب / الإدارة: ............................", "الختم والاعتماد: ............................" }
                : new[] { "المحاسب", "المستلم", "الاعتماد" };
            for (var i = 0; i < signatureLabels.Length; i++)
                signatureGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < signatureLabels.Length; i++)
            {
                var signatureStack = new StackPanel { Margin = new Thickness(8, 0, 8, 0) };
                if (isAccountStatement)
                {
                    signatureStack.Children.Add(new TextBlock { Text = signatureLabels[i], FontSize = 9.0,
                        FontWeight = FontWeights.Normal, Foreground = Brush("#111827"),
                        TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 3, 0, 0) });
                }
                else
                {
                    signatureStack.Children.Add(new Border { BorderBrush = Brush("#0F172A"), BorderThickness = new Thickness(0, 0, 0, 0.8), Height = 24 });
                    signatureStack.Children.Add(new TextBlock { Text = signatureLabels[i], FontSize = 8.5, FontWeight = FontWeights.Bold, Foreground = Brush("#334155"), TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 3, 0, 0) });
                }
                Grid.SetColumn(signatureStack, i);
                signatureGrid.Children.Add(signatureStack);
            }
            document.Blocks.Add(new BlockUIContainer(signatureGrid) { Margin = new Thickness(0) });
        }

        private static Block CreatePageFooter(string text)
        {
            return new BlockUIContainer(new Border
            {
                Width = 737.70,
                BorderBrush = Brush("#000000"),
                BorderThickness = new Thickness(0, 0.9, 0, 0),
                Padding = new Thickness(2, 4, 2, 2),
                Margin = new Thickness(0, 8, 0, 0),
                Child = new TextBlock { Text = text ?? String.Empty, FontSize = 8, Foreground = Brush("#64748B"), TextAlignment = TextAlignment.Center, FlowDirection = FlowDirection.RightToLeft }
            }) { Margin = new Thickness(0) };
        }

        private static double MeasureSummaryHeight(string summary, double width)
        {
            var formatted = new FormattedText(summary ?? String.Empty,
                System.Globalization.CultureInfo.GetCultureInfo("ar-YE"), FlowDirection.RightToLeft,
                new Typeface(new FontFamily("Tahoma"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                10, Brushes.Black);
            formatted.MaxTextWidth = Math.Max(100, width - 24);
            formatted.MaxTextHeight = 900;
            return Math.Max(64, formatted.Height + 24);
        }

        /// <summary>لوحة بيانات داخل الترويسة بإطار ذهبي خفيف.</summary>
        private static TableCell InfoCell(string label, string[] lines)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = label, FontSize = 8.6, FontWeight = FontWeights.Bold, Foreground = Brush("#9C6F06"), Margin = new Thickness(0, 0, 0, 2) });
            for (var index = 0; index < lines.Length; index++)
            {
                if (String.IsNullOrWhiteSpace(lines[index])) continue;
                stack.Children.Add(new TextBlock
                {
                    Text = lines[index], FontSize = index == 0 ? 9.6 : 8.8, TextWrapping = TextWrapping.Wrap,
                    FontWeight = index == 0 ? FontWeights.Bold : FontWeights.Normal,
                    Foreground = Brushes.Black, FlowDirection = FlowDirection.RightToLeft, TextAlignment = TextAlignment.Right
                });
            }
            var paragraph = new Paragraph { Margin = new Thickness(0), TextAlignment = TextAlignment.Right };
            paragraph.Inlines.Add(new InlineUIContainer(stack) { BaselineAlignment = BaselineAlignment.Center });
            return new TableCell(paragraph)
            {
                Padding = new Thickness(7), BorderBrush = Brush("#D6A22A"), BorderThickness = new Thickness(0.9),
                Background = Brush("#FCF9F3")
            };
        }

        private static bool ReadStoreBool(JObject store, string key, bool fallback)
        {
            if (store == null || store[key] == null || store[key].Type == JTokenType.Null) return fallback;
            bool value;
            return Boolean.TryParse(store[key].ToString(), out value) ? value : fallback;
        }

        private static string First(JObject store, params string[] keys)
        {
            if (store == null) return String.Empty;
            foreach (var key in keys)
            {
                if (store[key] == null || store[key].Type == JTokenType.Null) continue;
                var value = store[key].ToString().Trim();
                if (value.Length > 0 && value != "—") return value;
            }
            return String.Empty;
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
                    var decoder = BitmapDecoder.Create(probe, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    if (decoder.Frames.Count == 0 || decoder.Frames[0].PixelWidth < 1 || decoder.Frames[0].PixelHeight < 1 ||
                        decoder.Frames[0].PixelWidth > 5000 || decoder.Frames[0].PixelHeight > 5000 ||
                        (long)decoder.Frames[0].PixelWidth * decoder.Frames[0].PixelHeight > 16000000L) return null;
                }
                var image = new BitmapImage();
                using (var stream = new MemoryStream(bytes))
                {
                    image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream;
                    image.DecodePixelWidth = 240; image.EndInit(); image.Freeze();
                }
                return image;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("PDF preview logo decode warning: " + ex.GetType().Name + ": " + ex.Message);
                return null;
            }
        }

        private static TableRow CreateRow(IList<string> values, IList<string> headers, bool header, int index, int columnCount)
        {
            var isTotal = !header && values != null && values.Any(value => value != null && value.Contains("إجمالي"));
            var isFinal = !header && values != null && values.Any(value => value != null &&
                (value.Contains("صافي رأس المال") || value.Contains("صافي الربح الشامل") || value.Contains("صافي المركز المالي")));
            var background = header ? Brush("#FDE68A") : isFinal ? Brush("#FEF3C7") : isTotal ? Brush("#F3F4F6") : (index % 2 == 0 ? Brushes.White : Brush("#F8FAFC"));
            var row = new TableRow
            {
                Background = background,
                FontWeight = header || isTotal || isFinal ? FontWeights.Bold : FontWeights.Normal
            };
            var count = Math.Max(1, columnCount);
            var fontSize = header ? (count >= 13 ? 10.6 : count >= 9 ? 11.4 : 12.5) : (count >= 13 ? 10.2 : count >= 9 ? 11.1 : 12.0);
            // Match the PDF renderer's fixed Android-style page grid: 30.67 DIP header
            // and 29.33 DIP body rows. Long cell values may wrap to two lines but may
            // never enlarge a row and silently push a record to an unheaded extra page.
            var textHeight = header ? 27.0 : 26.2;
            for (var i = 0; i < columnCount; i++)
            {
                var text = values != null && i < values.Count ? values[i] ?? String.Empty : String.Empty;
                var alignment = header ? TextAlignment.Center : CellAlignment(headers != null && i < headers.Count ? headers[i] : String.Empty, text);
                var textBlock = new TextBlock
                {
                    Text = text,
                    FontFamily = new System.Windows.Media.FontFamily("Tahoma"),
                    FontSize = fontSize,
                    LineHeight = fontSize + 1.1,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    FontWeight = header || isTotal || isFinal ? FontWeights.Bold : FontWeights.Normal,
                    TextAlignment = alignment,
                    FlowDirection = FlowDirection.RightToLeft,
                    Foreground = Brushes.Black,
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Height = textHeight,
                    MaxHeight = textHeight,
                    VerticalAlignment = VerticalAlignment.Center,
                    ClipToBounds = true,
                    Margin = new Thickness(0)
                };
                var paragraph = new BlockUIContainer(textBlock) { Margin = new Thickness(0) };
                row.Cells.Add(new TableCell(paragraph)
                {
                    Padding = new Thickness(1.6, 0.35, 1.6, 0.35),
                    BorderBrush = Brushes.Black,
                    BorderThickness = new Thickness(1.25),
                    Background = background
                });
            }
            return row;
        }

        private static double ColumnWeight(string rawHeader, int index, int count)
        {
            var header = (rawHeader ?? String.Empty).Trim();
            if (header == "م" || header == "#" || header == "رقم تسلسلي") return 0.58;
            if (new[] { "البيان", "التفاصيل", "الوصف", "الصنف", "الحساب", "الاسم", "الطرف", "البند", "العميل", "المورد", "الملاحظات", "المنتج" }.Any(token => header.Contains(token))) return 2.35;
            if (new[] { "التاريخ", "الوقت", "المرجع", "الرقم", "الكمية", "الهاتف" }.Any(token => header.Contains(token))) return 1.05;
            if (count <= 3 && index == 0) return 2.0;
            return 1.30;
        }

        private static TextAlignment CellAlignment(string header, string value)
        {
            var h = (header ?? String.Empty).Trim();
            if (h == "م" || h == "#" || new[] { "التاريخ", "الوقت", "الكمية", "السعر", "الإجمالي", "التكلفة", "الرصيد", "له", "لـه", "عليه", "عليـه", "القيمة", "العدد", "الهاتف", "الحالة" }.Any(token => h.Contains(token)))
                return TextAlignment.Center;
            var text = (value ?? String.Empty).Trim();
            if (text == "-" || text == "★" || text == "=" || (text.Length > 0 && text.All(ch => Char.IsDigit(ch) || ".,-+/() %:".IndexOf(ch) >= 0)))
                return TextAlignment.Center;
            return TextAlignment.Right;
        }

        private async void SavePdf_Click(object sender, RoutedEventArgs e)
        {
            if (_exportPdf == null) return;
            var dialog = new SaveFileDialog
            {
                Title = "حفظ المستند بعد المعاينة بصيغة PDF",
                Filter = "ملف PDF (*.pdf)|*.pdf",
                DefaultExt = ".pdf",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = _defaultFileName,
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            if (dialog.ShowDialog(this) != true) return;
            var saveButton = sender as Button;
            if (saveButton != null) saveButton.IsEnabled = false;
            try
            {
                await RunPdfExportOnStaThreadAsync(() => _exportPdf(dialog.FileName));
                VerifyPdf(dialog.FileName);
                if (!IsLoaded) return;
                var info = new FileInfo(dialog.FileName);
                MessageBox.Show("تم حفظ PDF نصّي قابل للبحث والنسخ بعد المعاينة بنجاح.\nالحجم: " + (info.Length / 1024d).ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " كيلوبايت",
                    "حفظ PDF", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر حفظ PDF", ex, "تعذر حفظ PDF. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى.");
            }
            finally { if (saveButton != null) saveButton.IsEnabled = true; }
        }

        private static Task RunPdfExportOnStaThreadAsync(Action export)
        {
            var completion = new TaskCompletionSource<bool>();
            var worker = new Thread(delegate()
            {
                try { export(); completion.TrySetResult(true); }
                catch (Exception ex) { completion.TrySetException(ex); }
            });
            worker.IsBackground = true;
            worker.Name = "Rashidi PDF Export";
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            return completion.Task;
        }

        private void Print_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dialog = new PrintDialog();
                if (dialog.ShowDialog() != true) return;
                // Reuse the exact paginator already prepared for preview. Serializing an entire
                // FlowDocument duplicates the full document into a large XAML string and then a
                // second object graph (LOH pressure on x86), and can drop stream-backed images.
                // Do not change PageSize here: that would mutate the reviewed preview document.
                IDocumentPaginatorSource source = _document;
                var paginator = source.DocumentPaginator;
                dialog.PrintDocument(paginator, Title);
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذرت الطباعة من المعاينة", ex, "تعذرت الطباعة من المعاينة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى.");
            }
        }

        private static void VerifyPdf(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 1024) throw new InvalidDataException("ملف PDF غير موجود أو غير مكتمل.");
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var signature = new byte[8];
                if (stream.Read(signature, 0, signature.Length) != signature.Length || System.Text.Encoding.ASCII.GetString(signature) != "%PDF-1.5")
                    throw new InvalidDataException("توقيع ملف PDF غير صحيح.");

                var hasUnicodeReference = false;
                var hasUnicodeMappings = false;
                var hasType3Text = false;
                var hasA4Pages = false;
                var hasPageTree = false;
                var hasStartXref = false;
                var hasEof = false;
                var hasPageObject = false;
                var buffer = new byte[8192];
                var carry = String.Empty;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    var current = carry + System.Text.Encoding.ASCII.GetString(buffer, 0, read);
                    if (!hasUnicodeReference && current.IndexOf("/ToUnicode", StringComparison.Ordinal) >= 0) hasUnicodeReference = true;
                    if (!hasUnicodeMappings && current.IndexOf("beginbfchar", StringComparison.Ordinal) >= 0) hasUnicodeMappings = true;
                    if (!hasType3Text && current.IndexOf("/Subtype /Type3", StringComparison.Ordinal) >= 0) hasType3Text = true;
                    if (!hasA4Pages && current.IndexOf("/MediaBox [0 0 595 842]", StringComparison.Ordinal) >= 0) hasA4Pages = true;
                    if (!hasPageTree && current.IndexOf("/Type /Pages", StringComparison.Ordinal) >= 0) hasPageTree = true;
                    if (!hasPageObject && current.IndexOf("/Type /Page /Parent", StringComparison.Ordinal) >= 0) hasPageObject = true;
                    if (!hasStartXref && current.IndexOf("startxref", StringComparison.Ordinal) >= 0) hasStartXref = true;
                    if (!hasEof && current.IndexOf("%%EOF", StringComparison.Ordinal) >= 0) hasEof = true;
                    carry = current.Length > 256 ? current.Substring(current.Length - 256) : current;
                }
                if (!hasUnicodeReference || !hasUnicodeMappings || !hasType3Text)
                    throw new InvalidDataException("ملف PDF لا يحتوي على طبقة النص القابلة للبحث أو خريطة Unicode.");
                if (!hasA4Pages)
                    throw new InvalidDataException("مقاس صفحات PDF ليس A4 بالطول المتوقع.");
                if (!hasPageTree || !hasPageObject || !hasStartXref || !hasEof)
                    throw new InvalidDataException("بنية PDF غير مكتملة: شجرة الصفحات أو جدول المراجع أو نهاية الملف مفقودة.");
            }
        }

        private static string SafeFileName(string value)
        {
            var text = Path.GetFileName((value ?? "تقرير.pdf").Trim());
            var invalid = Path.GetInvalidFileNameChars();
            text = new string(text.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim(' ', '.');
            if (String.IsNullOrWhiteSpace(text) || text == "." || text == "..") text = "تقرير";
            var baseName = Path.GetFileNameWithoutExtension(text);
            if (new[] { "CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","LPT1","LPT2","LPT3","LPT4" }
                .Contains(baseName.ToUpperInvariant())) text = "_" + text;
            return text.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? text : text + ".pdf";
        }

        private static SolidColorBrush Brush(string color)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }
    }
}
