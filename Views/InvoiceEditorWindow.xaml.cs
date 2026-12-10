using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Infrastructure;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class InvoiceEditorWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly string _editId;
        private readonly string _userName;
        private readonly IList<JObject> _products;
        private readonly IList<JObject> _accounts;
        private readonly IList<JObject> _warehouses;
        private readonly List<JObject> _newProducts = new List<JObject>();
        private readonly ObservableCollection<InvoiceLineRow> _lines = new ObservableCollection<InvoiceLineRow>();
        private readonly JObject _existing;
        private string _newCategory;
        private bool _initializing;
        public ObservableCollection<InvoiceLineRow> Lines { get { return _lines; } }

        public InvoiceEditorWindow(AccountingWorkspaceService workspace, string kind, JObject existing, string userName)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _existing = existing == null ? null : (JObject)existing.DeepClone();
            _editId = existing == null ? null : (string)existing["id"];
            _userName = userName ?? "";
            _products = workspace.ReadCollection("products").Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived")).ToList();
            _accounts = workspace.ReadCollection("accounts").Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")).ToList();
            _warehouses = workspace.ReadCollection("warehouses").Where(w => !MoneyMath.B(w, "isDeleted")).ToList();
            InitializeComponent(); DataContext = this; _initializing = true;
            cmbKind.Items.Add(new ComboBoxItem { Content = "بيع", Tag = "sale" });
            cmbKind.Items.Add(new ComboBoxItem { Content = "شراء", Tag = "purchase" });
            cmbKind.Items.Add(new ComboBoxItem { Content = "مرتجع بيع", Tag = "sale_return" });
            cmbKind.SelectedItem = cmbKind.Items.Cast<ComboBoxItem>().First(x => (string)x.Tag == (existing == null ? kind : (string)existing["kind"] ?? kind));
            cmbPayment.SelectedIndex = 0;
            cmbCash.ItemsSource = _accounts.Where(a => new[] { "cashbox", "bank", "wallet" }.Contains((string)a["category"])).Select(a => new PickItem((string)a["id"], (string)a["name"])).ToList();
            cmbWarehouse.ItemsSource = _warehouses.Select(w => new PickItem((string)w["id"], (string)w["name"])).ToList();
            if (cmbWarehouse.Items.Count == 0) cmbWarehouse.ItemsSource = new[] { new PickItem("WH-MAIN", "المخزن الرئيسي") };
            cmbProduct.ItemsSource = _products.Select(p => new ProductPick(p)).ToList();
            txtDate.Text = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (_existing != null) LoadExisting();
            else { txtTitle.Text = "إنشاء فاتورة " + ((ComboBoxItem)cmbKind.SelectedItem).Content; SelectDefaults(); }
            _initializing = false; RefreshParties(); UpdateTotals(); UpdateNewProductButton();
        }

        private string Kind { get { return ((ComboBoxItem)cmbKind.SelectedItem)?.Tag?.ToString() ?? "sale"; } }
        private void LoadExisting()
        {
            txtTitle.Text = "تعديل فاتورة " + (string)_existing["number"];
            txtDate.Text = (string)_existing["date"] ?? txtDate.Text; txtNumber.Text = (string)_existing["number"] ?? "";
            txtNotes.Text = (string)_existing["notes"] ?? ""; txtDiscount.Text = N(_existing, "discount").ToString(CultureInfo.InvariantCulture);
            txtTax.Text = N(_existing, "tax").ToString(CultureInfo.InvariantCulture); txtPaid.Text = N(_existing, "paidAmount").ToString(CultureInfo.InvariantCulture);
            SelectComboByTag(cmbPayment, (string)_existing["paymentMethod"] ?? "cash");
            SelectPick(cmbCash, (string)_existing["receiveAccountId"]); SelectPick(cmbWarehouse, (string)_existing["warehouseId"]);
            foreach (var item in (_existing["items"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var p = _products.FirstOrDefault(x => (string)x["id"] == (string)item["productId"]);
                _lines.Add(new InvoiceLineRow { ProductId = (string)item["productId"], Name = (string)item["name"], Unit = (string)item["unit"], Barcode = (string)item["barcode"], Qty = N(item, "qty"), Price = N(item, "price"), Discount = N(item, "discount"), Cost = N(item, "cost"), ProductSnapshot = p == null ? null : (JObject)p.DeepClone() });
            }
        }
        private void SelectDefaults()
        {
            var defaultCash = (string)_workspace.ReadStore()["defaultCashboxId"] ?? "ACC-CASH-MAIN";
            SelectPick(cmbCash, defaultCash); SelectPick(cmbWarehouse, "WH-MAIN");
        }
        private void SelectComboByTag(ComboBox combo, string tag)
        {
            foreach (var item in combo.Items.OfType<ComboBoxItem>()) if ((string)item.Tag == tag) { combo.SelectedItem = item; return; }
        }
        private void SelectPick(ComboBox combo, string id)
        {
            var item = combo.Items.Cast<object>().FirstOrDefault(x => x is PickItem && ((PickItem)x).Id == id);
            if (item != null) combo.SelectedItem = item;
        }
        private void Kind_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            RefreshParties(); UpdateNewProductButton();
            foreach (var line in _lines)
            {
                if (line.ProductSnapshot != null) line.Price = Kind == "purchase" ? N(line.ProductSnapshot, "purchasePrice") : N(line.ProductSnapshot, "salePrice");
            }
            UpdateTotals();
        }
        private void RefreshParties()
        {
            if (cmbParty == null) return;
            var category = Kind == "purchase" ? "supplier" : "customer";
            var picks = _accounts.Where(a => (string)a["category"] == category || (Kind != "purchase" && (string)a["id"] == "ACC-CUST-CASH"))
                .Select(a => new PickItem((string)a["id"], (string)a["name"])).ToList();
            cmbParty.ItemsSource = picks;
            if (_existing != null) SelectPick(cmbParty, (string)_existing["partyId"]);
            if (cmbParty.SelectedItem == null && Kind == "sale") SelectPick(cmbParty, "ACC-CUST-CASH");
        }
        private void Product_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var pick = cmbProduct.SelectedItem as ProductPick; if (pick == null) return;
            txtPrice.Text = (Kind == "purchase" ? pick.PurchasePrice : pick.SalePrice).ToString(CultureInfo.InvariantCulture);
            txtLineTotal.Text = (NText(txtQty.Text, 1) * NText(txtPrice.Text, 0) - NText(txtLineDiscount.Text, 0)).ToString(CultureInfo.InvariantCulture);
        }
        private void Product_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            var typed = cmbProduct.Text.Trim();
            var match = _products.FirstOrDefault(p => String.Equals((string)p["barcode"], typed, StringComparison.OrdinalIgnoreCase))
                ?? _products.FirstOrDefault(p => String.Equals((string)p["name"], typed, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                var pick = cmbProduct.Items.OfType<ProductPick>().FirstOrDefault(x => x.Id == (string)match["id"]);
                if (pick != null) cmbProduct.SelectedItem = pick;
                try { Console.Beep(2600, 90); } catch { }
                AddLine_Click(this, new RoutedEventArgs());
            }
            else if (Kind == "purchase") { txtPrice.Focus(); txtPrice.SelectAll(); }
            else MessageBox.Show("الصنف أو الباركود غير موجود في المخزن.");
            e.Handled = true;
        }
        private void UpdateNewProductButton() { if (btnNewProduct != null) { btnNewProduct.Visibility = Kind == "purchase" ? Visibility.Visible : Visibility.Collapsed; btnNewProduct.IsEnabled = Kind == "purchase"; } }
        private void CompleteProduct_Click(object sender, RoutedEventArgs e)
        {
            if (Kind != "purchase") return;
            var initialName = cmbProduct.Text.Trim();
            var initialPrice = NText(txtPrice.Text, 0);
            var editor = new ProductEditorWindow(_workspace.ReadStore(), initialName, initialPrice) { Owner = this };
            if (editor.ShowDialog() != true) return;
            var product = editor.Product;
            _newProducts.Add(product);
            if (!String.IsNullOrWhiteSpace(editor.NewCategory)) _newCategory = editor.NewCategory;
            var pick = new ProductPick(product);
            cmbProduct.ItemsSource = _products.Concat(_newProducts).Select(x => new ProductPick(x)).ToList();
            cmbProduct.SelectedItem = cmbProduct.Items.OfType<ProductPick>().FirstOrDefault(x => x.Id == pick.Id);
            txtPrice.Text = initialPrice.ToString(CultureInfo.InvariantCulture);
            AddLine_Click(this, new RoutedEventArgs());
        }
        private void AddLine_Click(object sender, RoutedEventArgs e)
        {
            var pick = cmbProduct.SelectedItem as ProductPick;
            if (pick == null && Kind == "purchase" && cmbProduct.Text.Trim().Length > 0)
            {
                var existing = _products.FirstOrDefault(x => String.Equals((string)x["name"], cmbProduct.Text.Trim(), StringComparison.OrdinalIgnoreCase));
                if (existing != null) pick = new ProductPick(existing);
                else { MessageBox.Show("الصنف غير موجود. استخدم «إكمال صنف شراء» لإدخال الباركود والفئة وسعر البيع."); return; }
            }
            if (pick == null) { MessageBox.Show("اختر صنفاً أولاً."); return; }
            var qty = NText(txtQty.Text, 0); var price = NText(txtPrice.Text, -1); var discount = NText(txtLineDiscount.Text, -1);
            if (qty <= 0 || price < 0 || discount < 0 || discount > qty * price) { MessageBox.Show("تحقق من الكمية والسعر والخصم."); return; }
            _lines.Add(new InvoiceLineRow { ProductId = pick.Id, Name = pick.Name, Unit = pick.Unit, Barcode = pick.Barcode, Qty = qty, Price = price, Discount = discount, ProductSnapshot = pick.Product });
            txtQty.Text = "1"; txtLineDiscount.Text = "0"; txtProductReset(); UpdateTotals();
        }
        private void txtProductReset() { cmbProduct.SelectedItem = null; cmbProduct.Text = ""; txtPrice.Text = "0"; txtLineTotal.Text = "0"; cmbProduct.Focus(); }
        private void RemoveLine_Click(object sender, RoutedEventArgs e) { var line = gridItems.SelectedItem as InvoiceLineRow; if (line != null) _lines.Remove(line); UpdateTotals(); }
        private void ApplyLineTotal_Click(object sender, RoutedEventArgs e)
        {
            var qty = NText(txtQty.Text, 0); var discount = NText(txtLineDiscount.Text, 0); var total = NText(txtLineTotal.Text, -1);
            if (qty <= 0 || total < 0) { MessageBox.Show("أدخل كمية وإجمالي بند صالحين."); return; }
            txtPrice.Text = ((total + discount) / qty).ToString(CultureInfo.InvariantCulture);
        }
        private void Totals_TextChanged(object sender, TextChangedEventArgs e) { if (!_initializing) UpdateTotals(); }
        private void UpdateTotals()
        {
            if (txtSubtotal == null) return;
            var subtotal = _lines.Sum(x => x.Total); var discount = NText(txtDiscount.Text, 0); var tax = NText(txtTax.Text, 0);
            var total = Math.Max(0, subtotal - discount) + tax; var paid = NText(txtPaid.Text, 0);
            txtSubtotal.Text = "المجموع: " + subtotal.ToString("N2"); txtTotal.Text = "الإجمالي: " + total.ToString("N2"); txtRemaining.Text = "المتبقي: " + Math.Max(0, total - paid).ToString("N2");
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_lines.Count == 0) throw new InvalidOperationException("أضف بنداً واحداً على الأقل.");
                var paymentTag = (cmbPayment.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "cash";
                var party = cmbParty.SelectedItem as PickItem; var cash = cmbCash.SelectedItem as PickItem; var warehouse = cmbWarehouse.SelectedItem as PickItem;
                if (party == null || cash == null || warehouse == null) throw new InvalidOperationException("حدد الحساب والطريقة والمخزن.");
                var draft = new JObject {
                    ["kind"] = Kind, ["paymentMethod"] = paymentTag, ["partyId"] = party.Id, ["receiveAccountId"] = cash.Id,
                    ["warehouseId"] = warehouse.Id, ["date"] = txtDate.Text.Trim(), ["number"] = txtNumber.Text.Trim(),
                    ["discount"] = NText(txtDiscount.Text, 0), ["tax"] = NText(txtTax.Text, 0), ["paidAmount"] = NText(txtPaid.Text, 0),
                    ["notes"] = txtNotes.Text, ["items"] = new JArray(_lines.Select(x => x.ToJson()))
                };
                var result = _workspace.SaveInvoice(draft, _editId, _newProducts, _newCategory, _userName);
                MessageBox.Show("تم حفظ الفاتورة " + (string)result.Invoice["number"] + " وترحيل القيد وحركات المخزون محلياً إلى طابور مزامنة Firebase.", "تم الحفظ", MessageBoxButton.OK, MessageBoxImage.Information);
                DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "لم يتم حفظ الفاتورة", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; }
            else if (e.Key == Key.F1) { cmbKind.Focus(); e.Handled = true; }
            else if (e.Key == Key.Enter && !(gridItems.IsKeyboardFocusWithin)) { AddLine_Click(this, new RoutedEventArgs()); e.Handled = true; }
        }
        private static double N(JObject o, string key) { return o == null || o[key] == null ? 0 : MoneyMath.Safe(o[key]); }
        private static double NText(string text, double fallback) { double n; return Double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out n) || Double.TryParse(text, NumberStyles.Any, CultureInfo.CurrentCulture, out n) ? n : fallback; }

        public sealed class PickItem
        {
            public string Id { get; private set; } public string Name { get; private set; }
            public PickItem(string id, string name) { Id = id ?? ""; Name = name ?? ""; }
        }
        public sealed class ProductPick
        {
            public string Id { get; private set; } public string Name { get; private set; } public string Barcode { get; private set; }
            public string Unit { get; private set; } public double SalePrice { get; private set; } public double PurchasePrice { get; private set; }
            public string Display { get { return Name + (String.IsNullOrWhiteSpace(Barcode) ? "" : " • " + Barcode); } }
            public JObject Product { get; private set; }
            public ProductPick(JObject product) { Product = (JObject)product.DeepClone(); Id = (string)product["id"] ?? ""; Name = (string)product["name"] ?? ""; Barcode = (string)product["barcode"] ?? ""; Unit = (string)product["unit"] ?? "حبة"; SalePrice = N(product, "salePrice"); PurchasePrice = N(product, "purchasePrice"); }
        }
    }

    public sealed class InvoiceLineRow : INotifyPropertyChanged
    {
        private double _qty, _price, _discount;
        public string ProductId { get; set; } public string Name { get; set; } public string Unit { get; set; } public string Barcode { get; set; }
        public double Cost { get; set; } public JObject ProductSnapshot { get; set; }
        public double Qty { get { return _qty; } set { _qty = value; OnChanged("Qty"); OnChanged("Total"); } }
        public double Quantity { get { return Qty; } set { Qty = value; } }
        public double Price { get { return _price; } set { _price = value; OnChanged("Price"); OnChanged("Total"); } }
        public double Discount { get { return _discount; } set { _discount = value; OnChanged("Discount"); OnChanged("Total"); } }
        public double Total { get { return Math.Max(0, Qty * Price - Discount); } }
        public event PropertyChangedEventHandler PropertyChanged;
        private void OnChanged(string p) { var h = PropertyChanged; if (h != null) h(this, new PropertyChangedEventArgs(p)); }
        public JObject ToJson() { return new JObject { ["productId"] = ProductId, ["name"] = Name, ["unit"] = Unit, ["qty"] = Qty, ["price"] = Price, ["cost"] = Cost, ["discount"] = Discount, ["total"] = Total, ["barcode"] = Barcode }; }
    }
}
