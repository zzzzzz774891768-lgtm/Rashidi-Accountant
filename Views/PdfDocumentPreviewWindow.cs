using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
            var print = new Button { Content = "🖨 معاينة ثم طباعة", Padding = new Thickness(18, 9, 18, 9), Margin = new Thickness(3), Background = Brush("#0F172A"), Foreground = Brushes.White, FontWeight = FontWeights.Bold };
            print.Click += Print_Click;
            rightActions.Children.Add(print);
            if (_exportPdf != null)
            {
                var save = new Button { Content = "📄 حفظ PDF", Padding = new Thickness(18, 9, 18, 9), Margin = new Thickness(3), Background = Brush("#1D4ED8"), Foreground = Brushes.White, FontWeight = FontWeights.Bold };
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
                try { window.Owner = candidate; break; } catch { /* مالك غير صالح: نكمل بلا مالك */ }
            }
            window.ShowDialog();
        }

        private FlowDocument BuildDocument(string title, string subtitle, string summary, IList<string> headers, IList<IList<string>> rows, JObject storeSettings)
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

            var storeName = First(storeSettings, "name", "storeName");
            if (String.IsNullOrWhiteSpace(storeName)) storeName = "محاسب الراشدي";
            var storeAddress = First(storeSettings, "address");
            var storePhone = First(storeSettings, "phone");
            var logo = DecodeLogo(storeSettings == null ? null : storeSettings["logoDataUrl"] == null ? null : storeSettings["logoDataUrl"].ToString());

            // ═══ ترويسة المستند: الشعار فوق، المحل يميناً، العميل/الفترة يساراً ═══
            if (logo != null)
            {
                var logoBlock = new BlockUIContainer(new Image { Source = logo, Height = 50, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center })
                { Margin = new Thickness(0, 0, 0, 4) };
                document.Blocks.Add(logoBlock);
            }
            document.Blocks.Add(new Paragraph(new Run(storeName))
            { FontSize = 15, FontWeight = FontWeights.Bold, TextAlignment = TextAlignment.Center, Foreground = Brushes.White,
              Background = Brush("#0F172A"), Padding = new Thickness(0, 4, 0, 4), Margin = new Thickness(0, 0, 0, 5) });

            var letterhead = new Table { CellSpacing = 0, BorderThickness = new Thickness(0), FlowDirection = FlowDirection.RightToLeft };
            letterhead.Columns.Add(new TableColumn { Width = new GridLength(50, GridUnitType.Star) });
            letterhead.Columns.Add(new TableColumn { Width = new GridLength(2, GridUnitType.Star) });
            letterhead.Columns.Add(new TableColumn { Width = new GridLength(48, GridUnitType.Star) });
            var headRow = new TableRow();
            headRow.Cells.Add(InfoCell("بيانات المحل", new[] { storeName, "العنوان: " + (String.IsNullOrWhiteSpace(storeAddress) ? "—" : storeAddress), "الهاتف: " + (String.IsNullOrWhiteSpace(storePhone) ? "—" : storePhone) }));
            headRow.Cells.Add(new TableCell(new Paragraph()) { Padding = new Thickness(0), BorderThickness = new Thickness(0) });
            var partyLines = new List<string>();
            foreach (var part in (subtitle ?? String.Empty).Split(new[] { '•' }, StringSplitOptions.RemoveEmptyEntries))
                if (part.Trim().Length > 0) partyLines.Add(part.Trim());
            if (partyLines.Count == 0) partyLines.Add("لا توجد بيانات طرف محددة");
            partyLines.Add("المستند: " + (String.IsNullOrWhiteSpace(title) ? "تقرير" : title));
            if (!String.IsNullOrWhiteSpace(summary)) partyLines.Add(summary);
            headRow.Cells.Add(InfoCell("بيانات الحساب / المستند", partyLines.ToArray()));
            var headGroup = new TableRowGroup();
            headGroup.Rows.Add(headRow);
            letterhead.RowGroups.Add(headGroup);
            letterhead.Margin = new Thickness(0, 0, 0, 8);
            document.Blocks.Add(letterhead);

            var safeHeaders = headers == null || headers.Count == 0 ? new List<string> { "البيان" } : headers.ToList();
            var safeRows = rows == null ? new List<IList<string>>() : rows.Where(x => x != null).ToList();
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
            document.Blocks.Add(new Paragraph(new Run("تاريخ المعاينة: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm")))
            { FontSize = 8, Foreground = Brush("#64748B"), TextAlignment = TextAlignment.Left, Margin = new Thickness(0, 10, 0, 0) });
            return document;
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
            if (marker < 0) return null;
            try
            {
                var bytes = Convert.FromBase64String(dataUrl.Substring(marker + 7));
                var image = new BitmapImage();
                using (var stream = new MemoryStream(bytes))
                {
                    image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream;
                    image.DecodePixelWidth = 240; image.EndInit(); image.Freeze();
                }
                return image;
            }
            catch { return null; }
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
                var paragraph = new Paragraph(new Run(text))
                {
                    Margin = new Thickness(0),
                    FontSize = header ? headerFont : bodyFont,
                    LineHeight = (header ? headerFont : bodyFont) + 3,
                    FontWeight = header || isTotal || isFinal ? FontWeights.Bold : FontWeights.Normal,
                    TextAlignment = header ? TextAlignment.Center : CellAlignment(headers != null && i < headers.Count ? headers[i] : String.Empty, text),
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
            if (text == "-" || text == "★" || text == "=" || (text.Length > 0 && text.All(ch => Char.IsDigit(ch) || ".,-+/() %:".IndexOf(ch) >= 0)))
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
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر حفظ PDF", ex, "تعذر حفظ PDF. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى.");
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
                if (stream.Read(signature, 0, signature.Length) != signature.Length || System.Text.Encoding.ASCII.GetString(signature) != "%PDF-1.4")
                    throw new InvalidDataException("توقيع ملف PDF غير صحيح.");
            }
        }

        private static string SafeFileName(string value)
        {
            var text = String.IsNullOrWhiteSpace(value) ? "تقرير.pdf" : value.Trim();
            var invalid = Path.GetInvalidFileNameChars();
            text = new string(text.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
            return text.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? text : text + ".pdf";
        }

        private static SolidColorBrush Brush(string color) { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); }
    }
}
