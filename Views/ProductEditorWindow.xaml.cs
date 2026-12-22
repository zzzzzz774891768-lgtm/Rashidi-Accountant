using System;
using System.Globalization;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class ProductEditorWindow : Window
    {
        private readonly JObject _store;
        private readonly JObject _existingProduct;
        private readonly List<JObject> _products;
        private bool _initializing;
        private readonly bool _canViewCost;
        private readonly double _initialPurchasePrice;
        public JObject Product { get; private set; }
        public string NewCategory { get; private set; }
        public string SelectedWarehouseId { get; private set; }
        public double RequestedQuantity { get; private set; }
        public bool PostOpeningStockJournal { get; private set; }
        public bool IsEditing { get { return _existingProduct != null; } }

        public ProductEditorWindow(JObject store) : this(store, null, null, null, "", 0d, "", true) { }
        public ProductEditorWindow(JObject store, string initialName, double initialPurchasePrice) : this(store, null, null, null, initialName, initialPurchasePrice, "", true) { }
        public ProductEditorWindow(JObject store, IEnumerable<JObject> warehouses) : this(store, warehouses, null, null, "", 0d, "", true) { }
        public ProductEditorWindow(JObject store, IEnumerable<JObject> warehouses, JObject existingProduct) : this(store, warehouses, null, existingProduct, "", 0d, "", true) { }
        public ProductEditorWindow(JObject store, IEnumerable<JObject> warehouses, IEnumerable<JObject> products) : this(store, warehouses, products, null, "", 0d, "", true) { }
        public ProductEditorWindow(JObject store, IEnumerable<JObject> warehouses, IEnumerable<JObject> products, JObject existingProduct) : this(store, warehouses, products, existingProduct, "", 0d, "", true) { }
        public ProductEditorWindow(JObject store, IEnumerable<JObject> warehouses, IEnumerable<JObject> products, bool canViewCost) : this(store, warehouses, products, null, "", 0d, "", canViewCost) { }
        public ProductEditorWindow(JObject store, IEnumerable<JObject> warehouses, IEnumerable<JObject> products, JObject existingProduct, bool canViewCost) : this(store, warehouses, products, existingProduct, "", 0d, "", canViewCost) { }
        public ProductEditorWindow(JObject store, string initialName, double initialPurchasePrice, IEnumerable<JObject> warehouses, IEnumerable<JObject> products, string initialBarcode)
            : this(store, warehouses, products, null, initialName, initialPurchasePrice, initialBarcode, true) { }
        public ProductEditorWindow(JObject store, string initialName, double initialPurchasePrice, IEnumerable<JObject> warehouses, IEnumerable<JObject> products, string initialBarcode, bool canViewCost)
            : this(store, warehouses, products, null, initialName, initialPurchasePrice, initialBarcode, canViewCost) { }

        private ProductEditorWindow(JObject store, IEnumerable<JObject> warehouses, IEnumerable<JObject> products,
            JObject existingProduct, string initialName, double initialPurchasePrice, string initialBarcode, bool canViewCost)
        {
            InitializeComponent();
            _initializing = true;
            _store = store == null ? new JObject() : (JObject)store.DeepClone();
            _existingProduct = existingProduct == null ? null : (JObject)existingProduct.DeepClone();
            _products = (products ?? Enumerable.Empty<JObject>()).Where(x => x != null).Select(x => (JObject)x.DeepClone()).ToList();
            _canViewCost = canViewCost;
            _initialPurchasePrice = IsFiniteNonNegative(initialPurchasePrice) ? initialPurchasePrice : 0d;
            if (!_canViewCost)
            {
                lblPurchase.Visibility = Visibility.Collapsed;
                txtPurchase.Visibility = Visibility.Collapsed;
                txtPurchase.IsEnabled = false;
            }
            Title = IsEditing ? "تعديل بيانات الصنف" : "إضافة صنف جديد";
            txtTitle.Text = IsEditing ? "تعديل بيانات الصنف" : "بيانات الصنف الجديد";

            var categories = _store["productCategories"] as JArray ?? new JArray("عام");
            foreach (var category in categories.Where(x => x != null).Select(x => x.ToString()).Distinct(StringComparer.OrdinalIgnoreCase))
                cmbCategory.Items.Add(category);
            cmbCategory.Text = "عام";

            var activeWarehouses = (warehouses ?? Enumerable.Empty<JObject>())
                .Where(w => w != null && !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived")).ToList();
            if (activeWarehouses.Count == 0)
                activeWarehouses.Add(new JObject { ["id"] = "WH-MAIN", ["name"] = "المخزن الرئيسي", ["isDefault"] = true });
            foreach (var warehouse in activeWarehouses)
            {
                cmbWarehouse.Items.Add(new WarehouseChoice
                {
                    Id = S(warehouse, "id", "WH-MAIN"),
                    Name = S(warehouse, "name", S(warehouse, "id", "المخزن الرئيسي"))
                });
            }
            cmbWarehouse.DisplayMemberPath = "Name";
            cmbWarehouse.SelectedValuePath = "Id";

            if (IsEditing)
            {
                chkOpeningStockJournal.Visibility = Visibility.Collapsed;
                txtName.Text = S(_existingProduct, "name");
                txtCode.Text = S(_existingProduct, "code");
                txtBarcode.Text = S(_existingProduct, "barcode");
                txtPurchase.Text = _canViewCost ? N(_existingProduct, "purchasePrice").ToString(CultureInfo.InvariantCulture) : String.Empty;
                txtSale.Text = N(_existingProduct, "salePrice").ToString(CultureInfo.InvariantCulture);
                txtWholesale.Text = N(_existingProduct, "wholesalePrice").ToString(CultureInfo.InvariantCulture);
                txtMinimum.Text = N(_existingProduct, "minStock").ToString(CultureInfo.InvariantCulture);
                txtUnit.Text = String.IsNullOrWhiteSpace(S(_existingProduct, "unit")) ? "حبة" : S(_existingProduct, "unit");
                txtDescription.Text = S(_existingProduct, "description");
                cmbCategory.Text = String.IsNullOrWhiteSpace(S(_existingProduct, "category")) ? "عام" : S(_existingProduct, "category");
                var preferredWarehouse = S(_store, "defaultWarehouseId", "WH-MAIN");
                var map = _existingProduct["warehouseQty"] as JObject;
                if (map != null)
                {
                    var nonZero = map.Properties().FirstOrDefault(p => MoneyMath.Safe(p.Value) > 0.000001d);
                    if (map[preferredWarehouse] == null && nonZero != null) preferredWarehouse = nonZero.Name;
                }
                SelectWarehouse(preferredWarehouse);
                txtQuantity.Text = SelectedWarehouseQuantity().ToString(CultureInfo.InvariantCulture);
                if (MoneyMath.B(_existingProduct, "isComposite"))
                {
                    txtQuantity.IsEnabled = false;
                    cmbWarehouse.IsEnabled = false;
                    txtQuantity.Text = "0";
                }
            }
            else
            {
                txtName.Text = initialName ?? String.Empty;
                txtPurchase.Text = _canViewCost ? _initialPurchasePrice.ToString(CultureInfo.InvariantCulture) : String.Empty;
                txtBarcode.Text = initialBarcode ?? String.Empty;
                txtCode.Text = ProductCatalogEngine.GenerateNextCode(_products);
                SelectWarehouse(S(_store, "defaultWarehouseId", "WH-MAIN"));
                var useDefaultNewQuantity = _store["defaultQuantityOneOnNewProduct"] == null || MoneyMath.B(_store, "defaultQuantityOneOnNewProduct");
                var configuredNewQuantity = N(_store, "defaultNewProductQuantity");
                txtQuantity.Text = (useDefaultNewQuantity && configuredNewQuantity > 0d && !Double.IsNaN(configuredNewQuantity) && !Double.IsInfinity(configuredNewQuantity)
                    ? configuredNewQuantity : 0d).ToString(CultureInfo.InvariantCulture);
            }
            _initializing = false;
            txtQuantity.GotKeyboardFocus += delegate { txtQuantity.SelectAll(); };
        }

        public void SetOpeningStockJournalOptionVisible(bool visible)
        {
            chkOpeningStockJournal.Visibility = visible && !IsEditing ? Visibility.Visible : Visibility.Collapsed;
        }

        public void SetOpeningQuantityEnabled(bool enabled)
        {
            if (IsEditing) return;
            txtQuantity.IsEnabled = enabled;
            if (!enabled) txtQuantity.Text = "0";
        }

        /// <summary>Prefills and locks the opening quantity when creating a product from quick sale.</summary>
        public void SetQuickSaleDefaults(double quantity, string preferredWarehouseId = null)
        {
            if (IsEditing) return;
            if (Double.IsNaN(quantity) || Double.IsInfinity(quantity) || quantity <= 0d)
                throw new ArgumentOutOfRangeException("quantity", "كمية البيع السريع يجب أن تكون أكبر من صفر.");
            txtQuantity.Text = quantity.ToString(CultureInfo.InvariantCulture);
            txtQuantity.IsEnabled = false;
            chkOpeningStockJournal.IsChecked = false;
            chkOpeningStockJournal.Visibility = Visibility.Collapsed;
            if (!String.IsNullOrWhiteSpace(preferredWarehouseId))
                SelectWarehouse(preferredWarehouseId);
        }

        private void SelectWarehouse(string id)
        {
            var match = cmbWarehouse.Items.OfType<WarehouseChoice>().FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.Ordinal));
            if (match == null) match = cmbWarehouse.Items.OfType<WarehouseChoice>().FirstOrDefault(x => String.Equals(x.Id, "WH-MAIN", StringComparison.Ordinal)) ?? cmbWarehouse.Items.OfType<WarehouseChoice>().FirstOrDefault();
            cmbWarehouse.SelectedItem = match;
        }

        private void Warehouse_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_initializing || !IsEditing || MoneyMath.B(_existingProduct, "isComposite")) return;
            txtQuantity.Text = SelectedWarehouseQuantity().ToString(CultureInfo.InvariantCulture);
        }

        private double SelectedWarehouseQuantity()
        {
            if (_existingProduct == null) return 0d;
            var choice = cmbWarehouse.SelectedItem as WarehouseChoice;
            var warehouseId = choice == null ? "WH-MAIN" : choice.Id;
            var map = _existingProduct["warehouseQty"] as JObject;
            var hasMap = map != null && map.Properties().Any(x => x.Value != null && x.Value.Type != JTokenType.Null);
            if (hasMap) return map[warehouseId] == null ? 0d : MoneyMath.Safe(map[warehouseId]);
            return warehouseId == "WH-MAIN" ? N(_existingProduct, "currentQty") : 0d;
        }

        private void GenerateCode_Click(object sender, RoutedEventArgs e)
        {
            txtCode.Text = ProductCatalogEngine.GenerateNextCode(_products);
            txtCode.SelectAll(); txtCode.Focus();
        }
        private void FocusBarcode_Click(object sender, RoutedEventArgs e) { txtBarcode.Focus(); txtBarcode.SelectAll(); }
        private void GenerateBarcode_Click(object sender, RoutedEventArgs e)
        {
            try { txtBarcode.Text = ProductCatalogEngine.GenerateNextBarcode(_products); txtBarcode.Focus(); txtBarcode.SelectAll(); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("توليد الباركود", ex, "تعذّرت العملية: توليد الباركود. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        private void Barcode_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { txtName.Focus(); e.Handled = true; } }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            double purchase = 0d, sale = 0d, wholesale = 0d, minimum = 0d, quantity = 0d;
            if (String.IsNullOrWhiteSpace(txtName.Text)) { MessageBox.Show("اسم الصنف مطلوب."); return; }
            if ((_canViewCost && !Number(txtPurchase.Text, out purchase)) || !Number(txtSale.Text, out sale) || !Number(txtWholesale.Text, out wholesale) ||
                !Number(txtMinimum.Text, out minimum) || !Number(txtQuantity.Text, out quantity) ||
                sale < 0 || wholesale < 0 || minimum < 0 ||
                (quantity < 0 && (!IsEditing || Math.Abs(quantity - SelectedWarehouseQuantity()) > 0.000001d)))
            { MessageBox.Show("أدخل أسعاراً وحداً أدنى صحيحين وكمية غير سالبة، أو اترك رصيد المخزن السالب الحالي دون تغيير."); return; }
            if (!_canViewCost)
                purchase = IsEditing ? N(_existingProduct, "purchasePrice") : _initialPurchasePrice;
            if (purchase < 0 || !IsFiniteNonNegative(purchase))
            { MessageBox.Show("قيمة تكلفة الشراء غير صالحة."); return; }
            var category = String.IsNullOrWhiteSpace(cmbCategory.Text) ? "عام" : cmbCategory.Text.Trim();
            var warehouse = cmbWarehouse.SelectedItem as WarehouseChoice;
            var warehouseId = warehouse == null ? "WH-MAIN" : warehouse.Id;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var id = IsEditing ? S(_existingProduct, "id") : "PRD-" + now.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);

            if (IsEditing)
            {
                if (MoneyMath.B(_existingProduct, "isComposite"))
                { MessageBox.Show("هذا صنف مركب. عدّل مكوناته من محرر الأصناف المركبة."); return; }
                Product = (JObject)_existingProduct.DeepClone();
                Product["code"] = String.IsNullOrWhiteSpace(txtCode.Text) ? ProductCatalogEngine.GenerateNextCode(_products) : txtCode.Text.Trim();
                Product["name"] = txtName.Text.Trim();
                Product["barcode"] = txtBarcode.Text.Trim();
                if (_canViewCost)
                {
                    Product["purchasePrice"] = purchase;
                    Product["lastPurchasePrice"] = purchase;
                }
                Product["salePrice"] = sale;
                Product["wholesalePrice"] = wholesale;
                Product["minStock"] = minimum;
                Product["category"] = category;
                Product["unit"] = String.IsNullOrWhiteSpace(txtUnit.Text) ? "حبة" : txtUnit.Text.Trim();
                Product["description"] = txtDescription.Text ?? String.Empty;
                Product["updatedAt"] = now;
                RequestedQuantity = quantity;
            }
            else
            {
                Product = new JObject
                {
                    ["id"] = id, ["code"] = String.IsNullOrWhiteSpace(txtCode.Text) ? ProductCatalogEngine.GenerateNextCode(_products) : txtCode.Text.Trim(),
                    ["barcode"] = txtBarcode.Text.Trim(), ["name"] = txtName.Text.Trim(), ["category"] = category,
                    ["unit"] = String.IsNullOrWhiteSpace(txtUnit.Text) ? "حبة" : txtUnit.Text.Trim(),
                    ["purchasePrice"] = purchase, ["salePrice"] = sale, ["wholesalePrice"] = wholesale,
                    ["lastPurchasePrice"] = purchase, ["avgCost"] = purchase, ["minStock"] = minimum,
                    ["openingQty"] = quantity, ["currentQty"] = quantity,
                    ["warehouseQty"] = new JObject { [warehouseId] = quantity }, ["supplierId"] = String.Empty,
                    ["addedDate"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["description"] = txtDescription.Text ?? String.Empty, ["isArchived"] = false, ["isDeleted"] = false,
                    ["isComposite"] = false, ["compositeComponents"] = new JArray(), ["updatedAt"] = now
                };
                RequestedQuantity = quantity;
            }
            SelectedWarehouseId = warehouseId;
            PostOpeningStockJournal = !IsEditing && chkOpeningStockJournal.IsChecked == true;
            try { ProductCatalogEngine.ValidateProduct(Product, _products); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("بيانات الصنف", ex, "تعذّرت العملية: بيانات الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); return; }

            var categories = _store["productCategories"] as JArray ?? new JArray("عام");
            NewCategory = categories.Any(x => String.Equals(x.ToString(), category, StringComparison.OrdinalIgnoreCase)) ? null : category;
            DialogResult = true;
        }

        private static double N(JObject node, string key) { return MoneyMath.D(node, key); }
        private static string S(JObject node, string key, string fallback = "") { return node == null || node[key] == null ? fallback : node[key].ToString(); }
        private static bool Number(string text, out double value) { return MoneyMath.TryParseDoubleInput(text, out value) && !Double.IsNaN(value) && !Double.IsInfinity(value); }
        private static bool IsFiniteNonNegative(double value) { return !Double.IsNaN(value) && !Double.IsInfinity(value) && value >= 0d; }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
        private sealed class WarehouseChoice { public string Id { get; set; } public string Name { get; set; } }
    }
}
