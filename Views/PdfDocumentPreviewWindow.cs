using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;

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
        private readonly string _storeName;
        private readonly string _storeAddress;
        private readonly string _storePhone;
        private readonly string _logoDataUrl;

        public PdfDocumentPreviewWindow(string title, string subtitle, string summary,
            IList<string> headers, IList<IList<string>> rows, string defaultFileName, Action<string> exportPdf,
            string storeName = null, string storeAddress = null, string storePhone = null, string logoDataUrl = null)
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
            _storeName = String.IsNullOrWhiteSpace(storeName) ? "محاسب الراشدي" : storeName;
            _storeAddress = storeAddress ?? String.Empty;
            _storePhone = storePhone ?? String.Empty;
            _logoDataUrl = logoDataUrl ?? String.Empty;
            _document = BuildDocument(title, subtitle, summary, headers, rows, _storeName, _storeAddress, _storePhone, _logoDataUrl);

            var root = new Grid { Margin = new Thickness(14) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var heading = new Border { Background = Brushes.White, BorderBrush = Brush("#E8D8B8"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(10), Margin = new Thickness(0, 0, 0, 8) };
            var headingStack = new StackPanel();
            headingStack.Children.Add(new TextBlock { Text = title ?? "تقرير", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = Brush("#1E293B") });
            headingStack.Children.Add(new TextBlock { Text = subtitle ?? String.Empty, FontSize = 10.5, Foreground = Brush("#64748B"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
            headingStack.Children.Add(new TextBlock { Text = summary ?? String.Empty, FontSize = 10.5, Foreground = Brush("#8A6206"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
            heading.Child = headingStack;
            Grid.SetRow(heading, 0);
            root.Children.Add(heading);

            var actions = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
            var rightActions = new StackPanel { Orientation = Orientation.Horizontal };
            var print = new Button { Content = " معاينة ثم طباعة", Padding = new Thickness(18, 9, 18, 9), Margin = new Thickness(3), Background = Brush("#0F172A"), Foreground = Brushes.White, FontWeight = FontWeights.Bold };
            print.Click += Print_Click;
            rightActions.Children.Add(print);
            if (_exportPdf != null)
            {
                var save = new Button { Content = " حفظ PDF", Padding = new Thickness(18, 9, 18, 9), Margin = new Thickness(3), Background = Brush("#1D4ED8"), Foreground = Brushes.White, FontWeight = FontWeights.Bold };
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

            var viewer = new FlowDocumentReader
            {
                Document = _document,
                ViewingMode = FlowDocumentReaderViewingMode.Page,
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
            IList<string> headers, IList<IList<string>> rows, string defaultFileName, Action<string> exportPdf,
            string storeName = null, string storeAddress = null, string storePhone = null, string logoDataUrl = null)
        {
            var window = new PdfDocumentPreviewWindow(title, subtitle, summary, headers, rows, defaultFileName, exportPdf,
                storeName, storeAddress, storePhone, logoDataUrl);
            if (owner != null) window.Owner = owner;
            window.ShowDialog();
        }

        private FlowDocument BuildDocument(string title, string subtitle, string summary, IList<string> headers, IList<IList<string>> rows,
            string storeName, string storeAddress, string storePhone, string logoDataUrl)
        {
            var document = new FlowDocument
            {
                FlowDirection = FlowDirection.RightToLeft,
                FontFamily = new FontFamily("Tahoma"),
                FontSize = 11,
                PageWidth = 793.70,
                PageHeight = 1122.52,
                PagePadding = new Thickness(28, 30, 28, 36),
                ColumnWidth = 737.70,
                IsColumnWidthFlexible = false,
                Background = Brushes.White
            };

            var headerGrid = new Grid { Width = 737.70, Height = 118, FlowDirection = FlowDirection.RightToLeft, Margin = new Thickness(0) };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var storePanel = new StackPanel { Margin = new Thickness(8, 8, 8, 4), VerticalAlignment = VerticalAlignment.Center };
            storePanel.Children.Add(new TextBlock { Text = storeName ?? "محاسب الراشدي", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Brush("#1E293B"), TextAlignment = TextAlignment.Right });
            storePanel.Children.Add(new TextBlock { Text = storeAddress ?? String.Empty, FontSize = 9, Foreground = Brush("#64748B"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            storePanel.Children.Add(new TextBlock { Text = String.IsNullOrWhiteSpace(storePhone) ? String.Empty : "الهاتف: " + storePhone, FontSize = 9, Foreground = Brush("#64748B"), Margin = new Thickness(0, 2, 0, 0) });
            storePanel.Children.Add(new TextBlock { Text = "صفحة 1 — معاينة", FontSize = 9, FontWeight = FontWeights.Bold, Foreground = Brush("#A57916"), Margin = new Thickness(0, 5, 0, 0) });
            Grid.SetColumn(storePanel, 0);
            headerGrid.Children.Add(storePanel);

            var logoEllipse = new Ellipse { Width = 72, Height = 72, Stroke = Brush("#B4851E"), StrokeThickness = 1.8, Fill = Brush("#FAF7EF"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var previewLogo = DecodeLogo(logoDataUrl);
            if (previewLogo != null) logoEllipse.Fill = new ImageBrush(previewLogo) { Stretch = Stretch.UniformToFill };
            Grid.SetColumn(logoEllipse, 1);
            headerGrid.Children.Add(logoEllipse);

            var reportPanel = new StackPanel { Margin = new Thickness(8, 8, 8, 4), VerticalAlignment = VerticalAlignment.Center };
            reportPanel.Children.Add(new TextBlock { Text = title ?? "تقرير", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Brush("#1E293B"), TextWrapping = TextWrapping.Wrap });
            reportPanel.Children.Add(new TextBlock { Text = subtitle ?? String.Empty, FontSize = 9, Foreground = Brush("#64748B"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            reportPanel.Children.Add(new TextBlock { Text = "التاريخ: " + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), FontSize = 9, Foreground = Brush("#1E293B"), Margin = new Thickness(0, 4, 0, 0) });
            reportPanel.Children.Add(new TextBlock { Text = "عدد البنود: " + (rows == null ? 0 : rows.Count).ToString("N0", CultureInfo.InvariantCulture), FontSize = 9, FontWeight = FontWeights.Bold, Foreground = Brush("#A57916"), Margin = new Thickness(0, 2, 0, 0) });
            Grid.SetColumn(reportPanel, 2);
            headerGrid.Children.Add(reportPanel);
            var headerBorder = new Border { Background = Brushes.White, BorderBrush = Brush("#E8D8B8"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 5), Child = headerGrid };
            document.Blocks.Add(new BlockUIContainer(headerBorder) { Margin = new Thickness(0, 0, 0, 8) });

            var safeHeaders = headers == null || headers.Count == 0 ? new List<string> { "البيان" } : headers.Select(NormalizeDigits).ToList();
            var safeRows = rows == null ? new List<IList<string>>() : rows.Where(x => x != null).Select(x => (IList<string>)x.Select(NormalizeDigits).ToList()).ToList();
            EnsureSerialColumn(safeHeaders, safeRows);
            var contentWidth = 737.70;
            var weights = safeHeaders.Select((header, index) => ColumnWeight(header, index, safeHeaders.Count)).ToList();
            var totalWeight = Math.Max(1.0, weights.Sum());
            var table = new Table
            {
                CellSpacing = 0,
                BorderBrush = Brush("#000000"),
                BorderThickness = new Thickness(1.5),
                FlowDirection = FlowDirection.RightToLeft
            };
            for (var i = 0; i < safeHeaders.Count; i++)
                table.Columns.Add(new TableColumn { Width = new GridLength(contentWidth * weights[i] / totalWeight) });
            var headerGroup = new TableRowGroup();
            headerGroup.Rows.Add(CreateRow(safeHeaders, safeHeaders, true, 0, safeHeaders.Count));
            table.RowGroups.Add(headerGroup);
            var bodyGroup = new TableRowGroup();
            for (var i = 0; i < safeRows.Count; i++) bodyGroup.Rows.Add(CreateRow(safeRows[i], safeHeaders, false, i, safeHeaders.Count));
            if (safeRows.Count == 0) bodyGroup.Rows.Add(CreateRow(new[] { "لا توجد سجلات مطابقة" }, safeHeaders, false, 0, safeHeaders.Count));
            table.RowGroups.Add(bodyGroup);
            document.Blocks.Add(table);

            var summaryText = String.IsNullOrWhiteSpace(summary) ? "اكتمل عرض جميع السجلات." : NormalizeDigits(summary);
            var summaryPanel = new Border { Background = Brush("#FEF3C7"), BorderBrush = Brush("#D6B35A"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(9), Margin = new Thickness(0, 10, 0, 7) };
            summaryPanel.Child = new TextBlock { Text = summaryText, FontSize = 9.5, FontWeight = FontWeights.Bold, Foreground = Brush("#1F2937"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right };
            document.Blocks.Add(new BlockUIContainer(summaryPanel));

            var signatures = new Grid { Width = 737.70, Height = 55, FlowDirection = FlowDirection.RightToLeft };
            signatures.ColumnDefinitions.Add(new ColumnDefinition());
            signatures.ColumnDefinitions.Add(new ColumnDefinition());
            var managementSignature = SignaturePreviewBlock("توقيع المحاسب / الإدارة");
            var stampSignature = SignaturePreviewBlock("الختم والاعتماد");
            Grid.SetColumn(managementSignature, 0); Grid.SetColumn(stampSignature, 1);
            signatures.Children.Add(managementSignature); signatures.Children.Add(stampSignature);
            document.Blocks.Add(new BlockUIContainer(signatures));
            document.Blocks.Add(new Paragraph(new Run("تاريخ المعاينة: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)))
            { FontSize = 8, Foreground = Brush("#64748B"), TextAlignment = TextAlignment.Left, Margin = new Thickness(0, 8, 0, 0) });
            return document;
        }

        private static Border SignaturePreviewBlock(string label)
        {
            var stack = new StackPanel { Margin = new Thickness(12, 4, 12, 0) };
            stack.Children.Add(new Border { BorderBrush = Brush("#334155"), BorderThickness = new Thickness(0, 0, 0, 1), Height = 22 });
            stack.Children.Add(new TextBlock { Text = label, FontSize = 8.5, Foreground = Brush("#475569"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) });
            return new Border { Child = stack };
        }

        private static BitmapImage DecodeLogo(string dataUrl)
        {
            if (String.IsNullOrWhiteSpace(dataUrl)) return null;
            var marker = dataUrl.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
            if (marker < 0) return null;
            try
            {
                var bytes = Convert.FromBase64String(dataUrl.Substring(marker + 7));
                var bitmap = new BitmapImage();
                using (var stream = new MemoryStream(bytes))
                { bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = stream; bitmap.DecodePixelWidth = 256; bitmap.EndInit(); bitmap.Freeze(); }
                return bitmap;
            }
            catch { return null; }
        }

        private static bool LooksLikeIsoDate(string value)
        {
            return value != null && value.Length >= 10 && value[0] >= '0' && value[0] <= '9' &&
                value[1] >= '0' && value[1] <= '9' && value[2] >= '0' && value[2] <= '9' &&
                value[3] >= '0' && value[3] <= '9' && value[4] == '-' && value[7] == '-';
        }

        private static string NormalizeDigits(string value)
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

        private static void EnsureSerialColumn(IList<string> headers, IList<IList<string>> rows)
        {
            var serialIndex = -1;
            for (var i = 0; i < headers.Count; i++) if (headers[i] == "م" || headers[i] == "#") { serialIndex = i; break; }
            if (serialIndex < 0) { headers.Insert(0, "م"); serialIndex = 0; }
            for (var i = 0; i < rows.Count; i++)
                if (rows[i] != null && rows[i].Count == headers.Count - 1) rows[i].Insert(serialIndex, (i + 1).ToString(CultureInfo.InvariantCulture));
        }

        private static TableRow CreateRow(IList<string> values, IList<string> headers, bool header, int index, int columnCount)
        {
            var isTotal = !header && values != null && values.Any(value => value != null && value.Contains("إجمالي"));
            var isFinal = !header && values != null && values.Any(value => value != null && value.Contains("صافي رأس المال"));
            var background = header ? Brush("#FDE68A") : isFinal ? Brush("#FEF3C7") : isTotal ? Brush("#F3F4F6") : (index % 2 == 0 ? Brushes.White : Brush("#F8FAFC"));
            var row = new TableRow
            {
                Background = background,
                FontWeight = header || isTotal || isFinal ? FontWeights.Bold : FontWeights.Normal
            };
            var count = Math.Max(1, columnCount);
            var headerFont = count >= 13 ? 10.0 : count >= 9 ? 11.0 : 11.6;
            var bodyFont = count >= 13 ? 9.4 : count >= 9 ? 10.4 : 11.2;
            for (var i = 0; i < columnCount; i++)
            {
                var text = values != null && i < values.Count ? values[i] ?? String.Empty : String.Empty;
                var headerText = headers != null && i < headers.Count ? headers[i] : String.Empty;
                var paragraph = new Paragraph(new Run(text))
                {
                    Margin = new Thickness(0),
                    FontSize = header ? headerFont : bodyFont,
                    LineHeight = (header ? headerFont : bodyFont) + 3,
                    FontWeight = header || isTotal || isFinal ? FontWeights.Bold : FontWeights.Normal,
                    TextAlignment = header ? TextAlignment.Center : CellAlignment(headerText, text),
                    FlowDirection = LooksLikeIsoDate(text) && headerText.IndexOf("التاريخ", StringComparison.Ordinal) >= 0 ? FlowDirection.LeftToRight : FlowDirection.RightToLeft,
                    Foreground = Brushes.Black
                };
                var cellBackground = background;
                row.Cells.Add(new TableCell(paragraph)
                {
                    Padding = new Thickness(4, 5, 4, 5),
                    BorderBrush = Brush("#000000"),
                    BorderThickness = new Thickness(1.0),
                    Background = cellBackground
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
            if (h == "م" || h == "#" || new[] { "التاريخ", "الوقت", "الكمية", "السعر", "الإجمالي", "التكلفة", "الرصيد", "له", "عليه", "القيمة", "العدد", "الهاتف", "الحالة" }.Any(token => h.Contains(token)))
                return TextAlignment.Center;
            var text = (value ?? String.Empty).Trim();
            if (text == "-" || text == "" || text == "=" || (text.Length > 0 && text.All(ch => Char.IsDigit(ch) || ".,-+/() %:".IndexOf(ch) >= 0)))
                return TextAlignment.Center;
            return TextAlignment.Right;
        }

        private void SavePdf_Click(object sender, RoutedEventArgs e)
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
            try
            {
                _exportPdf(dialog.FileName);
                VerifyPdf(dialog.FileName);
                var info = new FileInfo(dialog.FileName);
                MessageBox.Show("تم حفظ المستند بعد المعاينة بنجاح.\nالحجم: " + (info.Length / 1024d).ToString("N0") + " كيلوبايت",
                    "حفظ PDF", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("تعذر حفظ PDF: " + ex.GetBaseException().Message, "حفظ PDF", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void Print_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dialog = new PrintDialog();
                if (dialog.ShowDialog() != true) return;
                IDocumentPaginatorSource source = _document;
                var paginator = source.DocumentPaginator;
                paginator.PageSize = new Size(dialog.PrintableAreaWidth, dialog.PrintableAreaHeight);
                dialog.PrintDocument(paginator, Title);
            }
            catch (Exception ex)
            {
                MessageBox.Show("تعذرت الطباعة من المعاينة: " + ex.GetBaseException().Message, "الطباعة", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static void VerifyPdf(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 1024) throw new InvalidDataException("ملف PDF غير موجود أو غير مكتمل.");
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var signature = new byte[8];
                if (stream.Read(signature, 0, signature.Length) != signature.Length || System.Text.Encoding.ASCII.GetString(signature) != "%PDF-1.4")
                    throw new InvalidDataException("توقيع ملف PDF غير صحيح.");
            }
        }

        private static string SafeFileName(string value)
        {
            var text = String.IsNullOrWhiteSpace(value) ? "تقرير.pdf" : value.Trim();
            var invalid = System.IO.Path.GetInvalidFileNameChars();
            text = new string(text.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
            return text.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? text : text + ".pdf";
        }

        private static SolidColorBrush Brush(string color) { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); }
    }
}
