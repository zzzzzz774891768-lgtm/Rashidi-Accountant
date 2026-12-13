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
            RefreshFilters();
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
            if (cmbCategory.Items.Count > 0) cmbCategory.SelectedIndex = 0;
            if (cmbWarehouse.Items.Count > 0) cmbWarehouse.SelectedIndex = 0;
            if (cmbStockState.Items.Count > 0) cmbStockState.SelectedIndex = 0;
            txtSearch.Text = value ?? String.Empty;
            txtSearch.CaretIndex = txtSearch.Text.Length;
            RefreshFilters();
        }

        public void RefreshFilters()
        {
            UpdateWarehouseQuantityDisplay();
            if (_view != null) _view.Refresh();
            UpdateSummary();
        }

        private bool FilterRow(object value)
        {
            var row = value as CloudRow;
            if (row == null) return false;
            var query = (txtSearch.Text ?? String.Empty).Trim();
            if (query.Length > 0 && String.Join(" ", row.Name, row.Code, row.Barcode, row.Category, row.Reference).IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) return false;
            var category = SelectedValue(cmbCategory, "ALL");
            if (category != "ALL" && !String.Equals(row.Category, category, StringComparison.OrdinalIgnoreCase)) return false;
            var warehouse = SelectedValue(cmbWarehouse, "ALL");
            if (warehouse != "ALL" && !ExistsInWarehouse(row, warehouse)) return false;
            var state = SelectedValue(cmbStockState, "all");
            var qty = QuantityForWarehouse(row, warehouse);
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
            try
            {
                Newtonsoft.Json.Linq.JObject product;
                if (!_productById.TryGetValue(row.Id ?? String.Empty, out product)) product = Newtonsoft.Json.Linq.JObject.Parse(row.RawJson ?? "{}");
                if (MoneyMath.B(product, "isComposite")) return true;
                var map = product["warehouseQty"] as Newtonsoft.Json.Linq.JObject;
                if (map == null || map.Properties().Count() == 0) return String.Equals(warehouseId, "WH-MAIN", StringComparison.Ordinal);
                return map.Property(warehouseId) != null;
            }
            catch { return false; }
        }

        private double QuantityForWarehouse(CloudRow row, string warehouseId)
        {
            if (row == null) return 0d;
            try
            {
                Newtonsoft.Json.Linq.JObject product;
                if (!_productById.TryGetValue(row.Id ?? String.Empty, out product)) product = Newtonsoft.Json.Linq.JObject.Parse(row.RawJson ?? "{}");
                var scope = String.IsNullOrEmpty(warehouseId) ? "ALL" : warehouseId;
                if (MoneyMath.B(product, "isComposite"))
                    return CompositeProductEngine.AvailableQuantity(product, _products, scope);
                if (scope == "ALL") return MoneyMath.D(product, "currentQty");
                var map = product["warehouseQty"] as Newtonsoft.Json.Linq.JObject;
                if (map == null || map[scope] == null)
                    return scope == "WH-MAIN" ? MoneyMath.D(product, "currentQty") : 0d;
                return MoneyMath.Safe(map[scope]);
            }
            catch { return 0d; }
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
                var isComposite = false;
                Newtonsoft.Json.Linq.JObject productForRow;
                try { if (!_productById.TryGetValue(row.Id ?? String.Empty, out productForRow)) productForRow = Newtonsoft.Json.Linq.JObject.Parse(row.RawJson ?? "{}"); isComposite = MoneyMath.B(productForRow, "isComposite"); } catch { productForRow = null; }
                var state = quantity <= 0.000001d ? "نفد المخزون" : quantity <= Parse(row.MinStock) ? "منخفض المخزون" : "متوفر";
                if (!_showArchived) row.Status = isComposite ? "صنف مركب • متاح: " + quantity.ToString("0.##", CultureInfo.InvariantCulture) : state;
                if (warehouse == "ALL")
                {
                    try
                    {
                        Newtonsoft.Json.Linq.JObject product;
                        if (!_productById.TryGetValue(row.Id ?? String.Empty, out product)) product = Newtonsoft.Json.Linq.JObject.Parse(row.RawJson ?? "{}");
                        var map = product["warehouseQty"] as Newtonsoft.Json.Linq.JObject;
                        var occupied = map == null ? new List<string>() : map.Properties().Where(x => Math.Abs(MoneyMath.Safe(x.Value)) > 0.000001d).Select(x => x.Name).ToList();
                        if (occupied.Count == 0) row.Warehouse = "المخزن الرئيسي";
                        else if (occupied.Count == 1) row.Warehouse = _warehouseNames.ContainsKey(occupied[0]) ? _warehouseNames[occupied[0]] : occupied[0];
                        else row.Warehouse = "عدة مخازن";
                    }
                    catch { row.Warehouse = "غير محدد"; }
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
            var rows = _view == null ? new List<CloudRow>() : _view.Cast<object>().OfType<CloudRow>().ToList();
            var stockBearingRows = rows.Where(x => !IsCompositeRow(x)).ToList();
            txtProductSummary.Text = "الأصناف المعروضة: " + rows.Count.ToString("N0", CultureInfo.InvariantCulture) +
                "   •   مجموع الكميات المخزنية الفعلية: " + stockBearingRows.Sum(x => Parse(x.Quantity)).ToString("N2", CultureInfo.InvariantCulture);
            var costValue = stockBearingRows.Sum(x => Parse(x.Cost) * Parse(x.Quantity));
            var retailValue = stockBearingRows.Sum(x => Parse(x.SalePrice) * Parse(x.Quantity));
            txtProductValue.Text = _canSeeCost ? "قيمة المخزون بالتكلفة: " + costValue.ToString("N2", CultureInfo.InvariantCulture) : "قيمة التكلفة مخفية حسب الصلاحية";
            txtProductSaleValue.Text = "قيمة المخزون بسعر البيع: " + retailValue.ToString("N2", CultureInfo.InvariantCulture);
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
            try { return MoneyMath.B(Newtonsoft.Json.Linq.JObject.Parse(row.RawJson ?? "{}"), "isComposite"); }
            catch { return false; }
        }

        private void Filter_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            RefreshViewSort(); RefreshFilters();
        }
        private void CreateProduct_Click(object sender, RoutedEventArgs e) { var h = CreateProductRequested; if (h != null) h(this, EventArgs.Empty); }
        private void CreateComposite_Click(object sender, RoutedEventArgs e) { var h = CreateCompositeRequested; if (h != null) h(this, EventArgs.Empty); }
        private void EditProduct_Click(object sender, RoutedEventArgs e) { var h = EditProductRequested; if (h != null && SelectedProduct != null) h(this, EventArgs.Empty); }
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
