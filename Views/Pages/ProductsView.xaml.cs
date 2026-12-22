using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Rashidi.Accountant.Windows.Models;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class ProductsView : UserControl, IWorkspaceRecordsPage
    {
        private ICollectionView _view;
        private ObservableCollection<CloudRow> _rows;
        private List<Newtonsoft.Json.Linq.JObject> _products = new List<Newtonsoft.Json.Linq.JObject>();
        private readonly Dictionary<string, Newtonsoft.Json.Linq.JObject> _productById = new Dictionary<string, Newtonsoft.Json.Linq.JObject>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _warehouseNames = new Dictionary<string, string>(StringComparer.Ordinal);
        private bool _initializing;
        private bool _showArchived;
        private bool _canSeeCost;
        private bool _canManageProducts;
        private bool _canAdjustStock;
        private bool _canExportPdf;
        private bool _focusMode;
        private DispatcherTimer _searchDebounceTimer;
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public bool ShowArchived { get { return _showArchived; } }
        public CloudRow SelectedProduct { get { return gridRecords.SelectedItem as CloudRow; } }
        public string SelectedWarehouseId { get { return SelectedValue(cmbWarehouse, "WH-MAIN"); } }
        public bool CanSeeCost { get { return _canSeeCost; } }
        public string SummaryText { get { return String.Join(" • ", new[] { txtProductSummary.Text, _canSeeCost ? txtProductValue.Text : String.Empty, txtProductSaleValue.Text }.Where(x => !String.IsNullOrWhiteSpace(x))); } }
        public List<CloudRow> GetVisibleRows() { return _view == null ? new List<CloudRow>() : _view.Cast<object>().OfType<CloudRow>().ToList(); }
        public event EventHandler CreateProductRequested;
        public event EventHandler CreateCompositeRequested;
        public event EventHandler EditProductRequested;
        public event EventHandler ManageWarehousesRequested;
        public event EventHandler ManageCategoriesRequested;
        public event EventHandler MovementRequested;
        public event EventHandler StockAdjustmentRequested;
        public event EventHandler WarehouseTransferRequested;
        public event EventHandler<string> BarcodeScanned;
        public event EventHandler ArchivedModeChanged;
        public event EventHandler ArchiveProductRequested;
        public event EventHandler DeleteProductRequested;
        public event EventHandler RestoreProductRequested;
        public event EventHandler ExportRequested;

        public ProductsView()
        {
            InitializeComponent();
            _initializing = true;
            cmbCategory.Items.Add(new FilterChoice("ALL", "كل الفئات")); cmbCategory.SelectedIndex = 0;
            cmbWarehouse.Items.Add(new FilterChoice("ALL", "كل المخازن")); cmbWarehouse.SelectedIndex = 0;
            cmbStockState.Items.Add(new FilterChoice("all", "كل الحالات"));
            cmbStockState.Items.Add(new FilterChoice("available", "متوفر"));
            cmbStockState.Items.Add(new FilterChoice("low", "منخفض المخزون"));
            cmbStockState.Items.Add(new FilterChoice("out", "نفد المخزون"));
            cmbStockState.SelectedIndex = 0;
            cmbSort.Items.Add(new FilterChoice("name", "الاسم"));
            cmbSort.Items.Add(new FilterChoice("qty_desc", "الأكثر كمية"));
            cmbSort.Items.Add(new FilterChoice("qty_asc", "الأقل كمية"));
            cmbSort.Items.Add(new FilterChoice("sale_desc", "الأعلى سعراً"));
            cmbSort.SelectedIndex = 0;
            _initializing = false;
            _searchDebounceTimer = new DispatcherTimer(DispatcherPriority.Background);
            _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(180);
            _searchDebounceTimer.Tick += (s, e) => { _searchDebounceTimer.Stop(); RefreshFilters(); };
            Unloaded += (s, e) => _searchDebounceTimer.Stop();
        }

        public void AttachRows(ObservableCollection<CloudRow> rows)
        {
            _rows = rows;
            _view = rows == null ? null : CollectionViewSource.GetDefaultView(rows);
            if (_view != null) _view.Filter = FilterRow;
            gridRecords.ItemsSource = _view;
            RefreshViewSort();
        }

        public void SetProductContext(IEnumerable<Newtonsoft.Json.Linq.JObject> products)
        {
            _products = (products ?? Enumerable.Empty<Newtonsoft.Json.Linq.JObject>()).Where(x => x != null).ToList();
            _productById.Clear();
            foreach (var product in _products)
            {
                var id = (string)product["id"];
                if (!String.IsNullOrWhiteSpace(id) && !_productById.ContainsKey(id)) _productById.Add(id, product);
            }
            // The caller refreshes once after both the rows and composite context are installed.

        }

        public void SetFilterOptions(IEnumerable<string> categories, IEnumerable<KeyValuePair<string, string>> warehouses)
        {
            var categoryValue = SelectedValue(cmbCategory, "ALL");
            var warehouseValue = SelectedValue(cmbWarehouse, "ALL");
            _initializing = true;
            cmbCategory.Items.Clear(); cmbCategory.Items.Add(new FilterChoice("ALL", "كل الفئات"));
            foreach (var category in (categories ?? Enumerable.Empty<string>()).Where(x => !String.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase))
                cmbCategory.Items.Add(new FilterChoice(category, category));
            SelectChoice(cmbCategory, categoryValue);
            cmbWarehouse.Items.Clear(); cmbWarehouse.Items.Add(new FilterChoice("ALL", "كل المخازن"));
            _warehouseNames.Clear();
            foreach (var item in warehouses ?? Enumerable.Empty<KeyValuePair<string, string>>())
            {
                if (!String.IsNullOrWhiteSpace(item.Key)) _warehouseNames[item.Key] = item.Value ?? item.Key;
                cmbWarehouse.Items.Add(new FilterChoice(item.Key, item.Value));
            }
            SelectChoice(cmbWarehouse, warehouseValue);
            _initializing = false;
            RefreshFilters();
        }

        public void SetPermissions(bool canManageProducts, bool canSeeCost, bool canAdjustStock, bool canExportPdf = true)
        {
            _canSeeCost = canSeeCost;
            _canManageProducts = canManageProducts;
            _canAdjustStock = canAdjustStock;
            _canExportPdf = canExportPdf;
            btnExportPdf.IsEnabled = canExportPdf;
            colCost.Visibility = canSeeCost ? Visibility.Visible : Visibility.Collapsed;
            btnNewProduct.IsEnabled = canManageProducts && !_showArchived;
            btnNewComposite.IsEnabled = canManageProducts && !_showArchived;
            btnEditProduct.IsEnabled = false;
            btnCategories.IsEnabled = canManageProducts;
            btnWarehouses.IsEnabled = canManageProducts;
            btnTransfer.IsEnabled = canManageProducts;
            btnAdjust.IsEnabled = canAdjustStock;
            btnArchiveSelected.IsEnabled = canManageProducts;
            btnDeleteProduct.IsEnabled = canManageProducts;
            btnRestoreSelected.IsEnabled = canManageProducts;
            btnMovement.IsEnabled = true;
        }

        public void SetSearchText(string value)
        {
            var prevInit = _initializing;
            _initializing = true;
            try
            {
                if (cmbCategory.Items.Count > 0) cmbCategory.SelectedIndex = 0;
                if (cmbWarehouse.Items.Count > 0) cmbWarehouse.SelectedIndex = 0;
                if (cmbStockState.Items.Count > 0) cmbStockState.SelectedIndex = 0;
                txtSearch.Text = value ?? String.Empty;
                txtSearch.CaretIndex = txtSearch.Text.Length;
            }
            finally
            {
                _initializing = prevInit;
            }
            if (_searchDebounceTimer != null) _searchDebounceTimer.Stop();
            RefreshFilters();
        }

        public void RefreshFilters()
        {
            // Base-stock rows are already prepared by the background loader for ALL.
            // Only composite rows need recalculation in that mode; avoid touching every
            // ordinary row on the UI thread whenever the page first opens.
            UpdateWarehouseQuantityDisplay();
            if (_view != null) _view.Refresh();
            UpdateSummary();
        }

        private bool FilterRow(object value)
        {
            var row = value as CloudRow;
            if (row == null) return false;
            var query = (txtSearch.Text ?? String.Empty).Trim();
            if (query.Length > 0 && (row.SearchIndex ?? String.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) return false;
            var category = SelectedValue(cmbCategory, "ALL");
            if (category != "ALL" && !String.Equals(row.Category, category, StringComparison.OrdinalIgnoreCase)) return false;
            var warehouse = SelectedValue(cmbWarehouse, "ALL");
            if (warehouse != "ALL" && !ExistsInWarehouse(row, warehouse)) return false;
            var state = SelectedValue(cmbStockState, "all");
            var qty = row.QuantityValue;
            if (state == "available" && qty <= 0.000001d) return false;
            if (state == "low" && !(qty > 0.000001d && qty <= Parse(row.MinStock))) return false;
            if (state == "out" && qty > 0.000001d) return false;
            var isArchivedOrDeleted = String.Equals(row.Status, "مؤرشف", StringComparison.Ordinal) || String.Equals(row.Status, "محذوف", StringComparison.Ordinal);
            if (_showArchived && !isArchivedOrDeleted) return false;
            if (!_showArchived && isArchivedOrDeleted) return false;
            return true;
        }

        private bool ExistsInWarehouse(CloudRow row, string warehouseId)
        {
            if (row == null) return false;
            if (row.IsComposite) return true;
            if (!row.HasWarehouseQtyMap) return String.Equals(warehouseId, "WH-MAIN", StringComparison.Ordinal);
            return row.WarehouseQuantities != null && row.WarehouseQuantities.ContainsKey(warehouseId);
        }

        private double QuantityForWarehouse(CloudRow row, string warehouseId)
        {
            if (row == null) return 0d;
            var scope = String.IsNullOrEmpty(warehouseId) ? "ALL" : warehouseId;
            if (row.IsComposite)
            {
                Newtonsoft.Json.Linq.JObject composite;
                return _productById.TryGetValue(row.Id ?? String.Empty, out composite)
                    ? CompositeAvailableQuantity(composite, scope) : 0d;
            }
            if (String.Equals(scope, "ALL", StringComparison.OrdinalIgnoreCase)) return row.CurrentQtyValue;
            double quantity;
            if (row.WarehouseQuantities != null && row.WarehouseQuantities.TryGetValue(scope, out quantity)) return quantity;
            return !row.HasWarehouseQtyMap && String.Equals(scope, "WH-MAIN", StringComparison.Ordinal) ? row.CurrentQtyValue : 0d;
        }

        // Same stock rule as CompositeProductEngine, but component lookup is O(1) by id.
        // The old implementation repeatedly scanned the complete products list for every
        // component while WPF was filtering every visible row.
        private double CompositeAvailableQuantity(Newtonsoft.Json.Linq.JObject product, string warehouseId)
        {
            if (product == null || MoneyMath.B(product, "isDeleted") || MoneyMath.B(product, "isArchived")) return 0d;
            var components = product["compositeComponents"] as Newtonsoft.Json.Linq.JArray;
            if (components == null || components.Count == 0) return 0d;
            var possible = Double.MaxValue;
            foreach (var component in components.OfType<Newtonsoft.Json.Linq.JObject>())
            {
                var id = (string)component["productId"] ?? String.Empty;
                var required = MoneyMath.D(component, "quantity");
                Newtonsoft.Json.Linq.JObject baseProduct;
                if (id.Length == 0 || required <= 0d || Double.IsNaN(required) || Double.IsInfinity(required) ||
                    !_productById.TryGetValue(id, out baseProduct) || MoneyMath.B(baseProduct, "isDeleted") ||
                    MoneyMath.B(baseProduct, "isArchived") || MoneyMath.B(baseProduct, "isComposite")) return 0d;
                double stock;
                if (String.Equals(warehouseId, "ALL", StringComparison.OrdinalIgnoreCase))
                    stock = Math.Max(0d, MoneyMath.D(baseProduct, "currentQty"));
                else
                {
                    var map = baseProduct["warehouseQty"] as Newtonsoft.Json.Linq.JObject;
                    var hasMap = map != null && map.Properties().Any(x => x.Value != null && x.Value.Type != Newtonsoft.Json.Linq.JTokenType.Null);
                    stock = hasMap
                        ? (map[warehouseId] == null ? 0d : Math.Max(0d, MoneyMath.Safe(map[warehouseId])))
                        : String.Equals(warehouseId, "WH-MAIN", StringComparison.Ordinal)
                            ? Math.Max(0d, MoneyMath.D(baseProduct, "currentQty")) : 0d;
                }
                possible = Math.Min(possible, Math.Floor((stock + 1e-9d) / required));
            }
            return possible == Double.MaxValue ? 0d : possible;
        }

        private void UpdateWarehouseQuantityDisplay()
        {
            if (_rows == null) return;
            var warehouse = SelectedValue(cmbWarehouse, "ALL");
            foreach (var row in _rows)
            {
                var quantity = QuantityForWarehouse(row, warehouse);
                row.QuantityValue = quantity;
                row.Quantity = quantity.ToString("N2", CultureInfo.InvariantCulture);
                var state = quantity <= 0.000001d ? "نفد المخزون" : quantity <= Parse(row.MinStock) ? "منخفض المخزون" : "متوفر";
                if (!_showArchived && !String.Equals(row.Status, "مؤرشف", StringComparison.Ordinal) && !String.Equals(row.Status, "محذوف", StringComparison.Ordinal))
                    row.Status = row.IsComposite ? "صنف مركب • متاح: " + quantity.ToString("0.##", CultureInfo.InvariantCulture) : state;
                if (warehouse == "ALL")
                {
                    var occupied = row.OccupiedWarehouseIds;
                    if (occupied == null || occupied.Count == 0) row.Warehouse = "المخزن الرئيسي";
                    else if (occupied.Count == 1) row.Warehouse = _warehouseNames.ContainsKey(occupied[0]) ? _warehouseNames[occupied[0]] : occupied[0];
                    else row.Warehouse = "عدة مخازن";
                }
                else row.Warehouse = _warehouseNames.ContainsKey(warehouse) ? _warehouseNames[warehouse] : warehouse;
            }
        }

        private void RefreshViewSort()
        {
            if (_view == null) return;
            var sort = SelectedValue(cmbSort, "name");
            _view.SortDescriptions.Clear();
            if (sort == "qty_desc") _view.SortDescriptions.Add(new SortDescription("QuantityValue", ListSortDirection.Descending));
            else if (sort == "qty_asc") _view.SortDescriptions.Add(new SortDescription("QuantityValue", ListSortDirection.Ascending));
            else if (sort == "sale_desc") _view.SortDescriptions.Add(new SortDescription("SalePriceValue", ListSortDirection.Descending));
            else _view.SortDescriptions.Add(new SortDescription("Name", ListSortDirection.Ascending));
        }

        private void UpdateSummary()
        {
            var displayedCount = 0;
            var stockQuantity = 0d;
            var costValue = 0d;
            var retailValue = 0d;
            if (_view != null)
            {
                foreach (var value in _view)
                {
                    var row = value as CloudRow;
                    if (row == null) continue;
                    displayedCount++;
                    if (IsCompositeRow(row)) continue;
                    var quantity = row.QuantityValue;
                    stockQuantity += quantity;
                    costValue += row.CostValue * quantity;
                    retailValue += row.SalePriceValue * quantity;
                }
            }
            if (_showArchived)
            {
                var archivedCount = _view == null ? 0 : _view.Cast<object>().OfType<CloudRow>().Count(r => String.Equals(r.Status, "مؤرشف", StringComparison.Ordinal));
                var deletedCount = _view == null ? 0 : _view.Cast<object>().OfType<CloudRow>().Count(r => String.Equals(r.Status, "محذوف", StringComparison.Ordinal));
                txtProductSummary.Text = "السجلات المعروضة: " + displayedCount.ToString("N0", CultureInfo.InvariantCulture) +
                    "   •   مؤرشف: " + archivedCount.ToString("N0", CultureInfo.InvariantCulture) +
                    "   •   محذوف: " + deletedCount.ToString("N0", CultureInfo.InvariantCulture) +
                    "   •   الكميات المسجلة: " + stockQuantity.ToString("N2", CultureInfo.InvariantCulture);
                txtProductValue.Text = _canSeeCost ? "قيمة الأصناف المؤرشفة/المحذوفة بالتكلفة المسجلة: " + costValue.ToString("N2", CultureInfo.InvariantCulture) : "قيمة التكلفة مخفية حسب الصلاحية";
                txtProductSaleValue.Text = "قيمة الأصناف المعروضة بسعر البيع المسجل: " + retailValue.ToString("N2", CultureInfo.InvariantCulture);
            }
            else
            {
                txtProductSummary.Text = "الأصناف المعروضة: " + displayedCount.ToString("N0", CultureInfo.InvariantCulture) +
                    "   •   مجموع الكميات المخزنية الفعلية: " + stockQuantity.ToString("N2", CultureInfo.InvariantCulture);
                txtProductValue.Text = _canSeeCost ? "قيمة المخزون بالتكلفة: " + costValue.ToString("N2", CultureInfo.InvariantCulture) : "قيمة التكلفة مخفية حسب الصلاحية";
                txtProductSaleValue.Text = "قيمة المخزون بسعر البيع: " + retailValue.ToString("N2", CultureInfo.InvariantCulture);
            }
            btnShowArchived.Content = _showArchived ? "عرض الأصناف النشطة" : "عرض المؤرشف والمحذوف";
            btnArchiveSelected.Visibility = _showArchived ? Visibility.Collapsed : Visibility.Visible;
            btnDeleteProduct.Visibility = _showArchived ? Visibility.Collapsed : Visibility.Visible;
            btnRestoreSelected.Visibility = _showArchived ? Visibility.Visible : Visibility.Collapsed;
            btnNewProduct.IsEnabled = !_showArchived && _canManageProducts;
            btnNewComposite.IsEnabled = !_showArchived && _canManageProducts;
            btnAdjust.IsEnabled = SelectedProduct != null && !_showArchived && _canAdjustStock;
            btnEditProduct.IsEnabled = SelectedProduct != null && !_showArchived && _canManageProducts;
            btnMovement.IsEnabled = SelectedProduct != null;
            btnArchiveSelected.IsEnabled = SelectedProduct != null && !_showArchived && _canManageProducts;
            btnDeleteProduct.IsEnabled = SelectedProduct != null && !_showArchived && _canManageProducts;
            btnRestoreSelected.IsEnabled = SelectedProduct != null && _showArchived && _canManageProducts;
        }


        private static bool IsCompositeRow(CloudRow row)
        {
            return row != null && row.IsComposite;
        }

        private void Filter_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            if (ReferenceEquals(sender, txtSearch))
            {
                _searchDebounceTimer.Stop();
                _searchDebounceTimer.Start();
                return;
            }
            RefreshViewSort();
            RefreshFilters();
        }
        private void CreateProduct_Click(object sender, RoutedEventArgs e) { var h = CreateProductRequested; if (h != null) h(this, EventArgs.Empty); }
        private void CreateComposite_Click(object sender, RoutedEventArgs e) { var h = CreateCompositeRequested; if (h != null) h(this, EventArgs.Empty); }
        private void EditProduct_Click(object sender, RoutedEventArgs e) { if (!_canManageProducts || _showArchived || SelectedProduct == null) return; var h = EditProductRequested; if (h != null) h(this, EventArgs.Empty); }
        private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var selected = SelectedProduct != null;
            btnEditProduct.IsEnabled = selected && _canManageProducts && !_showArchived;
            btnMovement.IsEnabled = selected;
            btnAdjust.IsEnabled = selected && _canAdjustStock && !_showArchived;
            btnArchiveSelected.IsEnabled = selected && _canManageProducts && !_showArchived;
            btnDeleteProduct.IsEnabled = selected && _canManageProducts && !_showArchived;
            btnRestoreSelected.IsEnabled = selected && _canManageProducts && _showArchived;
        }
        private void Grid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (SelectedProduct == null || !_canManageProducts || _showArchived) return;
            var h = EditProductRequested; if (h != null) h(this, EventArgs.Empty);
        }
        private void Warehouses_Click(object sender, RoutedEventArgs e) { var h = ManageWarehousesRequested; if (h != null) h(this, EventArgs.Empty); }
        private void Categories_Click(object sender, RoutedEventArgs e) { var h = ManageCategoriesRequested; if (h != null) h(this, EventArgs.Empty); }
        private void Movement_Click(object sender, RoutedEventArgs e) { var h = MovementRequested; if (h != null) h(this, EventArgs.Empty); }
        private void Adjustment_Click(object sender, RoutedEventArgs e) { var h = StockAdjustmentRequested; if (h != null) h(this, EventArgs.Empty); }
        private void Transfer_Click(object sender, RoutedEventArgs e) { var h = WarehouseTransferRequested; if (h != null) h(this, EventArgs.Empty); }
        private void Archived_Click(object sender, RoutedEventArgs e)
        {
            _showArchived = !_showArchived;
            btnShowArchived.Content = _showArchived ? "عرض الأصناف النشطة" : "عرض المؤرشف والمحذوف";
            RefreshFilters();
            var h = ArchivedModeChanged; if (h != null) h(this, EventArgs.Empty);
        }
        private void Archive_Click(object sender, RoutedEventArgs e) { var h = ArchiveProductRequested; if (h != null) h(this, EventArgs.Empty); }
        private void Delete_Click(object sender, RoutedEventArgs e) { var h = DeleteProductRequested; if (h != null) h(this, EventArgs.Empty); }
        private void Restore_Click(object sender, RoutedEventArgs e) { var h = RestoreProductRequested; if (h != null) h(this, EventArgs.Empty); }
        private void BarcodeLookup_Click(object sender, RoutedEventArgs e) { RaiseBarcode(); }
        private void ExportPdf_Click(object sender, RoutedEventArgs e)
        {
            if (!_canExportPdf) { MessageBox.Show("لا تملك صلاحية تصدير دليل المنتجات إلى PDF.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            var handler = ExportRequested; if (handler != null) handler(this, EventArgs.Empty);
        }
        public void ResetFocusModeUi()
        {
            _focusMode = false;
            if (btnFocusMode != null) btnFocusMode.Content = " ملء الشاشة";
        }
        private void FullScreen_Click(object sender, RoutedEventArgs e)
        {
            _focusMode = !_focusMode;
            var main = Window.GetWindow(this) as MainWindow;
            if (main != null) main.SetWorkspaceFocusMode(_focusMode);
            btnFocusMode.Content = _focusMode ? "استعادة الشريط" : " ملء الشاشة";
        }
        private void BarcodeScanner_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { RaiseBarcode(); e.Handled = true; } }
        private void RaiseBarcode()
        {
            var code = (txtBarcodeScanner.Text ?? String.Empty).Trim();
            if (code.Length == 0) return;
            txtBarcodeScanner.Clear();
            var h = BarcodeScanned; if (h != null) h(this, code);
        }

        private static string SelectedValue(ComboBox combo, string fallback)
        {
            var choice = combo == null ? null : combo.SelectedItem as FilterChoice;
            return choice == null ? fallback : choice.Value;
        }
        private static void SelectChoice(ComboBox combo, string value)
        {
            var match = combo.Items.OfType<FilterChoice>().FirstOrDefault(x => String.Equals(x.Value, value, StringComparison.Ordinal));
            combo.SelectedItem = match ?? combo.Items.OfType<FilterChoice>().FirstOrDefault();
        }
        private static double Parse(string value)
        {
            double number; return Double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out number) ? number : 0d;
        }
        private static IEnumerable<Button> FindButtons(DependencyObject root)
        {
            if (root == null) yield break;
            for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                var button = child as Button; if (button != null) yield return button;
                foreach (var nested in FindButtons(child)) yield return nested;
            }
        }
        private sealed class FilterChoice
        {
            public string Value { get; private set; }
            public string Label { get; private set; }
            public FilterChoice(string value, string label) { Value = value; Label = label; }
            public override string ToString() { return Label; }
        }
    }
}
