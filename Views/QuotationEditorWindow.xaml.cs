using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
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

        /// <summary>تاريخ مخزَّن → تقويم (أداة موحّدة في DatePickerHelper).</summary>
        private static DateTime? ParseStoredDate(string storedValue)
        {
            return Rashidi.Accountant.Windows.Services.DatePickerHelper.Parse(storedValue);
        }

        /// <summary>التاريخ المختار → نص yyyy-MM-dd للتخزين.</summary>
        private string SelectedDateText()
        {
            return Rashidi.Accountant.Windows.Services.DatePickerHelper.ToStoredText(dpDate);
        }
        private readonly AccountingWorkspaceService _workspace;
        private readonly IList<JObject> _products;
        private readonly JObject _existing;
        private readonly string _userName;
        private readonly bool _canExportPdf;
        private readonly ObservableCollection<QuotationLineRow> _lines = new ObservableCollection<QuotationLineRow>();
        private bool _updatingTotal;
        public ObservableCollection<QuotationLineRow> Lines { get { return _lines; } }

        public QuotationEditorWindow(AccountingWorkspaceService workspace, JObject existing, string userName, bool canExportPdf = true)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _existing = existing == null ? null : (JObject)existing.DeepClone();
            _userName = userName ?? "";
            _canExportPdf = canExportPdf;
            _products = workspace.ReadCollection("products").Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived")).ToList();
            InitializeComponent(); DataContext = this;
            _lines.CollectionChanged += Lines_CollectionChanged;
            cmbParty.ItemsSource = workspace.ReadCollection("accounts").Where(a => (string)a["category"] == "customer" && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")).Select(a => new PartyPick((string)a["id"], (string)a["name"])).ToList();
            cmbProduct.ItemsSource = _products.Select(p => new ProductPick(p)).ToList();
            dpDate.SelectedDate = DateTime.Today;
            txtValidUntil.Text = DateTime.Today.AddDays(14).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (_existing != null) LoadExisting();
            else txtNumber.Text = String.Empty;
            UpdateTotal();
        }

        private void LoadExisting()
        {
            txtTitle.Text = "تعديل عرض سعر " + ((string)_existing["number"] ?? "");
            txtNumber.Text = (string)_existing["number"] ?? "";
            dpDate.SelectedDate = ParseStoredDate((string)_existing["date"]);
            txtValidUntil.Text = (string)_existing["validUntil"] ?? txtValidUntil.Text;
            txtNotes.Text = (string)_existing["notes"] ?? "";
            foreach (var p in cmbParty.Items.OfType<PartyPick>()) if (p.Id == (string)_existing["partyId"]) cmbParty.SelectedItem = p;
            foreach (var item in (_existing["items"] as JArray ?? new JArray()).OfType<JObject>())
                _lines.Add(new QuotationLineRow { ProductId = (string)item["productId"] ?? "", Name = (string)item["name"] ?? "", Qty = N(item, "qty"), Price = N(item, "price"), Discount = N(item, "discount") });
        }

        private void Product_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            var code = NormalizeScannedCode(cmbProduct.Text);
            if (code.Length == 0) { e.Handled = true; return; }
            var product = _products.FirstOrDefault(p => String.Equals((string)p["barcode"], code, StringComparison.OrdinalIgnoreCase))
                ?? _products.FirstOrDefault(p => String.Equals((string)p["code"], code, StringComparison.OrdinalIgnoreCase))
                ?? _products.FirstOrDefault(p => !String.IsNullOrWhiteSpace((string)p["name"]) && ((string)p["name"]).IndexOf(code, StringComparison.OrdinalIgnoreCase) >= 0);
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
            var existingLine = _lines.FirstOrDefault(x => x.ProductId == product.Id && Math.Abs(x.Price - price) <= 0.000001d && discount <= 0.000001d && Math.Abs(x.Discount) <= 0.000001d);
            if (existingLine != null) existingLine.Qty += qty;
            else _lines.Add(new QuotationLineRow { ProductId = product.Id, Name = product.Name, Qty = qty, Price = price, Discount = discount });
            txtQty.Text = "1"; txtDiscount.Text = "0"; cmbProduct.SelectedItem = null; cmbProduct.Text = ""; UpdateTotal();
        }

        private void RemoveLine_Click(object sender, RoutedEventArgs e)
        {
            var row = gridItems.SelectedItem as QuotationLineRow; if (row != null) _lines.Remove(row); UpdateTotal();
        }

        private void Lines_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems != null) foreach (QuotationLineRow row in e.OldItems) row.PropertyChanged -= Line_PropertyChanged;
            if (e.NewItems != null) foreach (QuotationLineRow row in e.NewItems) row.PropertyChanged += Line_PropertyChanged;
            UpdateTotal();
        }

        private void Line_PropertyChanged(object sender, PropertyChangedEventArgs e) { UpdateTotal(); }

        private void UpdateTotal()
        {
            if (txtTotal == null || _updatingTotal) return;
            _updatingTotal = true;
            try { txtTotal.Text = "الإجمالي: " + _lines.Sum(x => x.Total).ToString("N2", CultureInfo.InvariantCulture); }
            finally { _updatingTotal = false; }
        }

        private static string NormalizeScannedCode(string value)
        {
            return (value ?? String.Empty).Trim().Replace("\r", String.Empty).Replace("\n", String.Empty).Replace("\t", String.Empty);
        }

        private void PreviewPdf_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                gridItems.CommitEdit(DataGridEditingUnit.Cell, true);
                gridItems.CommitEdit(DataGridEditingUnit.Row, true);
                if (_lines.Count == 0) throw new InvalidOperationException("أضف بنداً واحداً على الأقل لمعاينة عرض السعر.");
                var party = cmbParty.SelectedItem as PartyPick;
                var headers = new List<string> { "الصنف", "الكمية", "السعر", "الخصم", "الإجمالي" };
                var rows = _lines.Select(line => (IList<string>)new List<string>
                {
                    line.Name, line.Qty.ToString("N3", CultureInfo.InvariantCulture), line.Price.ToString("N2", CultureInfo.InvariantCulture),
                    line.Discount.ToString("N2", CultureInfo.InvariantCulture), line.Total.ToString("N2", CultureInfo.InvariantCulture)
                }).ToList();
                var store = _workspace.ReadStore() ?? new JObject();
                var number = String.IsNullOrWhiteSpace(txtNumber.Text) ? "مسودة" : txtNumber.Text.Trim();
                var subtitle = "رقم العرض: " + number + " • التاريخ: " + SelectedDateText() + " • صالح حتى: " + txtValidUntil.Text + " • العميل: " + (party == null ? "غير محدد" : party.Name);
                var summary = txtTotal.Text + " • لا يترتب على عرض السعر أثر مالي أو مخزني قبل تحويله إلى فاتورة • ملاحظات: " + txtNotes.Text;
                Action<string> export = null;
                if (_canExportPdf) export = path => PdfExportService.ExportGridReport(path, First(store, "name", "storeName"), First(store, "address"), First(store, "phone"),
                    "عرض سعر", subtitle, summary, _userName, headers, rows, store);
                PdfDocumentPreviewWindow.ShowPreview(this, "عرض سعر", subtitle, summary, headers, rows, "عرض_سعر_" + number + ".pdf", export, store);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تجهيز معاينة عرض السعر", ex, "تعذر تجهيز معاينة عرض السعر. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private static string First(JObject obj, params string[] keys)
        {
            if (obj == null) return String.Empty;
            foreach (var key in keys) if (obj[key] != null && obj[key].Type != JTokenType.Null && !String.IsNullOrWhiteSpace(obj[key].ToString())) return obj[key].ToString();
            return String.Empty;
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_lines.Count == 0) throw new InvalidOperationException("أضف بنداً واحداً على الأقل.");
                var party = cmbParty.SelectedItem as PartyPick;
                DateTime date, until;
                if (dpDate.SelectedDate == null) throw new InvalidOperationException("اختر تاريخ عرض السعر من التقويم أولاً.");
                date = dpDate.SelectedDate.Value;
                if (!DateTime.TryParseExact(txtValidUntil.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out until)) throw new InvalidOperationException("تاريخ انتهاء العرض غير صالح.");
                if (until.Date < date.Date) throw new InvalidOperationException("تاريخ انتهاء العرض لا يمكن أن يسبق تاريخ إصداره.");
                var id = _existing == null ? "QUO-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) : (string)_existing["id"];
                var quotation = new JObject {
                    ["id"] = id, ["number"] = txtNumber.Text.Trim(),
                    ["date"] = date.ToString("yyyy-MM-dd"), ["partyId"] = party == null ? "" : party.Id,
                    ["partyName"] = party == null ? "" : party.Name,
                    ["items"] = new JArray(_lines.Select(x => x.ToJson())), ["total"] = _lines.Sum(x => x.Total),
                    ["validUntil"] = until.ToString("yyyy-MM-dd"), ["status"] = _existing == null ? "active" : ((string)_existing["status"] ?? "active"),
                    ["isWholesaleSaleV31"] = _existing != null && MoneyMath.B(_existing, "isWholesaleSaleV31"),
                    ["notes"] = txtNotes.Text, ["isDeleted"] = false, ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
                _workspace.SaveQuotation(quotation);
                MessageBox.Show("تم حفظ عرض السعر دون إنشاء حركة مخزون أو قيد مالي.", "حفظ عرض السعر", MessageBoxButton.OK, MessageBoxImage.Information);
                DialogResult = true;
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ عرض السعر", ex, "تعذر حفظ عرض السعر. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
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
