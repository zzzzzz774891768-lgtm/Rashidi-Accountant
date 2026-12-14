using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>Read-only invoice preview opened from linked account-ledger movements.</summary>
    public sealed class InvoiceDetailsWindow : Window
    {
        private readonly JObject _invoice;
        private readonly JObject _store;
        private readonly string _userName;
        private readonly bool _canExportPdf;

        public InvoiceDetailsWindow(JObject invoice, JObject store = null, string userName = null, bool canExportPdf = true)
        {
            if (invoice == null) throw new ArgumentNullException("invoice");
            _invoice = (JObject)invoice.DeepClone();
            _store = store == null ? new JObject() : (JObject)store.DeepClone();
            _userName = userName ?? String.Empty;
            _canExportPdf = canExportPdf;
            var number = Text(invoice, "number", "id");
            var kind = Text(invoice, "kind");
            var kindLabel = kind == "purchase" ? "فاتورة مشتريات" : kind == "sale_return" ? "مرتجع مبيعات" : "فاتورة مبيعات";
            Title = kindLabel + " " + number;
            Width = 980;
            Height = 690;
            MinWidth = 800;
            MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FlowDirection = FlowDirection.RightToLeft;
            Background = Brush("#F1F5F9");
            FontFamily = new FontFamily("Segoe UI");

            var root = new Grid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new Border { Background = Brush("#10233F"), CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Margin = new Thickness(0, 0, 0, 10) };
            var headerPanel = new StackPanel();
            headerPanel.Children.Add(new TextBlock { Text = kindLabel + " — " + number, FontSize = 22, FontWeight = FontWeights.Bold, Foreground = Brushes.White });
            headerPanel.Children.Add(new TextBlock { Text = "التاريخ: " + Text(invoice, "date") + "  " + Text(invoice, "time") + "    •    الحساب: " + Text(invoice, "partyName", "accountName") + "    •    طريقة الدفع: " + PaymentLabel(Text(invoice, "paymentMethod")), FontSize = 12, Foreground = Brush("#D8E4F2"), Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap });
            header.Child = headerPanel;
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            var totalsStrip = new UniformGrid { Columns = 4, Margin = new Thickness(0, 0, 0, 10) };
            AddMetric(totalsStrip, "الإجمالي", Money(invoice, "total"), "#1D4ED8");
            AddMetric(totalsStrip, "المدفوع", Money(invoice, "paidAmount"), "#15803D");
            AddMetric(totalsStrip, "المتبقي", Money(invoice, "remainingAmount"), "#B45309");
            AddMetric(totalsStrip, "الخصم / الضريبة", Money(invoice, "discount") + " / " + Money(invoice, "tax"), "#6D28D9");
            Grid.SetRow(totalsStrip, 1);
            root.Children.Add(totalsStrip);

            var itemGrid = new DataGrid
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.All,
                RowHeight = 38,
                AlternatingRowBackground = Brush("#F8FAFC"),
                RowBackground = Brushes.White,
                Background = Brushes.White,
                BorderBrush = Brush("#CBD5E1"),
                BorderThickness = new Thickness(1),
                EnableRowVirtualization = true,
                EnableColumnVirtualization = true,
                MinColumnWidth = 90
            };
            ScrollViewer.SetVerticalScrollBarVisibility(itemGrid, ScrollBarVisibility.Auto);
            ScrollViewer.SetHorizontalScrollBarVisibility(itemGrid, ScrollBarVisibility.Auto);
            itemGrid.Columns.Add(Column("الصنف", "Name", "2.2*"));
            itemGrid.Columns.Add(Column("الوحدة", "Unit", ".8*"));
            itemGrid.Columns.Add(Column("الكمية", "Quantity", ".8*", "N3"));
            itemGrid.Columns.Add(Column("السعر", "Price", "1*", "N2"));
            itemGrid.Columns.Add(Column("الخصم", "Discount", ".8*", "N2"));
            itemGrid.Columns.Add(Column("الإجمالي", "Total", "1*", "N2"));
            itemGrid.ItemsSource = ReadItems(invoice);
            Grid.SetRow(itemGrid, 2);
            root.Children.Add(itemGrid);

            var financial = new TextBlock
            {
                Text = "المجموع قبل الخصم: " + Money(invoice, "subtotal") + "    •    الخصم: " + Money(invoice, "discount") +
                    "    •    الضريبة: " + Money(invoice, "tax") + "    •    الصافي: " + Money(invoice, "total") +
                    "    •    المدفوع: " + Money(invoice, "paidAmount") + "    •    المتبقي: " + Money(invoice, "remainingAmount"),
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = Brush("#1E293B"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 9, 2, 7)
            };
            Grid.SetRow(financial, 3);
            root.Children.Add(financial);

            var bottom = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            var notes = new TextBlock { Text = "ملاحظات: " + Text(invoice, "notes"), FontSize = 11, Foreground = Brush("#64748B"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            bottom.Children.Add(notes);
            var document = new Button { Content = "📄 معاينة PDF / طباعة", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(8, 0, 0, 0), Background = Brush("#1D4ED8"), Foreground = Brushes.White, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Left };
            document.Click += DocumentPreview_Click;
            DockPanel.SetDock(document, Dock.Left);
            bottom.Children.Add(document);
            var close = new Button { Content = "إغلاق المعاينة", Width = 130, Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(8, 0, 0, 0), Background = Brush("#10233F"), Foreground = Brushes.White, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Left };
            close.Click += (sender, args) => Close();
            DockPanel.SetDock(close, Dock.Left);
            bottom.Children.Add(close);
            Grid.SetRow(bottom, 4);
            root.Children.Add(bottom);
            Content = root;
        }

        private void DocumentPreview_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var number = Text(_invoice, "number", "id");
                var kind = Text(_invoice, "kind");
                var kindLabel = kind == "purchase" ? "فاتورة مشتريات" : kind == "sale_return" ? "مرتجع مبيعات" : "فاتورة مبيعات";
                var party = Text(_invoice, "partyName", "accountName");
                var lines = ReadItems(_invoice);
                var headers = new List<string> { "الصنف", "الوحدة", "الكمية", "السعر", "الخصم", "الإجمالي" };
                var rows = lines.Select(line => (IList<string>)new List<string>
                {
                    line.Name, line.Unit, line.Quantity.ToString("N3", CultureInfo.InvariantCulture),
                    line.Price.ToString("N2", CultureInfo.InvariantCulture), line.Discount.ToString("N2", CultureInfo.InvariantCulture),
                    line.Total.ToString("N2", CultureInfo.InvariantCulture)
                }).ToList();
                var subtitle = "رقم المستند: " + number + " • التاريخ: " + Text(_invoice, "date") + " " + Text(_invoice, "time") + " • الطرف: " + party + " • طريقة الدفع: " + PaymentLabel(Text(_invoice, "paymentMethod"));
                var showRemaining = _store["showRemainingBalanceOnPrint"] == null || MoneyBool(_store, "showRemainingBalanceOnPrint");
                var summary = "الإجمالي: " + Money(_invoice, "total") + " • المدفوع: " + Money(_invoice, "paidAmount") +
                    (showRemaining ? " • المتبقي: " + Money(_invoice, "remainingAmount") : String.Empty) +
                    " • الخصم: " + Money(_invoice, "discount") + " • الضريبة: " + Money(_invoice, "tax") + " • ملاحظات: " + Text(_invoice, "notes");
                var storeName = Text(_store, "name", "storeName");
                if (storeName == "—") storeName = "محاسب الراشدي";
                var fileName = (kindLabel + "_" + number).Replace("/", "_") + ".pdf";
                Action<string> export = null;
                if (_canExportPdf) export = path => PdfExportService.ExportGridReport(path, storeName, Text(_store, "address"), Text(_store, "phone"), kindLabel,
                    subtitle, summary, _userName, headers, rows, _store);
                PdfDocumentPreviewWindow.ShowPreview(this, kindLabel + " رقم " + number, subtitle, summary, headers, rows, fileName, export, _store);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تجهيز معاينة الفاتورة", ex, "تعذر تجهيز معاينة الفاتورة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private static bool MoneyBool(JObject source, string key)
        {
            var token = source == null ? null : source[key];
            if (token == null || token.Type == JTokenType.Null) return false;
            return token.Type == JTokenType.Boolean ? token.Value<bool>() : String.Equals(token.ToString(), "true", StringComparison.OrdinalIgnoreCase) || token.ToString() == "1";
        }

        private static DataGridTextColumn Column(string header, string path, string width, string format = null)
        {
            var binding = new Binding(path);
            if (!String.IsNullOrWhiteSpace(format)) binding.StringFormat = "{0:" + format + "}";
            var normalized = (width ?? "1*").Trim();
            var star = normalized.EndsWith("*", StringComparison.Ordinal);
            var widthText = star ? normalized.Substring(0, normalized.Length - 1) : normalized;
            double amount;
            if (!Double.TryParse(widthText, NumberStyles.Any, CultureInfo.InvariantCulture, out amount) || amount <= 0d) amount = 1d;
            var columnWidth = star ? new DataGridLength(amount, DataGridLengthUnitType.Star) : new DataGridLength(amount, DataGridLengthUnitType.Pixel);
            return new DataGridTextColumn { Header = header, Binding = binding, Width = columnWidth };
        }

        private static void AddMetric(Panel parent, string title, string value, string accent)
        {
            var card = new Border { Background = Brushes.White, BorderBrush = Brush("#DCE5F0"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(10), Margin = new Thickness(3) };
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = title, FontSize = 10, Foreground = Brush("#64748B") });
            stack.Children.Add(new TextBlock { Text = value, FontSize = 17, FontWeight = FontWeights.Bold, Foreground = Brush(accent), TextTrimming = TextTrimming.CharacterEllipsis });
            card.Child = stack;
            parent.Children.Add(card);
        }

        private static IList<InvoiceDetailLine> ReadItems(JObject invoice)
        {
            var result = new List<InvoiceDetailLine>();
            foreach (var item in (invoice["items"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var quantity = Number(item, "qty");
                var price = Number(item, "price");
                var discount = Number(item, "discount");
                var total = item["total"] == null ? Math.Max(0d, quantity * price - discount) : Number(item, "total");
                result.Add(new InvoiceDetailLine
                {
                    Name = Text(item, "name", "productName"),
                    Unit = Text(item, "unit"),
                    Quantity = quantity,
                    Price = price,
                    Discount = discount,
                    Total = total
                });
            }
            return result;
        }

        private static string Text(JObject obj, params string[] keys)
        {
            foreach (var key in keys)
                if (obj[key] != null && obj[key].Type != JTokenType.Null && obj[key].ToString().Length > 0) return obj[key].ToString();
            return "—";
        }

        private static double Number(JObject obj, string key)
        {
            double value;
            return obj[key] != null && Double.TryParse(obj[key].ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out value) ? value : 0d;
        }

        private static string Money(JObject obj, string key) { return Number(obj, key).ToString("N2", CultureInfo.InvariantCulture); }
        private static string PaymentLabel(string value)
        {
            if (value == "cash") return "نقدي";
            if (value == "credit") return "آجل";
            if (value == "mixed") return "جزئي / مختلط";
            return String.IsNullOrWhiteSpace(value) || value == "—" ? "غير محدد" : value;
        }
        private static SolidColorBrush Brush(string color) { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); }
    }

    public sealed class InvoiceDetailLine
    {
        public string Name { get; set; }
        public string Unit { get; set; }
        public double Quantity { get; set; }
        public double Price { get; set; }
        public double Discount { get; set; }
        public double Total { get; set; }
    }
}
