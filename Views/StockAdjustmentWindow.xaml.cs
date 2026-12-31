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
        private readonly ObservableCollection<FullAuditLine> _fullVisibleRows;
        private readonly List<FullAuditLine> _fullAllRows;
        private JObject _store;
        private readonly string _initialProductId;
        private readonly string _initialWarehouseId;
        private bool _lookupLoaded;
        private bool _saving;
        private bool _closed;
        private bool _isSurplus;
        private bool _isFullMode;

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
            _fullVisibleRows = new ObservableCollection<FullAuditLine>();
            _fullAllRows = new List<FullAuditLine>();
            _store = new JObject();
            _initialProductId = initialProductId ?? String.Empty;
            _initialWarehouseId = initialWarehouseId ?? String.Empty;
            gridDraft.ItemsSource = _draftRows;
            gridFull.ItemsSource = _fullVisibleRows;
            cmbProduct.IsEnabled = false;
            cmbWarehouse.IsEnabled = false;
            txtProductSearch.IsEnabled = false;
            btnAddProduct.IsEnabled = false;
            btnSaveAdjustment.IsEnabled = false;

            if (!_canViewCost)
            {
                gridDraft.Columns[3].Visibility = Visibility.Collapsed;
                gridDraft.Columns[4].Visibility = Visibility.Collapsed;
                gridFull.Columns[5].Visibility = Visibility.Collapsed;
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
                RebuildFullAuditRows();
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
                ErrorReporter.ReportOperational("تعذر تحميل بيانات الجرد", ex,
                    "تعذر تحميل بيانات الأصناف والمخازن. لم يتم تنفيذ أي تسوية.");
                btnSaveAdjustment.IsEnabled = false;
            }
        }

        private void RebuildFullAuditRows()
        {
            var previousInputs = _fullAllRows.ToDictionary(x => x.ProductId, x => x.ActualQuantityInput ?? String.Empty, StringComparer.Ordinal);
            foreach (var old in _fullAllRows) old.PropertyChanged -= FullAuditLine_PropertyChanged;
            _fullAllRows.Clear();
            var warehouseId = SelectedWarehouseId;
            foreach (var product in _products)
            {
                var id = S(product, "id");
                if (String.IsNullOrWhiteSpace(id)) continue;
                var line = new FullAuditLine(_canViewCost)
                {
                    ProductId = id,
                    ProductName = S(product, "name"),
                    Category = S(product, "category"),
                    Code = S(product, "code", S(product, "barcode")),
                    Barcode = S(product, "barcode"),
                    BookQuantity = GetWarehouseQuantity(product, warehouseId),
                    UnitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, _store, 0d),
                    ActualQuantityInput = previousInputs.ContainsKey(id) ? previousInputs[id] : String.Empty
                };
                line.PropertyChanged += FullAuditLine_PropertyChanged;
                _fullAllRows.Add(line);
            }
            ApplyFullFilterAndSort();
        }

        private void ApplyFullFilterAndSort()
        {
            if (gridFull == null) return;
            var query = txtFullFilter == null ? String.Empty : (txtFullFilter.Text ?? String.Empty).Trim();
            var sortTag = "name";
            if (cmbFullSort != null && cmbFullSort.SelectedItem is ComboBoxItem item && item.Tag != null)
                sortTag = item.Tag.ToString();

            var filtered = _fullAllRows.Where(line =>
                String.IsNullOrWhiteSpace(query) ||
                (line.ProductName ?? String.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (line.Category ?? String.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (line.Code ?? String.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (line.Barcode ?? String.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);

            filtered = sortTag == "category"
                ? filtered.OrderBy(x => x.Category ?? String.Empty, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => x.ProductName ?? String.Empty, StringComparer.CurrentCultureIgnoreCase)
                : filtered.OrderBy(x => x.ProductName ?? String.Empty, StringComparer.CurrentCultureIgnoreCase);

            _fullVisibleRows.Clear();
            foreach (var row in filtered) _fullVisibleRows.Add(row);
            RefreshSummary();
        }

        private void FullAuditLine_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "ActualQuantityInput")
                RefreshSummary();
        }

        private void EntryMode_Changed(object sender, RoutedEventArgs e)
        {
            if (rbModeFull == null || panelSingleBody == null || panelFullBody == null) return;
            _isFullMode = rbModeFull.IsChecked == true;
            panelSingleDirection.Visibility = _isFullMode ? Visibility.Collapsed : Visibility.Visible;
            panelSinglePicker.Visibility = _isFullMode ? Visibility.Collapsed : Visibility.Visible;
            panelSingleBody.Visibility = _isFullMode ? Visibility.Collapsed : Visibility.Visible;
            panelFullControls.Visibility = _isFullMode ? Visibility.Visible : Visibility.Collapsed;
            panelFullBody.Visibility = _isFullMode ? Visibility.Visible : Visibility.Collapsed;
            btnSaveAdjustment.Content = _isFullMode ? "اعتماد وحفظ الجرد الكامل" : "اعتماد وحفظ الدفعة";
            if (txtHeaderSubtitle != null)
            {
                txtHeaderSubtitle.Text = _isFullMode
                    ? "جرد كامل للمخزن: أدخل العدد الفعلي لأي صنف تغيّر رصيده، وسيحسب النظام الزيادة والعجز تلقائياً."
                    : "أضف الأصناف في دفعة واحدة؛ تُحفظ حركات كل صنف مع قيد محاسبي إجمالي واحد.";
            }
            if (_isFullMode && _lookupLoaded && _fullAllRows.Count == 0)
                RebuildFullAuditRows();
            RefreshSummary();
        }

        private void FullFilter_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_lookupLoaded) ApplyFullFilterAndSort();
        }

        private void FullSort_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_lookupLoaded) ApplyFullFilterAndSort();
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
            if (!_lookupLoaded || _saving || _isFullMode) return;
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
            if (_products.Count == 0) return;
            var warehouseId = SelectedWarehouseId;
            foreach (var line in _draftRows)
            {
                var product = _products.FirstOrDefault(x => S(x, "id") == line.ProductId);
                if (product != null)
                    line.CurrentQuantity = GetWarehouseQuantity(product, warehouseId).ToString("0.###", CultureInfo.InvariantCulture);
            }
            foreach (var fullLine in _fullAllRows)
            {
                var product = _products.FirstOrDefault(x => S(x, "id") == fullLine.ProductId);
                if (product != null)
                    fullLine.BookQuantity = GetWarehouseQuantity(product, warehouseId);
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
            if (_isFullMode)
            {
                if (txtFullSummaryCounts != null)
                {
                    var changedCount = _fullAllRows.Count(x => x.HasValidChange);
                    txtFullSummaryCounts.Text = "المعروض: " + _fullVisibleRows.Count.ToString(CultureInfo.InvariantCulture) +
                        " • المعدّل: " + changedCount.ToString(CultureInfo.InvariantCulture);
                }
                if (txtGrandTotal == null) return;
                var surplusLines = _fullAllRows.Where(x => x.HasValidChange && x.Diff > 1e-6).ToList();
                var deficitLines = _fullAllRows.Where(x => x.HasValidChange && x.Diff < -1e-6).ToList();
                if (!_canViewCost)
                {
                    txtGrandTotal.Text = "أصناف الزيادة: " + surplusLines.Count.ToString(CultureInfo.InvariantCulture) +
                        " • أصناف العجز: " + deficitLines.Count.ToString(CultureInfo.InvariantCulture) +
                        " (القيمة المالية مخفية حسب الصلاحية)";
                    return;
                }
                var surplusValue = surplusLines.Sum(x => x.Diff * x.UnitCost);
                var deficitValue = deficitLines.Sum(x => (-x.Diff) * x.UnitCost);
                var netValue = surplusValue - deficitValue;
                txtGrandTotal.Text = "زيادة: " + surplusLines.Count + " (" + surplusValue.ToString("N2", CultureInfo.InvariantCulture) +
                    ") • عجز: " + deficitLines.Count + " (" + deficitValue.ToString("N2", CultureInfo.InvariantCulture) +
                    ") • صافي الفرق: " + (netValue > 0 ? "+" : "") + netValue.ToString("N2", CultureInfo.InvariantCulture);
                return;
            }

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
            if (_isFullMode)
            {
                await SaveFullAuditAsync();
                return;
            }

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

        private async Task SaveFullAuditAsync()
        {
            gridFull.CommitEdit(DataGridEditingUnit.Cell, true);
            gridFull.CommitEdit(DataGridEditingUnit.Row, true);

            var invalidLine = _fullAllRows.FirstOrDefault(x => x.HasInvalidInput);
            if (invalidLine != null)
            {
                MessageBox.Show("العدد الفعلي المدخل للصنف «" + invalidLine.ProductName + "» غير صالح. أدخل رقماً صفرياً أو موجباً (أو اتركه فارغاً).",
                    "التسوية الكاملة", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var surplusBatch = _fullAllRows
                .Where(x => x.HasValidChange && x.Diff > 1e-6)
                .Select(x => Tuple.Create(x.ProductId, x.Diff, x.UnitCost))
                .ToList();
            var deficitBatch = _fullAllRows
                .Where(x => x.HasValidChange && x.Diff < -1e-6)
                .Select(x => Tuple.Create(x.ProductId, -x.Diff, x.UnitCost))
                .ToList();

            if (surplusBatch.Count == 0 && deficitBatch.Count == 0)
            {
                MessageBox.Show("لم تتغير كمية أي صنف بعد. عدّل العدد الفعلي أمام الأصناف التي فيها زيادة أو عجز ثم اضغط حفظ.",
                    "التسوية الكاملة", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var confirmText = "سيتم اعتماد التسوية الكاملة للمخزن المحدد:\n" +
                "• أصناف الزيادة: " + surplusBatch.Count.ToString(CultureInfo.InvariantCulture) + "\n" +
                "• أصناف العجز: " + deficitBatch.Count.ToString(CultureInfo.InvariantCulture) + "\n\nهل تريد المتابعة وحفظ الجرد؟";
            if (MessageBox.Show(confirmText, "تأكيد التسوية الكاملة", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            var noteBase = String.IsNullOrWhiteSpace(txtReason.Text) ? "جرد وتسوية كاملة" : ("جرد شامل — " + txtReason.Text.Trim());
            var warehouseId = SelectedWarehouseId;
            _saving = true;
            btnSaveAdjustment.IsEnabled = false;
            try
            {
                if (surplusBatch.Count > 0)
                {
                    await _workspace.AdjustStockBatchAsync(true, warehouseId, surplusBatch, noteBase + " (زيادة)", _canManageAccounts, _userName);
                    // الزيادة حُفظت: امسح مدخلاتها حتى لا تتكرر إن فشل حفظ العجز وأعاد المستخدم المحاولة.
                    foreach (var saved in _fullAllRows.Where(x => surplusBatch.Any(item => item.Item1 == x.ProductId)).ToList())
                    {
                        saved.BookQuantity += saved.Diff;
                        saved.ActualQuantityInput = String.Empty;
                    }
                }
                if (deficitBatch.Count > 0)
                    await _workspace.AdjustStockBatchAsync(false, warehouseId, deficitBatch, noteBase + " (عجز)", _canManageAccounts, _userName);
                if (_closed || !IsLoaded) return;
                _saving = false;
                DialogResult = true;
            }
            catch (Exception ex)
            {
                ErrorReporter.Report("تعذر اعتماد التسوية الكاملة", ex,
                    "حدث خطأ أثناء حفظ دفعة التسوية الكاملة. راجع الأرصدة والصلاحيات ثم حاول مرة أخرى.");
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
            else if (!_isFullMode && e.Key == Key.Enter && !_saving &&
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

        private sealed class FullAuditLine : INotifyPropertyChanged
        {
            private readonly bool _canViewCost;
            private double _bookQuantity;
            private string _actualQuantityInput = String.Empty;

            public FullAuditLine(bool canViewCost) { _canViewCost = canViewCost; }

            public string ProductId { get; set; }
            public string ProductName { get; set; }
            public string Category { get; set; }
            public string Code { get; set; }
            public string Barcode { get; set; }
            public double UnitCost { get; set; }

            public double BookQuantity
            {
                get { return _bookQuantity; }
                set
                {
                    if (Math.Abs(_bookQuantity - value) > 1e-9)
                    {
                        _bookQuantity = value;
                        OnPropertyChanged("BookQuantityDisplay");
                        OnPropertyChanged("DiffDisplay");
                        OnPropertyChanged("ImpactDisplay");
                    }
                }
            }

            public string BookQuantityDisplay { get { return _bookQuantity.ToString("0.###", CultureInfo.InvariantCulture); } }

            public string ActualQuantityInput
            {
                get { return _actualQuantityInput; }
                set
                {
                    var normalized = value ?? String.Empty;
                    if (_actualQuantityInput != normalized)
                    {
                        _actualQuantityInput = normalized;
                        OnPropertyChanged("ActualQuantityInput");
                        OnPropertyChanged("DiffDisplay");
                        OnPropertyChanged("ImpactDisplay");
                    }
                }
            }

            private bool TryParseActual(out double parsed)
            {
                parsed = 0d;
                var clean = (_actualQuantityInput ?? String.Empty).Trim();
                if (clean.Length == 0) return false;
                return MoneyMath.TryParseDoubleInput(clean, out parsed) &&
                    StockAdjustmentWindow.IsFinite(parsed) && parsed >= 0d && parsed <= 1000000000d;
            }

            public bool HasInvalidInput
            {
                get
                {
                    var clean = (_actualQuantityInput ?? String.Empty).Trim();
                    if (clean.Length == 0) return false;
                    double dummy;
                    return !TryParseActual(out dummy);
                }
            }

            public double Diff
            {
                get
                {
                    double actual;
                    if (!TryParseActual(out actual)) return 0d;
                    return actual - _bookQuantity;
                }
            }

            public bool HasValidChange
            {
                get
                {
                    double actual;
                    return TryParseActual(out actual) && Math.Abs(actual - _bookQuantity) > 1e-6;
                }
            }

            public string DiffDisplay
            {
                get
                {
                    if (HasInvalidInput) return "غير صالح";
                    if (!HasValidChange) return "—";
                    var d = Diff;
                    return (d > 0 ? "+" : "") + d.ToString("0.###", CultureInfo.InvariantCulture);
                }
            }

            public string ImpactDisplay
            {
                get
                {
                    if (!_canViewCost) return "—";
                    if (!HasValidChange) return "—";
                    var val = Diff * UnitCost;
                    return (val > 0 ? "+" : "") + val.ToString("N2", CultureInfo.InvariantCulture);
                }
            }

            public event PropertyChangedEventHandler PropertyChanged;
            private void OnPropertyChanged(string name)
            {
                var h = PropertyChanged;
                if (h != null) h(this, new PropertyChangedEventArgs(name));
            }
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
                    double cost;
                    return TryReadValues(out quantity, out cost) ? (quantity * cost).ToString("N2", CultureInfo.InvariantCulture) : "غير صالح";
                }
            }
            public event PropertyChangedEventHandler PropertyChanged;
            private void OnPropertyChanged(string name)
            {
                var handler = PropertyChanged;
                if (handler != null) handler(this, new PropertyChangedEventArgs(name));
            }
        }
    }
}
