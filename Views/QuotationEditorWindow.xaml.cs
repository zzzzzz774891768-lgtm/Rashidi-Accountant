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
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class QuotationEditorWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly IList<JObject> _products;
        private readonly JObject _existing;
        private readonly string _userName;
        private readonly ObservableCollection<QuotationLineRow> _lines = new ObservableCollection<QuotationLineRow>();
        public ObservableCollection<QuotationLineRow> Lines { get { return _lines; } }

        public QuotationEditorWindow(AccountingWorkspaceService workspace, JObject existing, string userName)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _existing = existing == null ? null : (JObject)existing.DeepClone();
            _userName = userName ?? "";
            _products = workspace.ReadCollection("products").Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived")).ToList();
            InitializeComponent(); DataContext = this;
            cmbParty.ItemsSource = workspace.ReadCollection("accounts").Where(a => (string)a["category"] == "customer" && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")).Select(a => new PartyPick((string)a["id"], (string)a["name"])).ToList();
            cmbProduct.ItemsSource = _products.Select(p => new ProductPick(p)).ToList();
            txtDate.Text = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            txtValidUntil.Text = DateTime.Today.AddDays(14).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (_existing != null) LoadExisting();
            else txtNumber.Text = "Q-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            UpdateTotal();
        }

        private void LoadExisting()
        {
            txtTitle.Text = "تعديل عرض سعر " + ((string)_existing["number"] ?? "");
            txtNumber.Text = (string)_existing["number"] ?? "";
            txtDate.Text = (string)_existing["date"] ?? txtDate.Text;
            txtValidUntil.Text = (string)_existing["validUntil"] ?? txtValidUntil.Text;
            txtNotes.Text = (string)_existing["notes"] ?? "";
            foreach (var p in cmbParty.Items.OfType<PartyPick>()) if (p.Id == (string)_existing["partyId"]) cmbParty.SelectedItem = p;
            foreach (var item in (_existing["items"] as JArray ?? new JArray()).OfType<JObject>())
                _lines.Add(new QuotationLineRow { ProductId = (string)item["productId"] ?? "", Name = (string)item["name"] ?? "", Qty = N(item, "qty"), Price = N(item, "price"), Discount = N(item, "discount") });
        }

        private void Product_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            var code = cmbProduct.Text.Trim();
            var product = _products.FirstOrDefault(p => String.Equals((string)p["barcode"], code, StringComparison.OrdinalIgnoreCase))
                ?? _products.FirstOrDefault(p => String.Equals((string)p["name"], code, StringComparison.OrdinalIgnoreCase));
            if (product != null)
            {
                cmbProduct.SelectedItem = cmbProduct.Items.OfType<ProductPick>().FirstOrDefault(p => p.Id == (string)product["id"]);
                txtPrice.Text = N(product, "salePrice").ToString(CultureInfo.InvariantCulture);
                try { Console.Beep(2600, 90); } catch { }
                AddLine_Click(this, new RoutedEventArgs());
            }
            else MessageBox.Show("الصنف غير موجود في قائمة المنتجات.");
            e.Handled = true;
        }

        private void AddLine_Click(object sender, RoutedEventArgs e)
        {
            var product = cmbProduct.SelectedItem as ProductPick;
            if (product == null) { MessageBox.Show("اختر صنفاً من القائمة."); return; }
            var qty = Parse(txtQty.Text, 0); var price = Parse(txtPrice.Text, 0); var discount = Parse(txtDiscount.Text, 0);
            if (qty <= 0 || price < 0 || discount < 0 || discount > qty * price) { MessageBox.Show("الكمية والسعر والخصم غير صالحين."); return; }
            _lines.Add(new QuotationLineRow { ProductId = product.Id, Name = product.Name, Qty = qty, Price = price, Discount = discount });
            txtQty.Text = "1"; txtDiscount.Text = "0"; cmbProduct.SelectedItem = null; cmbProduct.Text = ""; UpdateTotal();
        }

        private void RemoveLine_Click(object sender, RoutedEventArgs e)
        {
            var row = gridItems.SelectedItem as QuotationLineRow; if (row != null) _lines.Remove(row); UpdateTotal();
        }

        private void UpdateTotal() { if (txtTotal != null) txtTotal.Text = "الإجمالي: " + _lines.Sum(x => x.Total).ToString("N2", CultureInfo.InvariantCulture); }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_lines.Count == 0) throw new InvalidOperationException("أضف بنداً واحداً على الأقل.");
                var party = cmbParty.SelectedItem as PartyPick;
                DateTime date, until;
                if (!DateTime.TryParseExact(txtDate.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) throw new InvalidOperationException("تاريخ العرض غير صالح.");
                if (!DateTime.TryParseExact(txtValidUntil.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out until)) throw new InvalidOperationException("تاريخ انتهاء العرض غير صالح.");
                var id = _existing == null ? "QUO-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) : (string)_existing["id"];
                var quotation = new JObject {
                    ["id"] = id, ["number"] = String.IsNullOrWhiteSpace(txtNumber.Text) ? "Q-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") : txtNumber.Text.Trim(),
                    ["date"] = date.ToString("yyyy-MM-dd"), ["partyId"] = party == null ? "" : party.Id,
                    ["partyName"] = party == null ? "" : party.Name,
                    ["items"] = new JArray(_lines.Select(x => x.ToJson())), ["total"] = _lines.Sum(x => x.Total),
                    ["validUntil"] = until.ToString("yyyy-MM-dd"), ["status"] = _existing == null ? "active" : ((string)_existing["status"] ?? "active"),
                    ["notes"] = txtNotes.Text, ["isDeleted"] = false, ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
                _workspace.SaveQuotation(quotation);
                MessageBox.Show("تم حفظ عرض السعر دون إنشاء حركة مخزون أو قيد مالي.", "حفظ عرض السعر", MessageBoxButton.OK, MessageBoxImage.Information);
                DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حفظ عرض السعر", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; } else if (e.Key == Key.Enter && !gridItems.IsKeyboardFocusWithin) { AddLine_Click(this, new RoutedEventArgs()); e.Handled = true; } }
        private static double Parse(string s, double fallback) { double x; return Double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out x) || Double.TryParse(s, NumberStyles.Any, CultureInfo.CurrentCulture, out x) ? x : fallback; }
        private static double N(JObject o, string k) { return o == null || o[k] == null ? 0 : MoneyMath.Safe(o[k]); }

        public sealed class PartyPick { public string Id { get; private set; } public string Name { get; private set; } public PartyPick(string id, string name) { Id = id; Name = name; } }
        public sealed class ProductPick { public string Id { get; private set; } public string Name { get; private set; } public string Display { get { return Name; } } public ProductPick(JObject p) { Id = (string)p["id"] ?? ""; Name = (string)p["name"] ?? ""; } }
    }

    public sealed class QuotationLineRow : INotifyPropertyChanged
    {
        private double _qty = 1, _price, _discount;
        public string ProductId { get; set; } public string Name { get; set; }
        public double Qty { get { return _qty; } set { _qty = value; Changed("Qty"); Changed("Total"); } }
        public double Price { get { return _price; } set { _price = value; Changed("Price"); Changed("Total"); } }
        public double Discount { get { return _discount; } set { _discount = value; Changed("Discount"); Changed("Total"); } }
        public double Total { get { return Math.Max(0, Qty * Price - Discount); } }
        public event PropertyChangedEventHandler PropertyChanged;
        private void Changed(string name) { var handler = PropertyChanged; if (handler != null) handler(this, new PropertyChangedEventArgs(name)); }
        public JObject ToJson() { return new JObject { ["productId"] = ProductId, ["name"] = Name, ["qty"] = Qty, ["price"] = Price, ["discount"] = Discount, ["total"] = Total }; }
    }
}
