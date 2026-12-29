using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class StockAdjustmentWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly bool _canManageAccounts;
        private readonly bool _canViewCost;
        private readonly string _userName;
        private readonly List<JObject> _products;
        private readonly List<JObject> _warehouses;
        private readonly ObservableCollection<DraftLine> _draftRows;
        private JObject _store;
        private readonly string _initialProductId;
        private readonly string _initialWarehouseId;
        private bool _lookupLoaded;
        private bool _saving;
        private bool _closed;
        private bool _isSurplus;

        public StockAdjustmentWindow(AccountingWorkspaceService workspace, bool canManageAccounts, string userName,
            string initialProductId = null, string initialWarehouseId = null, bool canViewCost = true)
        {
            InitializeComponent();
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _canManageAccounts = canManageAccounts;
            _userName = userName ?? String.Empty;
            _canViewCost = canViewCost;
            _products = new List<JObject>();
            _warehouses = new List<JObject>();
            _draftRows = new ObservableCollection<DraftLine>();
            _store = new JObject();
            _initialProductId = initialProductId ?? String.Empty;
            _initialWarehouseId = initialWarehouseId ?? String.Empty;
            gridDraft.ItemsSource = _draftRows;
            cmbProduct.IsEnabled = false;
            cmbWarehouse.IsEnabled = false;
            txtProductSearch.IsEnabled = false;
            btnAddProduct.IsEnabled = false;
            btnSaveAdjustment.IsEnabled = false;

            if (!_canViewCost)
            {
                gridDraft.Columns[3].Visibility = Visibility.Collapsed;
                gridDraft.Columns[4].Visibility = Visibility.Collapsed;
            }
            gridDraft.Columns[3].IsReadOnly = true; // Deficit unit cost is always resolved by the accounting engine.

            cmbWarehouse.SelectionChanged += (s, e) => RefreshDraftWarehouseBalances();
            Closed += (s, e) => { _closed = true; };
            PreviewKeyDown += Window_PreviewKeyDown;
            Loaded += async (s, e) => await LoadLookupDataAsync();
            RefreshSummary();
        }

        private async Task LoadLookupDataAsync()
        {
            try
            {
                var snapshot = await Task.Run(() => new
                {
                    Products = _workspace.ReadCollection("products")
                        .Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isComposite"))
                        .ToList(),
                    Warehouses = _workspace.ReadCollection("warehouses")
                        .Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived"))
                        .ToList(),
                    Store = _workspace.ReadStore()
                });
                if (_closed || !IsLoaded) return;

                _products.Clear();
                _products.AddRange(snapshot.Products);
                _warehouses.Clear();
                _warehouses.AddRange(snapshot.Warehouses);
                _store = snapshot.Store ?? new JObject();

                var warehouseChoices = _warehouses.Select(x => new Choice
                {
                    Id = S(x, "id"),
                    Display = S(x, "name")
                }).Where(x => !String.IsNullOrWhiteSpace(x.Id)).ToList();
                if (warehouseChoices.Count == 0)
                    warehouseChoices.Add(new Choice { Id = "WH-MAIN", Display = "المخزن الرئيسي" });
                cmbWarehouse.ItemsSource = warehouseChoices;
                var defaultWarehouse = !String.IsNullOrWhiteSpace(_initialWarehouseId)
                    ? _initialWarehouseId
                    : (S(_store, "defaultWarehouseId", "WH-MAIN"));
                if (!warehouseChoices.Any(x => x.Id == defaultWarehouse)) defaultWarehouse = warehouseChoices[0].Id;
                cmbWarehouse.SelectedValue = defaultWarehouse;

                cmbWarehouse.IsEnabled = true;
                txtProductSearch.IsEnabled = true;
                cmbProduct.IsEnabled = true;
                btnAddProduct.IsEnabled = true;
                _lookupLoaded = true;
                RefreshProductChoices();
                if (!String.IsNullOrWhiteSpace(_initialProductId))
                {
                    var initial = _products.FirstOrDefault(x => S(x, "id") == _initialProductId);
                    if (initial != null)
                    {
                        txtProductSearch.Text = S(initial, "name");
                        RefreshProductChoices();
                        cmbProduct.SelectedValue = _initialProductId;
                    }
                }
                btnSaveAdjustment.IsEnabled = true;
                RefreshDraftWarehouseBalances();
                RefreshSummary();
            }
            catch (Exception ex)
            {
                ErrorReporter.ReportOperational("تعذر تحميل بيانات الجرد الجماعي", ex,
                    "تعذر تحميل بيانات الأصناف والمخازن. لم يتم تنفيذ أي تسوية.");
                btnSaveAdjustment.IsEnabled = false;
            }
        }

        private void RefreshProductChoices()
        {
            if (!_lookupLoaded && !IsLoaded) return;
            var query = txtProductSearch == null ? String.Empty : (txtProductSearch.Text ?? String.Empty).Trim();
            var matches = _products.Where(p =>
                String.IsNullOrWhiteSpace(query) ||
                S(p, "name").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                S(p, "barcode").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                S(p, "code").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            var choices = matches.Select(p => new Choice
            {
                Id = S(p, "id"),
                Display = S(p, "name") + " • " + S(p, "code", S(p, "barcode", S(p, "id")))
            }).ToList();
            var previous = cmbProduct.SelectedValue == null ? String.Empty : cmbProduct.SelectedValue.ToString();
            cmbProduct.ItemsSource = choices;
            if (!String.IsNullOrWhiteSpace(previous) && choices.Any(x => x.Id == previous))
                cmbProduct.SelectedValue = previous;
            else if (choices.Count > 0)
                cmbProduct.SelectedIndex = 0;
            else
                cmbProduct.SelectedIndex = -1;
        }

        private void ProductSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_lookupLoaded) RefreshProductChoices();
        }

        private void AddProduct_Click(object sender, RoutedEventArgs e)
        {
            if (!_lookupLoaded || _saving) return;
            var productId = cmbProduct.SelectedValue == null ? String.Empty : cmbProduct.SelectedValue.ToString();
            var product = _products.FirstOrDefault(x => S(x, "id") == productId);
            if (product == null)
            {
                MessageBox.Show("اختر صنفاً صحيحاً قبل الإضافة.", "الجرد المخزني", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var existingLine = _draftRows.FirstOrDefault(x => x.ProductId == productId);
            if (existingLine != null)
            {
                double existingQuantity;
                double existingCost;
                if (!existingLine.TryReadValues(out existingQuantity, out existingCost))
                {
                    MessageBox.Show("صحح الكمية والتكلفة في السطر الموجود قبل إضافة كمية أخرى لهذا الصنف.",
                        "الجرد المخزني", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                existingLine.QuantityInput = (existingQuantity + 1d).ToString("0.######", CultureInfo.InvariantCulture);
                gridDraft.SelectedItem = existingLine;
                gridDraft.ScrollIntoView(existingLine);
                RefreshSummary();
                return;
            }

            var unitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, _store, 0d);
            var line = new DraftLine
            {
                ProductId = productId,
                ProductName = S(product, "name"),
                CurrentQuantity = GetWarehouseQuantity(product, SelectedWarehouseId).ToString("0.###", CultureInfo.InvariantCulture),
                QuantityInput = "1",
                UnitCostInput = unitCost.ToString("0.######", CultureInfo.InvariantCulture)
            };
            line.PropertyChanged += DraftLine_PropertyChanged;
            _draftRows.Add(line);
            gridDraft.SelectedItem = line;
            gridDraft.ScrollIntoView(line);
            RefreshSummary();
        }

        private void DraftLine_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "QuantityInput" || e.PropertyName == "UnitCostInput")
                RefreshSummary();
        }

        private void RemoveDraft_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var productId = button == null || button.Tag == null ? String.Empty : button.Tag.ToString();
            var line = _draftRows.FirstOrDefault(x => x.ProductId == productId);
            if (line != null) _draftRows.Remove(line);
            RefreshSummary();
        }

        private void RefreshDraftWarehouseBalances()
        {
            if (_products.Count == 0 || _draftRows.Count == 0) return;
            var warehouseId = SelectedWarehouseId;
            foreach (var line in _draftRows)
            {
                var product = _products.FirstOrDefault(x => S(x, "id") == line.ProductId);
                if (product != null)
                    line.CurrentQuantity = GetWarehouseQuantity(product, warehouseId).ToString("0.###", CultureInfo.InvariantCulture);
            }
            RefreshSummary();
        }

        private void Mode_Changed(object sender, RoutedEventArgs e)
        {
            if (rbSurplus == null || rbDeficit == null) return;
            _isSurplus = rbSurplus.IsChecked == true;
            if (gridDraft != null && gridDraft.Columns.Count > 3)
                gridDraft.Columns[3].IsReadOnly = !_isSurplus;
            if (txtQuantityMode != null)
                txtQuantityMode.Text = _isSurplus ? "الكمية المراد إضافتها إلى كل صنف" : "الكمية المراد خصمها من كل صنف";
            RefreshSummary();
        }

        private void RefreshSummary()
        {
            if (txtTotalCount != null) txtTotalCount.Text = "عدد الأصناف: " + _draftRows.Count.ToString(CultureInfo.InvariantCulture);
            if (txtGrandTotal == null) return;
            if (!_canViewCost)
            {
                txtGrandTotal.Text = "أثر القيمة مخفي حسب الصلاحية؛ لن تظهر قيمة الجرد.";
                return;
            }
            var total = _draftRows.Sum(x =>
            {
                double quantity;
                double cost;
                return x.TryReadValues(out quantity, out cost) ? Math.Max(0d, quantity) * Math.Max(0d, cost) : 0d;
            });
            txtGrandTotal.Text = (_isSurplus ? "إجمالي قيمة الزيادة التقديرية: " : "إجمالي قيمة العجز التقديرية: ") +
                total.ToString("N2", CultureInfo.InvariantCulture);
        }

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_saving || _closed || !_lookupLoaded || !IsLoaded) return;
            gridDraft.CommitEdit(DataGridEditingUnit.Cell, true);
            gridDraft.CommitEdit(DataGridEditingUnit.Row, true);
            if (_draftRows.Count == 0)
            {
                MessageBox.Show("أضف صنفاً واحداً على الأقل قبل اعتماد الجرد.", "الجرد المخزني", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_draftRows.Any(x => !x.TryReadValues(out _, out _)))
            {
                MessageBox.Show("تأكد من إدخال كمية موجبة وتكلفة غير سالبة وصحيحة لكل صنف. يمكن استخدام الأرقام العربية أو الإنجليزية.", "الجرد المخزني", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var batch = _draftRows.Select(x =>
            {
                double quantity;
                double cost;
                x.TryReadValues(out quantity, out cost);
                return Tuple.Create(x.ProductId, quantity, cost);
            }).ToList();
            _saving = true;
            btnSaveAdjustment.IsEnabled = false;
            try
            {
                await _workspace.AdjustStockBatchAsync(_isSurplus, SelectedWarehouseId, batch,
                    txtReason.Text, _canManageAccounts, _userName);
                if (_closed || !IsLoaded) return;
                _saving = false;
                DialogResult = true;
            }
            catch (Exception ex)
            {
                ErrorReporter.Report("تعذر اعتماد الجرد الجماعي", ex,
                    "لم يتم حفظ أي صنف لأن اعتماد الدفعة لم يكتمل. راجع الكميات والأرصدة والصلاحيات ثم حاول مرة أخرى.");
            }
            finally
            {
                _saving = false;
                if (IsLoaded) btnSaveAdjustment.IsEnabled = _lookupLoaded;
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (_saving) { e.Handled = true; return; }
                Cancel_Click(this, new RoutedEventArgs());
            }
            else if (e.Key == Key.Enter && !_saving &&
                (txtProductSearch.IsKeyboardFocusWithin || cmbProduct.IsKeyboardFocusWithin))
            {
                AddProduct_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
        }

        private string SelectedWarehouseId
        {
            get { return cmbWarehouse.SelectedValue == null ? "WH-MAIN" : cmbWarehouse.SelectedValue.ToString(); }
        }

        private static double GetWarehouseQuantity(JObject product, string warehouseId)
        {
            var map = product == null ? null : product["warehouseQty"] as JObject;
            if (map == null || !map.Properties().Any())
                return warehouseId == "WH-MAIN" ? MoneyMath.D(product, "currentQty") : 0d;
            return MoneyMath.D(map, warehouseId);
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            if (_saving) return;
            if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = false;
            else Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_saving) { e.Cancel = true; return; }
            base.OnClosing(e);
        }

        private static bool IsFinite(double value)
        {
            return !Double.IsNaN(value) && !Double.IsInfinity(value);
        }

        private static string S(JObject o, string key, string fallback = "")
        {
            return o == null || o[key] == null || o[key].Type == JTokenType.Null ? fallback : o[key].ToString();
        }

        private sealed class Choice
        {
            public string Id { get; set; }
            public string Display { get; set; }
        }

        private sealed class DraftLine : INotifyPropertyChanged
        {
            private string _currentQuantity;
            private string _quantityInput;
            private string _unitCostInput;

            public string ProductId { get; set; }
            public string ProductName { get; set; }
            public string CurrentQuantity
            {
                get { return _currentQuantity; }
                set { if (_currentQuantity != value) { _currentQuantity = value; OnPropertyChanged("CurrentQuantity"); } }
            }
            public string QuantityInput
            {
                get { return _quantityInput; }
                set { if (_quantityInput != value) { _quantityInput = value; OnPropertyChanged("QuantityInput"); OnPropertyChanged("LineValue"); } }
            }
            public string UnitCostInput
            {
                get { return _unitCostInput; }
                set { if (_unitCostInput != value) { _unitCostInput = value; OnPropertyChanged("UnitCostInput"); OnPropertyChanged("LineValue"); } }
            }
            public bool TryReadValues(out double quantity, out double unitCost)
            {
                quantity = 0d;
                unitCost = 0d;
                return MoneyMath.TryParseDoubleInput(QuantityInput, out quantity) &&
                    MoneyMath.TryParseDoubleInput(UnitCostInput, out unitCost) &&
                    StockAdjustmentWindow.IsFinite(quantity) && quantity > 0d &&
                    StockAdjustmentWindow.IsFinite(unitCost) && unitCost >= 0d;
            }
            public string LineValue
            {
                get
                {
                    double quantity;
                    double unitCost;
                    var amount = TryReadValues(out quantity, out unitCost) ? quantity * unitCost : 0d;
                    return amount.ToString("N2", CultureInfo.InvariantCulture);
                }
            }
            public event PropertyChangedEventHandler PropertyChanged;
            private void OnPropertyChanged(string propertyName)
            {
                var handler = PropertyChanged;
                if (handler != null) handler(this, new PropertyChangedEventArgs(propertyName));
            }
        }
    }
}
