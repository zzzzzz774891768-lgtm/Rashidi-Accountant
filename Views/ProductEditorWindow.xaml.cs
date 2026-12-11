using System;
using System.Globalization;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class ProductEditorWindow : Window
    {
        private readonly JObject _store;
        private readonly JObject _existingProduct;
        public JObject Product { get; private set; }
        public string NewCategory { get; private set; }
        public string SelectedWarehouseId { get; private set; }
        public double RequestedQuantity { get; private set; }
        public bool IsEditing { get { return _existingProduct != null; } }

        public ProductEditorWindow(JObject store) : this(store, null, null, "", 0) { }
        public ProductEditorWindow(JObject store, string initialName, double initialPurchasePrice) : this(store, null, null, initialName, initialPurchasePrice) { }
        public ProductEditorWindow(JObject store, IEnumerable<JObject> warehouses) : this(store, warehouses, null, "", 0) { }
        public ProductEditorWindow(JObject store, IEnumerable<JObject> warehouses, JObject existingProduct) : this(store, warehouses, existingProduct, "", 0) { }

        private ProductEditorWindow(JObject store, IEnumerable<JObject> warehouses, JObject existingProduct, string initialName, double initialPurchasePrice)
        {
            InitializeComponent();
            _store = store ?? new JObject();
            _existingProduct = existingProduct == null ? null : (JObject)existingProduct.DeepClone();
            Title = IsEditing ? "تعديل بيانات الصنف" : "إضافة صنف جديد";
            txtTitle.Text = IsEditing ? "تعديل بيانات الصنف" : "بيانات الصنف الجديد";

            var categories = _store["productCategories"] as JArray ?? new JArray("عام");
            foreach (var c in categories) cmbCategory.Items.Add(c.ToString());
            cmbCategory.Text = "عام";

            var activeWarehouses = (warehouses ?? Enumerable.Empty<JObject>())
                .Where(w => w != null && !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived")).ToList();
            if (activeWarehouses.Count == 0) activeWarehouses.Add(new JObject { ["id"] = "WH-MAIN", ["name"] = "المخزن الرئيسي" });
            foreach (var warehouse in activeWarehouses)
            {
                var item = new System.Windows.Controls.ComboBoxItem
                {
                    Content = warehouse["name"] == null ? (warehouse["id"] == null ? "المخزن الرئيسي" : warehouse["id"].ToString()) : warehouse["name"].ToString(),
                    Tag = warehouse["id"] == null ? "WH-MAIN" : warehouse["id"].ToString()
                };
                cmbWarehouse.Items.Add(item);
            }

            if (IsEditing)
            {
                txtName.Text = Value(_existingProduct, "name");
                txtBarcode.Text = Value(_existingProduct, "barcode");
                txtPurchase.Text = MoneyMath.D(_existingProduct, "purchasePrice").ToString(CultureInfo.InvariantCulture);
                txtSale.Text = MoneyMath.D(_existingProduct, "salePrice").ToString(CultureInfo.InvariantCulture);
                txtMinimum.Text = MoneyMath.D(_existingProduct, "minStock").ToString(CultureInfo.InvariantCulture);
                txtUnit.Text = String.IsNullOrWhiteSpace(Value(_existingProduct, "unit")) ? "حبة" : Value(_existingProduct, "unit");
                txtDescription.Text = Value(_existingProduct, "description");
                cmbCategory.Text = String.IsNullOrWhiteSpace(Value(_existingProduct, "category")) ? "عام" : Value(_existingProduct, "category");
                var qtyMap = _existingProduct["warehouseQty"] as JObject;
                var preferredWarehouse = qtyMap == null ? "WH-MAIN" : (qtyMap.Properties().FirstOrDefault() == null ? "WH-MAIN" : qtyMap.Properties().First().Name);
                SelectWarehouse(preferredWarehouse);
                txtQuantity.Text = CurrentSelectedWarehouseQuantity().ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                txtName.Text = initialName ?? "";
                txtPurchase.Text = initialPurchasePrice.ToString(CultureInfo.InvariantCulture);
                SelectWarehouse("WH-MAIN");
                txtQuantity.Text = "0";
            }

            cmbWarehouse.SelectionChanged += Warehouse_SelectionChanged;
            txtQuantity.GotKeyboardFocus += (sender, args) => txtQuantity.SelectAll();
        }

        private void SelectWarehouse(string id)
        {
            foreach (System.Windows.Controls.ComboBoxItem item in cmbWarehouse.Items)
            {
                if (String.Equals(Convert.ToString(item.Tag, CultureInfo.InvariantCulture), id, StringComparison.Ordinal))
                {
                    cmbWarehouse.SelectedItem = item;
                    return;
                }
            }
            if (cmbWarehouse.Items.Count > 0) cmbWarehouse.SelectedIndex = 0;
        }

        private double CurrentSelectedWarehouseQuantity()
        {
            if (_existingProduct == null) return 0d;
            var item = cmbWarehouse.SelectedItem as System.Windows.Controls.ComboBoxItem;
            var warehouseId = item == null || item.Tag == null ? "WH-MAIN" : item.Tag.ToString();
            var map = _existingProduct["warehouseQty"] as JObject;
            return map == null || map[warehouseId] == null
                ? (warehouseId == "WH-MAIN" ? MoneyMath.D(_existingProduct, "currentQty") : 0d)
                : MoneyMath.Safe(map[warehouseId]);
        }

        private void Warehouse_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (!IsEditing) return;
            txtQuantity.Text = CurrentSelectedWarehouseQuantity().ToString(CultureInfo.InvariantCulture);
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            double purchase, sale, minimum, quantity;
            if (String.IsNullOrWhiteSpace(txtName.Text)) { MessageBox.Show("اسم الصنف مطلوب."); return; }
            if (!Number(txtPurchase.Text, out purchase) || !Number(txtSale.Text, out sale) || !Number(txtMinimum.Text, out minimum) || !Number(txtQuantity.Text, out quantity) || purchase < 0 || sale < 0 || minimum < 0 || quantity < 0 || Double.IsNaN(quantity) || Double.IsInfinity(quantity)) { MessageBox.Show("أدخل أسعاراً وكمية وحداً أدنى صحيحاً غير سالب."); return; }
            var category = String.IsNullOrWhiteSpace(cmbCategory.Text) ? "عام" : cmbCategory.Text.Trim();
            var warehouseItem = cmbWarehouse.SelectedItem as System.Windows.Controls.ComboBoxItem;
            var warehouseId = warehouseItem == null || warehouseItem.Tag == null ? "WH-MAIN" : warehouseItem.Tag.ToString();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var id = IsEditing ? Value(_existingProduct, "id") : "PRD-" + now + "-" + Guid.NewGuid().ToString("N").Substring(0, 5);

            if (IsEditing)
            {
                Product = (JObject)_existingProduct.DeepClone();
                Product["name"] = txtName.Text.Trim();
                Product["barcode"] = txtBarcode.Text.Trim();
                Product["purchasePrice"] = purchase;
                Product["lastPurchasePrice"] = purchase;
                Product["salePrice"] = sale;
                Product["minStock"] = minimum;
                Product["category"] = category;
                Product["unit"] = String.IsNullOrWhiteSpace(txtUnit.Text) ? "حبة" : txtUnit.Text.Trim();
                Product["description"] = txtDescription.Text ?? "";
                Product["updatedAt"] = now;
                SelectedWarehouseId = warehouseId;
                RequestedQuantity = quantity;
            }
            else
            {
                Product = new JObject {
                    ["id"] = id, ["code"] = "", ["barcode"] = txtBarcode.Text.Trim(), ["name"] = txtName.Text.Trim(),
                    ["category"] = category, ["unit"] = String.IsNullOrWhiteSpace(txtUnit.Text) ? "حبة" : txtUnit.Text.Trim(),
                    ["purchasePrice"] = purchase, ["salePrice"] = sale, ["lastPurchasePrice"] = purchase, ["avgCost"] = purchase,
                    ["minStock"] = minimum, ["openingQty"] = quantity, ["currentQty"] = quantity,
                    ["warehouseQty"] = new JObject { [warehouseId] = quantity }, ["supplierId"] = "",
                    ["addedDate"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["description"] = txtDescription.Text, ["isArchived"] = false, ["isDeleted"] = false,
                    ["isComposite"] = false, ["compositeComponents"] = new JArray(), ["updatedAt"] = now
                };
                SelectedWarehouseId = warehouseId;
                RequestedQuantity = quantity;
            }

            var exists = (_store["productCategories"] as JArray ?? new JArray("عام")).Any(x => String.Equals(x.ToString(), category, StringComparison.OrdinalIgnoreCase));
            NewCategory = exists ? null : category;
            DialogResult = true;
        }

        private static string Value(JObject node, string key) { return node == null || node[key] == null ? "" : node[key].ToString(); }
        private static bool Number(string s, out double value)
        {
            var normalized = (s ?? "").Replace('٠', '0').Replace('١', '1').Replace('٢', '2').Replace('٣', '3').Replace('٤', '4').Replace('٥', '5').Replace('٦', '6').Replace('٧', '7').Replace('٨', '8').Replace('٩', '9').Replace('۰', '0').Replace('۱', '1').Replace('۲', '2').Replace('۳', '3').Replace('۴', '4').Replace('۵', '5').Replace('۶', '6').Replace('۷', '7').Replace('۸', '8').Replace('۹', '9').Replace('٫', '.').Replace('٬', ',');
            return Double.TryParse(normalized, NumberStyles.Any, CultureInfo.InvariantCulture, out value) || Double.TryParse(normalized, NumberStyles.Any, CultureInfo.CurrentCulture, out value);
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
    }
}
