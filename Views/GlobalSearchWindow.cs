using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>Android-compatible global search over permitted accounts, products and invoices.</summary>
    public sealed class GlobalSearchWindow : Window
    {
        public sealed class SearchHit
        {
            public string Kind { get; set; }
            public string Id { get; set; }
            public string Title { get; set; }
            public string KindLabel { get; set; }
            public string Details { get; set; }
            public string SearchIndex { get; set; }
            public JObject Record { get; set; }
        }

        private readonly List<SearchHit> _index;
        private readonly ObservableCollection<SearchHit> _visible = new ObservableCollection<SearchHit>();
        private readonly DispatcherTimer _debounce;
        private readonly TextBox _queryBox;
        private readonly ListBox _resultsList;
        private readonly TextBlock _statusText;
        private readonly Button _openButton;
        private int _searchVersion;

        public SearchHit SelectedHit { get; private set; }

        public GlobalSearchWindow(IList<SearchHit> index)
        {
            _index = (index ?? new List<SearchHit>()).Where(x => x != null).ToList();
            Title = "البحث الشامل — محاسب الراشدي";
            Width = 920;
            Height = 650;
            MinWidth = 620;
            MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FlowDirection = FlowDirection.RightToLeft; Background = new SolidColorBrush(Color.FromRgb(255, 246, 214));
            Background = Brush("#F1F5F9");
            FontFamily = new FontFamily("Segoe UI");
            ResizeMode = ResizeMode.CanResize;

            var root = new Grid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new Border
            {
                Background = Brush("#14263A"),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16, 12, 16, 12),
                Margin = new Thickness(0, 0, 0, 10)
            };
            var headGrid = new Grid();
            headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var heading = new StackPanel();
            heading.Children.Add(new TextBlock { Text = "⌕  البحث الشامل في النظام", FontSize = 19, FontWeight = FontWeights.Bold, Foreground = Brushes.White });
            heading.Children.Add(new TextBlock { Text = "ابحث في العملاء والموردين والأصناف والفواتير المسموح لك بعرضها", FontSize = 11, Foreground = Brush("#C7D2E0"), Margin = new Thickness(1, 4, 0, 0) });
            headGrid.Children.Add(heading);
            var close = new Button { Content = "✕", Width = 34, Height = 30, Background = Brush("#2E4055"), Foreground = Brushes.White, BorderBrush = Brush("#586B80"), FontWeight = FontWeights.Bold, ToolTip = "إغلاق" };
            close.Click += (s, e) => { DialogResult = false; };
            Grid.SetColumn(close, 1);
            headGrid.Children.Add(close);
            header.Child = headGrid;
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            var searchPanel = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 8) };
            var clear = new Button { Content = "مسح", Width = 58, Height = 38, Margin = new Thickness(0, 0, 8, 0), Background = Brush("#E2E8F0"), Foreground = Brush("#263548"), BorderBrush = Brush("#CBD5E1"), FontWeight = FontWeights.SemiBold };
            clear.Click += (s, e) => { _queryBox.Clear(); _queryBox.Focus(); };
            DockPanel.SetDock(clear, Dock.Left);
            searchPanel.Children.Add(clear);
            _queryBox = new TextBox
            {
                Height = 40,
                FontSize = 15,
                Padding = new Thickness(11, 7, 11, 7),
                VerticalContentAlignment = VerticalAlignment.Center,
                Background = Brushes.White,
                Foreground = Brush("#172033"),
                BorderBrush = Brush("#CBD5E1"),
                BorderThickness = new Thickness(1),
                ToolTip = "الاسم أو الهاتف أو كود الحساب أو الصنف أو الباركود أو رقم الفاتورة أو ملاحظاتها"
            };
            _queryBox.TextChanged += Query_TextChanged;
            searchPanel.Children.Add(_queryBox);
            Grid.SetRow(searchPanel, 1);
            root.Children.Add(searchPanel);

            _statusText = new TextBlock
            {
                Text = _index.Count == 0 ? "لا توجد أنواع سجلات متاحة للبحث حسب صلاحيات المستخدم." : "اكتب كلمة أو رقمًا لعرض النتائج المسموح بها.",
                FontSize = 11,
                Foreground = Brush("#64748B"),
                Margin = new Thickness(3, 0, 3, 8),
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetRow(_statusText, 2);
            root.Children.Add(_statusText);

            _resultsList = new ListBox
            {
                ItemsSource = _visible,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            ScrollViewer.SetCanContentScroll(_resultsList, true);
            ScrollViewer.SetVerticalScrollBarVisibility(_resultsList, ScrollBarVisibility.Auto);
            VirtualizingPanel.SetIsVirtualizing(_resultsList, true);
            VirtualizingPanel.SetVirtualizationMode(_resultsList, VirtualizationMode.Recycling);
            _resultsList.ItemTemplate = BuildItemTemplate();
            _resultsList.SelectionChanged += (s, e) => _openButton.IsEnabled = _resultsList.SelectedItem != null;
            _resultsList.MouseDoubleClick += (s, e) => OpenSelected();
            Grid.SetRow(_resultsList, 3);
            root.Children.Add(_resultsList);

            var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = true };
            var hint = new TextBlock { Text = "Enter لفتح النتيجة المحددة  •  Esc للإغلاق  •  تظهر النتائج وفق صلاحيات الحساب", FontSize = 10.5, Foreground = Brush("#64748B"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            footer.Children.Add(hint);
            _openButton = new Button
            {
                Content = "فتح النتيجة المحددة",
                Width = 160,
                Height = 36,
                Margin = new Thickness(8, 0, 0, 0),
                Background = Brush("#D6A43A"),
                Foreground = Brush("#1C2430"),
                BorderBrush = Brush("#B98722"),
                FontWeight = FontWeights.Bold,
                IsEnabled = false
            };
            _openButton.Click += (s, e) => OpenSelected();
            DockPanel.SetDock(_openButton, Dock.Left);
            footer.Children.Add(_openButton);
            Grid.SetRow(footer, 4);
            root.Children.Add(footer);

            Content = root;
            _debounce = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(220) };
            _debounce.Tick += SearchTimer_Tick;
            Closed += (s, e) => { _debounce.Stop(); _searchVersion++; };
            PreviewKeyDown += Window_PreviewKeyDown;
            Loaded += (s, e) => _queryBox.Focus();
        }

        public static IList<SearchHit> BuildIndex(IEnumerable<JObject> accounts, IEnumerable<JObject> products, IEnumerable<JObject> invoices)
        {
            var result = new List<SearchHit>();
            var productList = (products ?? Enumerable.Empty<JObject>()).Where(x => x != null).ToList();
            foreach (var account in accounts ?? Enumerable.Empty<JObject>())
            {
                var name = Text(account, "name", "accountName");
                var phone = Text(account, "phone", "mobile", "mobileNumber");
                var code = Text(account, "code", "accountCode");
                var category = Text(account, "category");
                result.Add(new SearchHit
                {
                    Kind = "account", Id = Text(account, "id"), Record = account,
                    KindLabel = AccountKindLabel(category), Title = name,
                    Details = JoinNonEmpty(new[] { CategoryLabel(category), phone.Length == 0 ? String.Empty : "الهاتف: " + phone, code.Length == 0 ? String.Empty : "الكود: " + code }),
                    SearchIndex = Normalize(JoinNonEmpty(new[] { name, phone, code }))
                });
            }
            foreach (var product in productList)
            {
                var name = Text(product, "name");
                var code = Text(product, "code");
                var barcode = Text(product, "barcode");
                var isComposite = product != null && product["isComposite"] != null &&
                    String.Equals(product["isComposite"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
                var quantity = DisplayQuantity(product, productList);
                var salePrice = Number(product, "salePrice");
                result.Add(new SearchHit
                {
                    Kind = "product", Id = Text(product, "id"), Record = product,
                    KindLabel = "📦 صنف مخزني", Title = name,
                    Details = JoinNonEmpty(new[] { code.Length == 0 ? String.Empty : "الكود: " + code, barcode.Length == 0 ? String.Empty : "الباركود: " + barcode, (isComposite ? "المتاح من مكونات الصنف: " : "الكمية: ") + quantity, "سعر البيع: " + salePrice }),
                    SearchIndex = Normalize(JoinNonEmpty(new[] { name, code, barcode }))
                });
            }
            foreach (var invoice in invoices ?? Enumerable.Empty<JObject>())
            {
                var kind = Text(invoice, "kind", "type", "invoiceType").ToLowerInvariant();
                var number = Text(invoice, "number", "id");
                var notes = Text(invoice, "notes");
                var party = Text(invoice, "partyName", "accountName", "customerName", "supplierName");
                var itemNames = String.Join(" ", (invoice["items"] as JArray ?? new JArray()).OfType<JObject>().Select(x => Text(x, "name", "productName")));
                var kindLabel = kind == "purchase" ? "🧾 فاتورة مشتريات" : kind == "sale_return" ? "↩ مرتجع مبيعات" : "🧾 فاتورة مبيعات";
                result.Add(new SearchHit
                {
                    Kind = "invoice", Id = Text(invoice, "id"), Record = invoice,
                    KindLabel = kindLabel, Title = "رقم " + number,
                    Details = JoinNonEmpty(new[] { Text(invoice, "date"), party.Length == 0 ? String.Empty : "الطرف: " + party, "الإجمالي: " + Number(invoice, "total"), notes.Length == 0 ? String.Empty : "ملاحظات: " + notes }),
                    SearchIndex = Normalize(JoinNonEmpty(new[] { number, Text(invoice, "id"), notes, party, itemNames }))
                });
            }
            return result;
        }

        private async void SearchTimer_Tick(object sender, EventArgs e)
        {
            _debounce.Stop();
            var query = Normalize(_queryBox.Text);
            var version = ++_searchVersion;
            if (query.Length == 0)
            {
                _visible.Clear();
                _openButton.IsEnabled = false;
                _statusText.Text = "اكتب كلمة أو رقمًا لعرض النتائج المسموح بها.";
                return;
            }
            _statusText.Text = "جارٍ البحث في البيانات المحلية…";
            try
            {
                var matches = await Task.Run(() => FilterIndex(query));
                if (!IsLoaded || version != _searchVersion) return;
                _visible.Clear();
                foreach (var item in matches.Items) _visible.Add(item);
                _openButton.IsEnabled = false;
                _statusText.Text = matches.Total == 0
                    ? "لا توجد نتائج مطابقة للبحث."
                    : "النتائج: " + matches.Total.ToString("N0", CultureInfo.InvariantCulture) + " • الحسابات " + matches.Accounts.ToString("N0", CultureInfo.InvariantCulture) +
                      " • الأصناف " + matches.Products.ToString("N0", CultureInfo.InvariantCulture) + " • الفواتير " + matches.Invoices.ToString("N0", CultureInfo.InvariantCulture) +
                      (matches.Total > matches.Items.Count ? " • عُرضت النتائج الأولى لتقليل استهلاك الذاكرة." : String.Empty);
            }
            catch (Exception ex)
            {
                _statusText.Text = "تعذر إكمال البحث: " + ex.Message;
            }
        }

        private SearchMatches FilterIndex(string query)
        {
            var result = new SearchMatches();
            foreach (var hit in _index)
            {
                if (hit.SearchIndex == null || hit.SearchIndex.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                result.Total++;
                if (hit.Kind == "account")
                {
                    result.Accounts++;
                    if (result.Accounts <= 15) result.Items.Add(hit);
                }
                else if (hit.Kind == "product")
                {
                    result.Products++;
                    if (result.Products <= 30) result.Items.Add(hit);
                }
                else if (hit.Kind == "invoice")
                {
                    result.Invoices++;
                    if (result.Invoices <= 15) result.Items.Add(hit);
                }
            }
            return result;
        }

        private void Query_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_debounce == null) return;
            // Invalidate an in-flight filter as soon as the user types, not only
            // when the next debounce tick begins; older results must never replace newer text.
            _searchVersion++;
            _debounce.Stop();
            _debounce.Start();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; }
            else if (e.Key == Key.Enter)
            {
                if (_resultsList.SelectedItem == null && _visible.Count > 0) _resultsList.SelectedIndex = 0;
                OpenSelected();
                e.Handled = true;
            }
        }

        private void OpenSelected()
        {
            var selected = _resultsList.SelectedItem as SearchHit;
            if (selected == null) return;
            SelectedHit = selected;
            DialogResult = true;
        }

        private static DataTemplate BuildItemTemplate()
        {
            var template = new DataTemplate(typeof(SearchHit));
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.BackgroundProperty, Brush("#FFFFFF"));
            border.SetValue(Border.BorderBrushProperty, Brush("#E2E8F0"));
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
            border.SetValue(Border.PaddingProperty, new Thickness(11, 8, 11, 8));
            border.SetValue(Border.MarginProperty, new Thickness(1, 3, 1, 3));
            var stack = new FrameworkElementFactory(typeof(StackPanel));
            stack.SetValue(StackPanel.OrientationProperty, Orientation.Vertical);
            var label = new FrameworkElementFactory(typeof(TextBlock));
            label.SetBinding(TextBlock.TextProperty, new Binding("KindLabel"));
            label.SetValue(TextBlock.FontSizeProperty, 10.5d);
            label.SetValue(TextBlock.ForegroundProperty, Brush("#9A6B16"));
            label.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            stack.AppendChild(label);
            var title = new FrameworkElementFactory(typeof(TextBlock));
            title.SetBinding(TextBlock.TextProperty, new Binding("Title"));
            title.SetValue(TextBlock.FontSizeProperty, 13d);
            title.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
            title.SetValue(TextBlock.ForegroundProperty, Brush("#172033"));
            title.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            stack.AppendChild(title);
            var detail = new FrameworkElementFactory(typeof(TextBlock));
            detail.SetBinding(TextBlock.TextProperty, new Binding("Details"));
            detail.SetValue(TextBlock.FontSizeProperty, 10.5d);
            detail.SetValue(TextBlock.ForegroundProperty, Brush("#64748B"));
            detail.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
            stack.AppendChild(detail);
            border.AppendChild(stack);
            template.VisualTree = border;
            return template;
        }

        private static string AccountKindLabel(string category)
        {
            category = (category ?? String.Empty).ToLowerInvariant();
            if (category == "customer" || category == "customers") return "👤 حساب عميل";
            if (category == "supplier" || category == "suppliers") return "👥 حساب مورد";
            return "◉ حساب";
        }

        private static string CategoryLabel(string category)
        {
            switch ((category ?? String.Empty).ToLowerInvariant())
            {
                case "customer": case "customers": return "العملاء";
                case "supplier": case "suppliers": return "الموردون";
                case "cashbox": return "صندوق نقدي";
                case "bank": return "حساب بنكي";
                case "wallet": return "محفظة إلكترونية";
                default: return category ?? String.Empty;
            }
        }

        private static string Text(JObject source, params string[] keys)
        {
            if (source == null || keys == null) return String.Empty;
            foreach (var key in keys)
            {
                var token = source[key];
                if (token == null || token.Type == JTokenType.Null) continue;
                var value = token.ToString().Trim();
                if (value.Length > 0) return value;
            }
            return String.Empty;
        }

        private static string DisplayQuantity(JObject product, IList<JObject> products)
        {
            var quantity = MoneyMath.B(product, "isComposite")
                ? CompositeProductEngine.AvailableQuantity(product, products, "ALL")
                : MoneyMath.D(product, "currentQty");
            return Double.IsNaN(quantity) || Double.IsInfinity(quantity)
                ? "0.00" : quantity.ToString("N2", CultureInfo.InvariantCulture);
        }

        private static string Number(JObject source, string key)
        {
            var value = MoneyMath.D(source, key);
            return Double.IsNaN(value) || Double.IsInfinity(value)
                ? "0.00" : value.ToString("N2", CultureInfo.InvariantCulture);
        }

        private static string JoinNonEmpty(IEnumerable<string> values)
        {
            return String.Join(" • ", (values ?? Enumerable.Empty<string>()).Where(x => !String.IsNullOrWhiteSpace(x)));
        }

        private static string Normalize(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return String.Empty;
            var chars = value.Trim().ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (chars[i] >= '\u0660' && chars[i] <= '\u0669') chars[i] = (char)('0' + chars[i] - '\u0660');
                else if (chars[i] >= '\u06F0' && chars[i] <= '\u06F9') chars[i] = (char)('0' + chars[i] - '\u06F0');
            }
            return new String(chars).ToLowerInvariant();
        }

        private static SolidColorBrush Brush(string color)
        {
            var converter = new BrushConverter();
            var brush = (SolidColorBrush)converter.ConvertFromString(color);
            if (brush.CanFreeze) brush.Freeze();
            return brush;
        }

        private sealed class SearchMatches
        {
            public readonly List<SearchHit> Items = new List<SearchHit>(60);
            public int Total;
            public int Accounts;
            public int Products;
            public int Invoices;
        }
    }
}
