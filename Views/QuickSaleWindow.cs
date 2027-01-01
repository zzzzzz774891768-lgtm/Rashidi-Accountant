using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>
    /// Compact always-on-top quick-sale surface. USB/HID barcode scanners work as keyboard
    /// input: scan into the search field and press/emit Enter. Posting remains delegated to
    /// the same accounting/inventory engine used by the full invoice editor.
    /// </summary>
    public sealed class QuickSaleWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly string _userName;
        private readonly bool _canManageProducts;
        private readonly bool _canViewProductCost;
        private readonly ObservableCollection<QuickSaleLine> _lines = new ObservableCollection<QuickSaleLine>();
        private readonly System.Collections.Generic.List<JObject> _products = new System.Collections.Generic.List<JObject>();
        private System.Collections.Generic.List<QuickSaleProductPick> _productPickCache = new System.Collections.Generic.List<QuickSaleProductPick>();
        private string _productPickWarehouseId = String.Empty;
        private System.Threading.CancellationTokenSource _lookupCancellation;
        private System.Windows.Threading.DispatcherTimer _searchDebounceTimer;
        private bool _lookupLoaded;
        private bool _windowClosed;
        private readonly TextBox _search;
        private readonly TextBox _qty;
        private readonly ListBox _results;
        private readonly DataGrid _basket;
        private readonly ComboBox _cash;
        private readonly ComboBox _warehouse;
        private readonly TextBlock _total;
        private readonly Button _save;
        private readonly Button _closeButton;
        private readonly Button _clearButton;
        private bool _saving;
        private double _taxRate;
        private bool _taxInclusive;

        public QuickSaleWindow(AccountingWorkspaceService workspace, string userName, bool canManageProducts, bool canViewProductCost)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _userName = userName ?? String.Empty;
            _canManageProducts = canManageProducts;
            _canViewProductCost = canViewProductCost;
            Title = "البيع السريع العائم - محاسب الراشدي";
            Width = 470; Height = 650; MinWidth = 420; MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            WindowStyle = WindowStyle.ToolWindow;
            ResizeMode = ResizeMode.CanResize;
            Topmost = true;
            ShowInTaskbar = true;
            FlowDirection = FlowDirection.RightToLeft;
            FontFamily = new FontFamily("Segoe UI");
            Background = new SolidColorBrush(Color.FromRgb(248, 246, 240));

            var root = new Grid { Margin = new Thickness(12) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.25, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            heading.Children.Add(new TextBlock { Text = "البيع السريع", FontSize = 19, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(30, 42, 56)) });
            heading.Children.Add(new TextBlock { Text = "امسح باركود USB أو اكتب جزءاً من اسم الصنف، ثم اختر النتيجة واضغط «إضافة المحدد». تُرحّل الفاتورة عبر محرك المحاسبة والمخزون نفسه.", TextWrapping = TextWrapping.Wrap, FontSize = 10.5, Foreground = Brushes.DimGray, Margin = new Thickness(0, 3, 0, 0) });
            Grid.SetRow(heading, 0); root.Children.Add(heading);

            var searchPanel = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
            _qty = new TextBox { Text = "1", Width = 58, Height = 34, FontSize = 15, VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), ToolTip = "الكمية التي ستضاف" };
            DockPanel.SetDock(_qty, Dock.Left); searchPanel.Children.Add(_qty);
            var addSelected = MakeButton("إضافة المحدد");
            addSelected.MinWidth = 92;
            addSelected.Height = 34;
            addSelected.Margin = new Thickness(6, 0, 0, 0);
            addSelected.Click += (s, e) => AddSelectedProduct();
            DockPanel.SetDock(addSelected, Dock.Left);
            searchPanel.Children.Add(addSelected);
            _search = new TextBox { Height = 34, FontSize = 14, Padding = new Thickness(8, 3, 8, 3), VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "باركود USB / كود الصنف / الاسم" };
            _search.TextChanged += Search_TextChanged;
            _search.KeyDown += Search_KeyDown;
            searchPanel.Children.Add(_search);
            Grid.SetRow(searchPanel, 1); root.Children.Add(searchPanel);

            _results = new ListBox { MinHeight = 120, MaxHeight = 430, BorderBrush = new SolidColorBrush(Color.FromRgb(220, 213, 198)), Background = Brushes.White, DisplayMemberPath = "Display" };
            ScrollViewer.SetVerticalScrollBarVisibility(_results, ScrollBarVisibility.Auto);
            ScrollViewer.SetHorizontalScrollBarVisibility(_results, ScrollBarVisibility.Disabled);
            VirtualizingPanel.SetIsVirtualizing(_results, true);
            VirtualizingPanel.SetVirtualizationMode(_results, VirtualizationMode.Recycling);
            _results.MouseDoubleClick += (s, e) => AddSelectedProduct();
            _results.KeyDown += (s, e) => { if (e.Key == Key.Enter) { AddSelectedProduct(); e.Handled = true; } };
            Grid.SetRow(_results, 2); root.Children.Add(_results);

            var basketHeader = new DockPanel { Margin = new Thickness(0, 8, 0, 5) };
            basketHeader.Children.Add(new TextBlock { Text = "الأصناف المضافة", FontWeight = FontWeights.Bold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            var remove = MakeButton("حذف المحدد"); remove.Click += (s, e) => RemoveSelected(); DockPanel.SetDock(remove, Dock.Left); basketHeader.Children.Add(remove);
            Grid.SetRow(basketHeader, 3); root.Children.Add(basketHeader);

            _basket = new DataGrid { ItemsSource = _lines, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
                IsReadOnly = false, HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.All,
                RowHeight = 30, ColumnHeaderHeight = 30, SelectionMode = DataGridSelectionMode.Single,
                Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(220, 213, 198)),
                FlowDirection = FlowDirection.RightToLeft, Margin = new Thickness(0, 0, 0, 8) };
            _basket.Columns.Add(new DataGridTextColumn { Header = "الصنف", Binding = new Binding("Name"), IsReadOnly = true, Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
            _basket.Columns.Add(new DataGridTextColumn { Header = "الكمية", Binding = new Binding("Quantity") { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged, StringFormat = "0.###" }, Width = new DataGridLength(0.8, DataGridLengthUnitType.Star) });
            _basket.Columns.Add(new DataGridTextColumn { Header = "السعر", Binding = new Binding("Price") { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged, StringFormat = "N2" }, Width = new DataGridLength(0.9, DataGridLengthUnitType.Star) });
            _basket.Columns.Add(new DataGridTextColumn { Header = "الخصم", Binding = new Binding("Discount") { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged, StringFormat = "N2" }, Width = new DataGridLength(0.8, DataGridLengthUnitType.Star) });
            _basket.Columns.Add(new DataGridTextColumn { Header = "الإجمالي", Binding = new Binding("LineTotal") { StringFormat = "N2" }, IsReadOnly = true, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            _basket.CellEditEnding += (s, e) => Dispatcher.BeginInvoke(new Action(UpdateTotal));
            _lines.CollectionChanged += (s, e) => UpdateTotal();
            Grid.SetRow(_basket, 4); root.Children.Add(_basket);

            var bottom = new Grid();
            bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bottom.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            bottom.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            bottom.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var settings = new Grid { Margin = new Thickness(0, 0, 8, 4) };
            settings.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            settings.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            settings.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            settings.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            settings.Children.Add(new TextBlock { Text = "الصندوق", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 4) });
            _cash = new ComboBox { MinWidth = 135, Height = 27, Margin = new Thickness(0, 0, 0, 4), DisplayMemberPath = "Name" };
            Grid.SetColumn(_cash, 1); settings.Children.Add(_cash);
            var warehouseLabel = new TextBlock { Text = "المخزن", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            Grid.SetRow(warehouseLabel, 1); settings.Children.Add(warehouseLabel);
            _warehouse = new ComboBox { MinWidth = 135, Height = 27, DisplayMemberPath = "Name" };
            Grid.SetRow(_warehouse, 1); Grid.SetColumn(_warehouse, 1); settings.Children.Add(_warehouse);
            Grid.SetRow(settings, 0); bottom.Children.Add(settings);

            _total = new TextBlock { Text = "الإجمالي: 0 ر.ي", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(112, 78, 4)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 0, 3) };
            Grid.SetRow(_total, 1); Grid.SetColumnSpan(_total, 2); bottom.Children.Add(_total);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
            _clearButton = MakeButton("تفريغ"); _clearButton.Click += (s, e) => { if (!_saving) _lines.Clear(); }; actions.Children.Add(_clearButton);
            _save = MakeButton("حفظ البيع"); _save.Background = new SolidColorBrush(Color.FromRgb(217, 164, 32)); _save.FontWeight = FontWeights.Bold; _save.Click += Save_Click; actions.Children.Add(_save);
            _closeButton = MakeButton("إغلاق"); _closeButton.Click += (s, e) => { if (!_saving) Close(); }; actions.Children.Add(_closeButton);
            Grid.SetRow(actions, 2); Grid.SetColumnSpan(actions, 2); bottom.Children.Add(actions);
            Grid.SetRow(bottom, 5); root.Children.Add(bottom);

            Content = root;
            _search.IsEnabled = false; _results.IsEnabled = false; _qty.IsEnabled = false;
            _cash.IsEnabled = false; _warehouse.IsEnabled = false; _save.IsEnabled = false;
            _search.ToolTip = "جارٍ تحميل دليل الأصناف المحلي...";
            _searchDebounceTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _searchDebounceTimer.Tick += (s, e) => { _searchDebounceTimer.Stop(); RefreshResults(_search.Text); };
            Loaded += async (s, e) => { await LoadLookupDataAsync(); if (_lookupLoaded) _search.Focus(); };
            Closing += (s, e) => { if (_saving) e.Cancel = true; };
            Closed += (s, e) =>
            {
                _windowClosed = true;
                if (_lookupCancellation != null)
                {
                    try { _lookupCancellation.Cancel(); }
                    catch (ObjectDisposedException ex) { System.Diagnostics.Trace.WriteLine("QuickSale lookup cancellation raced with disposal: " + ex.Message); }
                }
                if (_searchDebounceTimer != null) _searchDebounceTimer.Stop();
            };
            PreviewKeyDown += Window_PreviewKeyDown;
        }

        private static Button MakeButton(string text)
        {
            return new Button { Content = text, Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(3), MinWidth = 66,
                Background = new SolidColorBrush(Color.FromRgb(243, 239, 229)), Foreground = new SolidColorBrush(Color.FromRgb(30, 42, 56)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(214, 162, 42)), FontWeight = FontWeights.SemiBold };
        }

        private async System.Threading.Tasks.Task LoadLookupDataAsync()
        {
            if (_windowClosed || _lookupLoaded) return;
            if (_lookupCancellation != null)
            {
                try { _lookupCancellation.Cancel(); }
                catch (ObjectDisposedException ex) { System.Diagnostics.Trace.WriteLine("QuickSale lookup cancellation raced with disposal: " + ex.Message); }
            }
            var cancellation = new System.Threading.CancellationTokenSource();
            _lookupCancellation = cancellation;
            try
            {
                var snapshot = await System.Threading.Tasks.Task.Run(() =>
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    _workspace.EnsureDefaultStructures();
                    var products = _workspace.ReadCollection("products")
                        .Where(p => p != null && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived"))
                        .OrderBy(p => (string)p["name"] ?? String.Empty, StringComparer.CurrentCultureIgnoreCase).ToList();
                    cancellation.Token.ThrowIfCancellationRequested();
                    var accounts = _workspace.ReadCollection("accounts")
                        .Where(a => a != null && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active"))).ToList();
                    var warehouses = _workspace.ReadCollection("warehouses")
                        .Where(w => w != null && !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived")).ToList();
                    var store = _workspace.ReadStore() ?? new JObject();
                    cancellation.Token.ThrowIfCancellationRequested();
                    return new QuickSaleLookupSnapshot { Products = products, Accounts = accounts, Warehouses = warehouses, Store = store };
                }, cancellation.Token);
                if (_windowClosed || cancellation.IsCancellationRequested || !IsLoaded) return;
                _products.Clear(); _products.AddRange(snapshot.Products);
                var taxEnabled = snapshot.Store != null && MoneyMath.B(snapshot.Store, "taxEnabled");
                _taxRate = (!taxEnabled || snapshot.Store == null) ? 0d : Math.Max(0d, Math.Min(100d, MoneyMath.D(snapshot.Store, "taxRate")));
                if (Double.IsNaN(_taxRate) || Double.IsInfinity(_taxRate)) _taxRate = 0d;
                _taxInclusive = snapshot.Store != null && MoneyMath.B(snapshot.Store, "taxIncluded");
                LoadSelectors(snapshot);
                _lookupLoaded = true;
                RefreshProductPickCache();
                _search.IsEnabled = true; _results.IsEnabled = true; _qty.IsEnabled = true;
                _cash.IsEnabled = true; _warehouse.IsEnabled = true; _save.IsEnabled = true;
                _search.ToolTip = "باركود USB / كود الصنف / الاسم";
                RefreshResults(_search.Text);
            }
            catch (OperationCanceledException cancelError) { System.Diagnostics.Trace.TraceInformation("Quick sale lookup cancelled: " + cancelError.Message); }
            catch (Exception ex)
            {
                if (!_windowClosed)
                {
                    _search.ToolTip = "تعذر تحميل الأصناف: " + ex.Message;
                    ErrorReporter.ReportOperational("تعذر تحميل بيانات البيع السريع", ex, "تعذر تحميل دليل الأصناف. لم يتم تنفيذ أي بيع.");
                }
            }
            finally
            {
                if (Object.ReferenceEquals(_lookupCancellation, cancellation)) _lookupCancellation = null;
                cancellation.Dispose();
            }
        }

        private void LoadSelectors(QuickSaleLookupSnapshot snapshot)
        {
            var store = snapshot.Store ?? new JObject();
            var cashRows = snapshot.Accounts.Where(a => new[] { "cashbox", "bank", "wallet" }.Contains((string)a["category"] ?? String.Empty))
                .Select(a => new QuickSalePick((string)a["id"], (string)a["name"])).ToList();
            _cash.ItemsSource = cashRows;
            SelectPick(_cash, (string)store["defaultCashboxId"] ?? "ACC-CASH-MAIN");
            if (_cash.SelectedItem == null && _cash.Items.Count > 0) _cash.SelectedIndex = 0;

            var warehouseRows = snapshot.Warehouses.Select(w => new QuickSalePick((string)w["id"], (string)w["name"])).ToList();
            _warehouse.ItemsSource = warehouseRows;
            SelectPick(_warehouse, (string)store["defaultWarehouseId"] ?? "WH-MAIN");
            if (_warehouse.SelectedItem == null && _warehouse.Items.Count > 0) _warehouse.SelectedIndex = 0;
            _warehouse.SelectionChanged -= Warehouse_SelectionChanged;
            _warehouse.SelectionChanged += Warehouse_SelectionChanged;
        }

        private sealed class QuickSaleLookupSnapshot
        {
            public System.Collections.Generic.List<JObject> Products;
            public System.Collections.Generic.List<JObject> Accounts;
            public System.Collections.Generic.List<JObject> Warehouses;
            public JObject Store;
        }

        private static void SelectPick(ComboBox combo, string id)
        {
            var match = combo.Items.Cast<object>().OfType<QuickSalePick>().FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.Ordinal));
            if (match != null) combo.SelectedItem = match;
        }

        private void Search_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_lookupLoaded && _searchDebounceTimer != null)
            {
                _searchDebounceTimer.Stop();
                _searchDebounceTimer.Start();
            }
        }

        private void Warehouse_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_lookupLoaded)
            {
                RefreshProductPickCache();
                RefreshResults(_search.Text);
            }
        }

        private void RefreshProductPickCache()
        {
            var warehouseId = (_warehouse.SelectedItem as QuickSalePick)?.Id ?? "WH-MAIN";
            _productPickWarehouseId = warehouseId;
            var all = (System.Collections.Generic.IList<JObject>)_products;
            _productPickCache = _products.Select(p => new QuickSaleProductPick(p, all, warehouseId)).ToList();
        }

        private void RefreshResults(string query)
        {
            var text = (query ?? String.Empty).Trim();
            var warehouseId = (_warehouse.SelectedItem as QuickSalePick)?.Id ?? "WH-MAIN";
            if (!String.Equals(warehouseId, _productPickWarehouseId, StringComparison.Ordinal)) RefreshProductPickCache();
            var found = String.IsNullOrWhiteSpace(text) ? _productPickCache : _productPickCache.Where(p =>
                Contains(p.Name, text) || Contains(p.Barcode, text) || Contains(p.Code, text));
            var picks = found.ToList();
            _results.ItemsSource = picks;
            _results.SelectedIndex = -1;
            if (_results.Items.Count > 0 && !String.IsNullOrWhiteSpace(text)) _results.SelectedIndex = 0;
        }

        private static bool Contains(string source, string value)
        {
            return !String.IsNullOrWhiteSpace(source) && source.IndexOf(value, StringComparison.CurrentCultureIgnoreCase) >= 0;
        }

        private async void Search_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || _saving || _windowClosed) return;
            if (_searchDebounceTimer != null) _searchDebounceTimer.Stop();
            if (!_lookupLoaded) { e.Handled = true; return; }
            var raw = NormalizeCode(_search.Text);
            if (raw.Length == 0) return;
            var barcodeMatches = _products.Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") &&
                String.Equals(NormalizeCode((string)p["barcode"]), raw, StringComparison.OrdinalIgnoreCase)).ToList();
            var codeMatches = barcodeMatches.Count > 0 ? new System.Collections.Generic.List<JObject>() : _products.Where(p =>
                !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") &&
                String.Equals(NormalizeCode((string)p["code"]), raw, StringComparison.OrdinalIgnoreCase)).ToList();
            var exactMatches = barcodeMatches.Count > 0 ? barcodeMatches : codeMatches;
            JObject exact = exactMatches.Count == 1 ? exactMatches[0] : null;
            if (exactMatches.Count > 1)
            {
                var picker = new ProductBarcodePickerWindow(raw, exactMatches) { Owner = this };
                if (picker.ShowDialog() == true) exact = picker.SelectedProduct;
            }
            if (exact != null)
            {
                AddProduct(exact);
                e.Handled = true;
                return;
            }
            if (exactMatches.Count > 1)
            {
                e.Handled = true;
                return;
            }

            // Never turn an unknown USB/HID scan into the first visible search result.
            // Unknown barcodes can be registered through the same product editor as Android.
            var exactName = _products.FirstOrDefault(p => String.Equals(
                NormalizeSearchText((string)p["name"]), NormalizeSearchText(_search.Text), StringComparison.CurrentCultureIgnoreCase));
            if (exactName != null) AddProduct(exactName);
            else
            {
                var scan = _search.Text.Trim();
                var looksLikeCode = (scan.Length >= 5 && scan.All(Char.IsDigit)) ||
                    (scan.Length >= 5 && scan.Any(c => c == '-' || c == '_' || c == '/') && scan.All(c => Char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '/'));
                if (_results.Items.Count > 0 && !looksLikeCode)
                {
                    _results.Focus();
                    _results.SelectedIndex = 0;
                    MessageBox.Show("اختر الصنف الصحيح من قائمة النتائج ثم اضغط «إضافة المحدد»، أو انقر عليه مرتين لإضافته. لم تتم إضافة أي نتيجة تلقائياً.",
                        "البيع السريع", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else if (_canManageProducts && _canViewProductCost)
                {
                    var prompt = looksLikeCode
                        ? "هذا الباركود أو الكود غير مسجل. هل تريد إنشاء صنف جديد وربطه بهذا الرمز؟"
                        : "لم يتم العثور على الصنف. هل تريد إنشاء صنف جديد بالاسم المدخل؟";
                    if (MessageBox.Show(prompt, "إضافة صنف جديد", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                        await CreateProductFromQuickSaleAsync(scan, looksLikeCode);
                }
                else if (looksLikeCode)
                    MessageBox.Show("لم يتم العثور على باركود أو كود الصنف: " + scan + "\nلم تتم إضافة أي صنف. إنشاء صنف جديد يتطلب صلاحية إدارة الأصناف وعرض سعر التكلفة.",
                        "البيع السريع", MessageBoxButton.OK, MessageBoxImage.Warning);
                else MessageBox.Show("لم يتم العثور على الصنف. لم تتم إضافة أي بند إلى الفاتورة.",
                    "البيع السريع", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            e.Handled = true;
        }


        private async System.Threading.Tasks.Task CreateProductFromQuickSaleAsync(string typedValue, bool looksLikeCode)
        {
            if (_saving || _windowClosed || !IsLoaded) return;
            double quantity;
            if (!MoneyMath.TryParseDoubleInput(_qty.Text, out quantity) || quantity <= 0d || Double.IsNaN(quantity) || Double.IsInfinity(quantity))
            {
                MessageBox.Show("أدخل كمية صحيحة أكبر من صفر قبل إنشاء الصنف.", "البيع السريع", MessageBoxButton.OK, MessageBoxImage.Warning);
                _qty.Focus(); _qty.SelectAll(); return;
            }
            _saving = true;
            SetCreateBusy(true);
            try
            {
                var barcode = looksLikeCode ? typedValue : String.Empty;
                var name = looksLikeCode ? String.Empty : typedValue;
                var lookup = await System.Threading.Tasks.Task.Run(() => new
                {
                    Store = _workspace.ReadStore(),
                    Warehouses = _workspace.ReadCollection("warehouses"),
                    Products = _workspace.ReadCollection("products")
                });
                if (_windowClosed || !IsLoaded) return;
                var editor = new ProductEditorWindow(lookup.Store, name, 0d,
                    lookup.Warehouses, lookup.Products, barcode, _canViewProductCost) { Owner = this };
                var selectedWh = (_warehouse.SelectedItem as QuickSalePick)?.Id;
                editor.SetQuickSaleDefaults(quantity, selectedWh);
                if (_windowClosed || !IsLoaded) return;
                if (editor.ShowDialog() != true) { if (!_windowClosed && IsLoaded) { _search.Focus(); _search.SelectAll(); } return; }
                var purchaseCost = MoneyMath.D(editor.Product, "purchasePrice");
                if (purchaseCost <= 0d || Double.IsNaN(purchaseCost) || Double.IsInfinity(purchaseCost))
                    throw new InvalidOperationException("سعر الشراء مطلوب ويجب أن يكون أكبر من صفر لإنشاء صنف من البيع السريع.");
                if (MoneyMath.D(editor.Product, "salePrice") <= 0d)
                    editor.Product["salePrice"] = purchaseCost;
                await _workspace.SaveProductAsync(editor.Product, editor.SelectedWarehouseId, editor.RequestedQuantity,
                    false, false, false, _userName);
                if (_windowClosed || !IsLoaded) return;
                var productId = (string)editor.Product["id"];
                var saved = await System.Threading.Tasks.Task.Run(() => _workspace.ReadCollection("products").FirstOrDefault(p =>
                    String.Equals((string)p["id"], productId, StringComparison.Ordinal)));
                if (_windowClosed || !IsLoaded) return;
                if (saved == null) throw new InvalidOperationException("تم حفظ بيانات الصنف لكن تعذر قراءته من المخزن المحلي. لم تتم إضافته إلى سلة البيع.");
                _products.Add((JObject)saved.DeepClone());
                RefreshProductPickCache();
                AddProduct(saved);
            }
            catch (Exception ex)
            {
                ErrorReporter.Report("إضافة صنف جديد من البيع السريع", ex,
                    "لم تتم إضافة الصنف إلى الفاتورة. راجع بيانات الصنف والباركود والتكلفة والصلاحيات ثم أعد المحاولة.");
            }
            finally
            {
                _saving = false;
                SetCreateBusy(false);
            }
        }

        private void SetCreateBusy(bool busy)
        {
            var enabled = !busy && !_windowClosed && IsLoaded && _lookupLoaded;
            if (_search != null) _search.IsEnabled = enabled;
            if (_qty != null) _qty.IsEnabled = enabled;
            if (_results != null) _results.IsEnabled = enabled;
            if (_basket != null) _basket.IsEnabled = enabled;
            if (_cash != null) _cash.IsEnabled = enabled;
            if (_warehouse != null) _warehouse.IsEnabled = enabled;
            if (_save != null) _save.IsEnabled = enabled && _lines.Count > 0;
            if (_clearButton != null) _clearButton.IsEnabled = enabled;
            if (_closeButton != null) _closeButton.IsEnabled = !busy && !_windowClosed;
        }

        private static string NormalizeCode(string value)
        {
            if (String.IsNullOrEmpty(value)) return String.Empty;
            var normalized = value.Normalize(System.Text.NormalizationForm.FormKC).ToUpperInvariant();
            var result = new StringBuilder(normalized.Length);
            foreach (var c in normalized)
            {
                if (Char.IsWhiteSpace(c) || c == '\u200B' || c == '\u200C' || c == '\u200D' || c == '\uFEFF' || c == '\u2060') continue;
                if (c >= '\u0660' && c <= '\u0669') result.Append((char)('0' + c - '\u0660'));
                else if (c >= '\u06F0' && c <= '\u06F9') result.Append((char)('0' + c - '\u06F0'));
                else result.Append(c);
            }
            return result.ToString();
        }

        private static string NormalizeSearchText(string value)
        {
            return String.Join(" ", (value ?? String.Empty).Trim().Split(new[] { ' ', '\t', '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries));
        }

        private void AddSelectedProduct()
        {
            if (!_lookupLoaded || _saving || _windowClosed) return;
            var pick = _results.SelectedItem as QuickSaleProductPick;
            if (pick == null) return;
            var product = _products.FirstOrDefault(p => String.Equals((string)p["id"], pick.Id, StringComparison.Ordinal));
            if (product != null) AddProduct(product);
        }

        private void AddProduct(JObject product)
        {
            if (product == null || _saving || _windowClosed) return;
            double quantity;
            if (!MoneyMath.TryParseDoubleInput(_qty.Text, out quantity) || quantity <= 0 || Double.IsNaN(quantity) || Double.IsInfinity(quantity))
            {
                MessageBox.Show("أدخل كمية صحيحة أكبر من صفر.", "البيع السريع", MessageBoxButton.OK, MessageBoxImage.Warning);
                _qty.Focus(); _qty.SelectAll(); return;
            }
            var id = (string)product["id"] ?? String.Empty;
            if (String.IsNullOrWhiteSpace(id)) return;
            var price = MoneyMath.D(product, "salePrice");
            if (Double.IsNaN(price) || Double.IsInfinity(price) || price < 0d)
            {
                MessageBox.Show("سعر بيع الصنف غير صالح.", "البيع السريع", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var existing = _lines.FirstOrDefault(x =>
                String.Equals(x.ProductId, id, StringComparison.Ordinal) &&
                Math.Abs(x.Price - price) < 0.000001d &&
                Math.Abs(x.Discount) < 0.000001d);
            if (existing != null) existing.Quantity += quantity;
            else
            {
                var newLine = new QuickSaleLine(product, quantity, price);
                newLine.PropertyChanged += (s, e) => UpdateTotal();
                _lines.Add(newLine);
            }
            UpdateTotal();
            _qty.Text = "1";
            _search.Clear(); _search.Focus();
            try { Console.Beep(2600, 65); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
        }

        private void RemoveSelected()
        {
            if (_saving || _windowClosed) return;
            var selected = _basket.SelectedItem as QuickSaleLine;
            if (selected != null) _lines.Remove(selected);
            UpdateTotal();
        }

        private void UpdateTotal()
        {
            if (_total == null) return;
            var subtotal = _lines.Sum(x => x.LineTotal);
            var tax = (_taxRate > 0d && !_taxInclusive) ? (double)MoneyMath.Round(subtotal * _taxRate / 100d) : 0d;
            var grandTotal = subtotal + tax;
            if (tax > 0.005d)
                _total.Text = "الإجمالي: " + grandTotal.ToString("N2", CultureInfo.InvariantCulture) + " ر.ي (شامل ضريبة " + tax.ToString("N2", CultureInfo.InvariantCulture) + ")  •  الأصناف: " + _lines.Count.ToString(CultureInfo.InvariantCulture);
            else
                _total.Text = "الإجمالي: " + grandTotal.ToString("N2", CultureInfo.InvariantCulture) + " ر.ي  •  الأصناف: " + _lines.Count.ToString(CultureInfo.InvariantCulture);
        }

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (!_lookupLoaded || _saving) return;
            try
            {
                if (!_basket.CommitEdit(DataGridEditingUnit.Cell, true) || !_basket.CommitEdit(DataGridEditingUnit.Row, true))
                    throw new InvalidOperationException("يرجى تصحيح القيم غير الصالحة داخل سلة البيع قبل الحفظ.");
                if (_lines.Count == 0) throw new InvalidOperationException("أضف صنفاً واحداً على الأقل.");
                if (_lines.Any(x => x.Quantity <= 0 || x.Price < 0 || x.Discount < 0 || x.Discount > x.Quantity * x.Price ||
                    Double.IsNaN(x.Quantity) || Double.IsInfinity(x.Quantity) || Double.IsNaN(x.Price) || Double.IsInfinity(x.Price) ||
                    Double.IsNaN(x.Discount) || Double.IsInfinity(x.Discount)))
                    throw new InvalidOperationException("راجع الكميات والأسعار والخصومات في سلة البيع. لا يمكن أن يتجاوز خصم الصنف إجماليه.");
                var cash = _cash.SelectedItem as QuickSalePick;
                var warehouse = _warehouse.SelectedItem as QuickSalePick;
                if (cash == null || warehouse == null) throw new InvalidOperationException("تأكد من وجود صندوق نشط ومخزن نشط.");
                var costStore = _workspace.ReadStore() ?? new JObject();
                var items = new JArray(_lines.Select(line => new JObject
                {
                    ["productId"] = line.ProductId, ["name"] = line.Name, ["barcode"] = line.Barcode, ["unit"] = line.Unit,
                    ["qty"] = line.Quantity, ["price"] = line.Price, ["discount"] = line.Discount,
                    ["cost"] = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(line.Product, costStore, 0d)
                }));
                _saving = true; _save.IsEnabled = false;
                var result = await _workspace.AppendFloatingQuickSaleItemsAsync(items, _userName, cash.Id, warehouse.Id);
                if (_windowClosed || !IsLoaded) return;
                MessageBox.Show("تمت إضافة الأصناف إلى الفاتورة النقدية الموحدة لليوم " + ((string)result.Invoice["number"] ?? String.Empty) +
                    "، وإعادة ترحيل القيد والضريبة والمخزون بالتكلفة المحفوظة. إجمالي الفاتورة: " + MoneyMath.D(result.Invoice, "total").ToString("N2", CultureInfo.InvariantCulture) + " ر.ي.",
                    "تم البيع", MessageBoxButton.OK, MessageBoxImage.Information);
                _lines.Clear(); _qty.Text = "1"; _search.Focus();
                _lookupLoaded = false;
                await LoadLookupDataAsync();
                if (_windowClosed || !IsLoaded) return;
            }
            catch (Exception ex)
            {
                ErrorReporter.Report("تعذر حفظ البيع السريع", ex, "لم يتم تأكيد البيع. لم يُعرض نجاح العملية؛ راجع الصندوق والمخزن والكمية والمخزون ثم أعد المحاولة.");
            }
            finally { _saving = false; if (_save != null) _save.IsEnabled = true; }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { if (!_saving) Close(); e.Handled = true; }
            else if (e.Key == Key.Delete)
            {
                if (Keyboard.FocusedElement is TextBoxBase || _saving) return;
                RemoveSelected();
                e.Handled = true;
            }
            else if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && e.Key == Key.Enter)
            {
                if (!_saving) Save_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
        }

        private sealed class QuickSalePick
        {
            public string Id { get; private set; }
            public string Name { get; private set; }
            public QuickSalePick(string id, string name) { Id = id ?? String.Empty; Name = name ?? String.Empty; }
        }

        private sealed class QuickSaleProductPick
        {
            public string Id { get; private set; }
            public string Name { get; private set; }
            public string Barcode { get; private set; }
            public string Code { get; private set; }
            public string Display { get; private set; }
            public double AvailableQty { get; private set; }
            public QuickSaleProductPick(JObject product, System.Collections.Generic.IList<JObject> allProducts, string warehouseId)
            {
                Id = (string)product["id"] ?? String.Empty;
                var name = (string)product["name"] ?? String.Empty;
                var barcode = (string)product["barcode"] ?? String.Empty;
                Name = name;
                Barcode = barcode;
                Code = (string)product["code"] ?? String.Empty;
                var price = MoneyMath.D(product, "salePrice").ToString("N2", CultureInfo.InvariantCulture);
                AvailableQty = CompositeProductEngine.AvailableQuantity(product, allProducts, warehouseId);
                var unit = (string)product["unit"] ?? "حبة";
                Display = name + (barcode.Length == 0 ? String.Empty : "  •  " + barcode) + "  •  " + price + "  |  المتوفر: " + AvailableQty.ToString("0.###", CultureInfo.InvariantCulture) + " " + unit;
            }
        }

        private sealed class QuickSaleLine : INotifyPropertyChanged
        {
            private double _quantity;
            private double _price;
            public JObject Product { get; private set; }
            public string ProductId { get; private set; }
            public string Name { get; private set; }
            public string Barcode { get; private set; }
            public string Unit { get; private set; }
            private double _discount;
            public double Quantity { get { return _quantity; } set { _quantity = value; Notify("Quantity"); Notify("LineTotal"); } }
            public double Price { get { return _price; } set { _price = value; Notify("Price"); Notify("LineTotal"); } }
            public double Discount { get { return _discount; } set { _discount = value; Notify("Discount"); Notify("LineTotal"); } }
            public double LineTotal { get { return Math.Max(0d, Quantity * Price - Discount); } }
            public event PropertyChangedEventHandler PropertyChanged;
            public QuickSaleLine(JObject product, double quantity, double price)
            {
                Product = (JObject)product.DeepClone(); ProductId = (string)product["id"] ?? String.Empty;
                Name = (string)product["name"] ?? String.Empty; Barcode = (string)product["barcode"] ?? String.Empty;
                Unit = (string)product["unit"] ?? "حبة"; _quantity = quantity; _price = price; _discount = 0d;
            }
            private void Notify(string name) { var handler = PropertyChanged; if (handler != null) handler(this, new PropertyChangedEventArgs(name)); }
        }
    }
}
