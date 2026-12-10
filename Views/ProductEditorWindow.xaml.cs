using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class ProductEditorWindow : Window
    {
        private readonly JObject _store;
        public JObject Product { get; private set; }
        public string NewCategory { get; private set; }
        public ProductEditorWindow(JObject store) : this(store, "", 0) { }
        public ProductEditorWindow(JObject store, string initialName, double initialPurchasePrice)
        {
            InitializeComponent(); _store = store ?? new JObject();
            var categories = _store["productCategories"] as JArray ?? new JArray("عام");
            foreach (var c in categories) cmbCategory.Items.Add(c.ToString());
            cmbCategory.Text = "عام";
            txtName.Text = initialName ?? ""; txtPurchase.Text = initialPurchasePrice.ToString(CultureInfo.InvariantCulture);
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            double purchase, sale, minimum;
            if (String.IsNullOrWhiteSpace(txtName.Text)) { MessageBox.Show("اسم الصنف مطلوب."); return; }
            if (!Number(txtPurchase.Text, out purchase) || !Number(txtSale.Text, out sale) || !Number(txtMinimum.Text, out minimum) || purchase < 0 || sale < 0 || minimum < 0) { MessageBox.Show("أدخل أسعاراً وحداً أدنى صحيحاً غير سالب."); return; }
            var category = String.IsNullOrWhiteSpace(cmbCategory.Text) ? "عام" : cmbCategory.Text.Trim();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); var id = "PRD-" + now + "-" + Guid.NewGuid().ToString("N").Substring(0, 5);
            Product = new JObject { ["id"] = id, ["code"] = "", ["barcode"] = txtBarcode.Text.Trim(), ["name"] = txtName.Text.Trim(), ["category"] = category, ["unit"] = String.IsNullOrWhiteSpace(txtUnit.Text) ? "حبة" : txtUnit.Text.Trim(), ["purchasePrice"] = purchase, ["salePrice"] = sale, ["lastPurchasePrice"] = purchase, ["avgCost"] = purchase, ["minStock"] = minimum, ["openingQty"] = 0, ["currentQty"] = 0, ["warehouseQty"] = new JObject { ["WH-MAIN"] = 0 }, ["supplierId"] = "", ["addedDate"] = DateTime.Today.ToString("yyyy-MM-dd"), ["description"] = txtDescription.Text, ["isArchived"] = false, ["isDeleted"] = false, ["isComposite"] = false, ["compositeComponents"] = new JArray(), ["updatedAt"] = now };
            var exists = (_store["productCategories"] as JArray ?? new JArray("عام")).Any(x => String.Equals(x.ToString(), category, StringComparison.OrdinalIgnoreCase));
            NewCategory = exists ? null : category; DialogResult = true;
        }
        private static bool Number(string s, out double value) { return Double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out value) || Double.TryParse(s, NumberStyles.Any, CultureInfo.CurrentCulture, out value); }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
    }
}
