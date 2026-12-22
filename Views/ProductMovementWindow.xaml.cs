using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public sealed class ProductMovementRow
    {
        public string Date { get; set; }
        public string Warehouse { get; set; }
        public string WarehouseId { get; set; }
        public string Type { get; set; }
        public string Reference { get; set; }
        public string Incoming { get; set; }
        public string Outgoing { get; set; }
        public string Balance { get; set; }
        public string Notes { get; set; }
    }

    public partial class ProductMovementWindow : Window
    {
        private readonly JObject _product;
        private readonly List<JObject> _movements;
        private readonly List<ProductMovementRow> _allRows = new List<ProductMovementRow>();
        private bool _loaded;
        private readonly JObject _store;
        private readonly string _userName;
        private readonly bool _canExportPdf;

        public ProductMovementWindow(JObject product, IEnumerable<JObject> movements, IEnumerable<JObject> warehouses, JObject store = null, string userName = null, bool canExportPdf = true)
        {
            InitializeComponent();
            _product = product == null ? new JObject() : (JObject)product.DeepClone();
            _store = store == null ? new JObject() : (JObject)store.DeepClone();
            _userName = userName ?? String.Empty;
            _canExportPdf = canExportPdf;
            _movements = (movements ?? Enumerable.Empty<JObject>()).Where(x => x != null && !Flag(x, "isDeleted") && !Flag(x, "isArchived") && S(x, "productId") == S(_product, "id")).Select(x => (JObject)x.DeepClone()).ToList();
            txtProductName.Text = S(_product, "name", "الصنف");
            txtProductInfo.Text = "الكود: " + S(_product, "barcode", S(_product, "code", "—")) + "   •   الوحدة: " + S(_product, "unit", "حبة");
            var activeWarehouses = (warehouses ?? Enumerable.Empty<JObject>()).Where(x => x != null && !Flag(x, "isDeleted") && !Flag(x, "isArchived")).ToList();
            activeWarehouses.Insert(0, new JObject { ["id"] = "all", ["name"] = "كل المخازن" });
            cmbWarehouse.ItemsSource = activeWarehouses.Select(x => new WarehouseChoice { Id = S(x, "id"), Name = S(x, "name", S(x, "id")) }).ToList();
            cmbWarehouse.DisplayMemberPath = "Name"; cmbWarehouse.SelectedValuePath = "Id"; cmbWarehouse.SelectedValue = "all";
            BuildRows(); _loaded = true; ApplyFilter();
        }

        private void BuildRows()
        {
            _allRows.Clear();
            var stockMap = _product["warehouseQty"] as JObject;
            if (stockMap == null || stockMap.Properties().Count() == 0)
                stockMap = new JObject { ["WH-MAIN"] = Num(_product, "currentQty") };
            var grouped = _movements.GroupBy(x => S(x, "warehouseId", "WH-MAIN"));
            foreach (var group in grouped)
            {
                var list = group.OrderBy(x => S(x, "date")).ThenBy(x => S(x, "time")).ThenBy(x => S(x, "id")).ToList();
                var finalQty = Num(stockMap, group.Key);
                var deltaTotal = list.Sum(x => Num(x, "qtyChange"));
                var running = finalQty - deltaTotal;
                foreach (var movement in list)
                {
                    var delta = Num(movement, "qtyChange");
                    running += delta;
                    _allRows.Add(new ProductMovementRow
                    {
                        Date = S(movement, "date") + (String.IsNullOrWhiteSpace(S(movement, "time")) ? "" : " " + S(movement, "time")),
                        WarehouseId = group.Key,
                        Warehouse = group.Key,
                        Type = MovementTypeLabel(S(movement, "type", "stock")),
                        Reference = S(movement, "docRef", S(movement, "id")),
                        Incoming = delta > 0 ? F(delta) : "—",
                        Outgoing = delta < 0 ? F(Math.Abs(delta)) : "—",
                        Balance = F(running),
                        Notes = S(movement, "notes")
                    });
                }
            }
            _allRows.Sort((a, b) => String.Compare(a.Date, b.Date, StringComparison.Ordinal));
            var totalIn = _movements.Where(x => Num(x, "qtyChange") > 0).Sum(x => Num(x, "qtyChange"));
            var totalOut = _movements.Where(x => Num(x, "qtyChange") < 0).Sum(x => Math.Abs(Num(x, "qtyChange")));
            txtIn.Text = F(totalIn); txtOut.Text = F(totalOut); txtBalance.Text = F(Num(_product, "currentQty"));
            if (_movements.Count == 0)
            {
                _allRows.Add(new ProductMovementRow { Date = "—", Warehouse = "—", Type = "لا توجد حركات مخزون مسجلة", Reference = "—", Incoming = "—", Outgoing = "—", Balance = F(Num(_product, "currentQty")), Notes = "قد تكون الكمية مستوردة كرصيد افتتاحي قبل إنشاء سجل حركات المخزون." });
            }
        }

        private void ApplyFilter()
        {
            var warehouseId = cmbWarehouse.SelectedValue == null ? "all" : cmbWarehouse.SelectedValue.ToString();
            var q = (txtSearch.Text ?? String.Empty).Trim();
            var rows = _allRows.Where(x => (warehouseId == "all" || x.WarehouseId == warehouseId) &&
                (q.Length == 0 || String.Join(" ", x.Date, x.Type, x.Reference, x.Notes, x.Warehouse).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            var choices = cmbWarehouse.ItemsSource as IEnumerable<WarehouseChoice>;
            if (choices != null) foreach (var row in rows) { var w = choices.FirstOrDefault(x => x.Id == row.WarehouseId); if (w != null) row.Warehouse = w.Name; }
            gridMovements.ItemsSource = rows;
            txtCount.Text = "عدد الحركات: " + rows.Count.ToString(CultureInfo.InvariantCulture);
        }

        private void Warehouse_Changed(object sender, SelectionChangedEventArgs e) { if (_loaded) ApplyFilter(); }
        private void Search_Changed(object sender, TextChangedEventArgs e) { if (_loaded) ApplyFilter(); }
        private void PreviewPdf_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var rows = (gridMovements.ItemsSource as IEnumerable<ProductMovementRow> ?? Enumerable.Empty<ProductMovementRow>()).ToList();
                var headers = new List<string> { "التاريخ", "المخزن", "نوع الحركة", "رقم المستند", "الوارد", "المنصرف", "الرصيد بعد الحركة", "البيان" };
                var values = rows.Select(x => (IList<string>)new List<string> { x.Date, x.Warehouse, x.Type, x.Reference, x.Incoming, x.Outgoing, x.Balance, x.Notes }).ToList();
                var subtitle = "الصنف: " + S(_product, "name") + " • الكود: " + S(_product, "code", S(_product, "barcode")) + " • " + (cmbWarehouse.Text ?? "كل المخازن");
                var summary = "الوارد: " + txtIn.Text + " • المنصرف: " + txtOut.Text + " • الرصيد الحالي: " + txtBalance.Text + " • عدد الحركات المعروضة: " + rows.Count.ToString(CultureInfo.InvariantCulture);
                Action<string> export = null;
                if (_canExportPdf) export = path => PdfExportService.ExportGridReport(path, S(_store, "name", S(_store, "storeName", "محاسب الراشدي")), S(_store, "address"), S(_store, "phone"),
                    "كشف حركة الصنف", subtitle, summary, _userName, headers, values, _store);
                PdfDocumentPreviewWindow.ShowPreview(this, "كشف حركة الصنف", subtitle, summary, headers, values,
                    "حركة_" + S(_product, "name", "الصنف") + ".pdf", export, _store);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تجهيز معاينة حركة الصنف", ex, "تعذر تجهيز معاينة حركة الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        private void Close_Click(object sender, RoutedEventArgs e) { Close(); }
        private static string MovementTypeLabel(string type)
        {
            switch ((type ?? String.Empty).ToLowerInvariant())
            {
                case "opening": return "رصيد افتتاحي";
                case "purchase": case "purchase_in": return "وارد مشتريات";
                case "sale": case "sale_out": return "منصرف مبيعات";
                case "sale_return": case "return_in": case "مرتجع بيع": return "مرتجع مبيعات";
                case "purchase_return": case "return_out": case "مرتجع شراء": return "مرتجع مشتريات";
                case "adjustment_in": return "زيادة جرد";
                case "adjustment_out": return "عجز جرد";
                case "stock_adjustment": return "تسوية مخزنية";
                case "transfer_in": return "تحويل وارد";
                case "transfer_out": return "تحويل صادر";
                default: return "حركة مخزنية";
            }
        }
        private static bool Flag(JObject o, string key)
        {
            if (o == null || String.IsNullOrWhiteSpace(key) || o[key] == null || o[key].Type == JTokenType.Null) return false;
            var token = o[key];
            if (token.Type == JTokenType.Boolean) return token.Value<bool>();
            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
            {
                double numeric;
                return Double.TryParse(token.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out numeric) &&
                    !Double.IsNaN(numeric) && !Double.IsInfinity(numeric) && Math.Abs(numeric) > 0.0000001d;
            }
            var text = token.ToString().Trim();
            return String.Equals(text, "true", StringComparison.OrdinalIgnoreCase) || text == "1";
        }
        private static string S(JObject o, string key, string fallback = "") { return o == null || o[key] == null ? fallback : o[key].ToString(); }
        private static double Num(JObject o, string key) { double value; return o != null && Double.TryParse(S(o, key), NumberStyles.Any, CultureInfo.InvariantCulture, out value) ? value : 0d; }
        private static string F(double value) { return value.ToString("N2", CultureInfo.InvariantCulture); }
        private sealed class WarehouseChoice { public string Id { get; set; } public string Name { get; set; } }
    }
}
