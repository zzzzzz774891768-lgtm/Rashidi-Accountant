using System;
using System.Collections.Generic;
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
    public partial class StockAdjustmentWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly bool _canManageAccounts;
        private readonly bool _canViewCost;
        private readonly string _userName;
        private readonly List<JObject> _products;
        private readonly List<JObject> _warehouses;
        private readonly JObject _store;
        public StockAdjustmentWindow(AccountingWorkspaceService workspace, bool canManageAccounts, string userName, string initialProductId = null, string initialWarehouseId = null, bool canViewCost = true)
        {
            InitializeComponent(); _workspace = workspace; _canManageAccounts = canManageAccounts; _userName = userName; _canViewCost = canViewCost;
            _products = workspace.ReadCollection("products").Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isComposite")).ToList();
            _warehouses = workspace.ReadCollection("warehouses").Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived")).ToList();
            _store = workspace.ReadStore();
            cmbProduct.ItemsSource = _products.Select(x => new Choice { Id = S(x, "id"), Display = S(x, "name") + " • " + S(x, "id") }).ToList();
            var wh = _warehouses.Select(x => new Choice { Id = S(x, "id"), Display = S(x, "name") }).ToList();
            if (wh.Count == 0) wh.Add(new Choice { Id = "WH-MAIN", Display = "المخزن الرئيسي" });
            cmbWarehouse.ItemsSource = wh; cmbWarehouse.SelectedValue = String.IsNullOrWhiteSpace(initialWarehouseId) ? "WH-MAIN" : initialWarehouseId;
            cmbProduct.SelectionChanged += (s, e) => UpdateQuantity(); cmbWarehouse.SelectionChanged += (s, e) => UpdateQuantity();
            if (!String.IsNullOrWhiteSpace(initialProductId) && _products.Any(x => S(x, "id") == initialProductId)) cmbProduct.SelectedValue = initialProductId;
            else if (_products.Count > 0) cmbProduct.SelectedIndex = 0;
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) { DialogResult = false; Close(); } if (e.Key == Key.Enter) Save_Click(this, new RoutedEventArgs()); };
            UpdateQuantity();
        }
        private void UpdateQuantity()
        {
            var id = cmbProduct.SelectedValue == null ? "" : cmbProduct.SelectedValue.ToString(); var wh = cmbWarehouse.SelectedValue == null ? "WH-MAIN" : cmbWarehouse.SelectedValue.ToString();
            var p = _products.FirstOrDefault(x => S(x, "id") == id); if (p == null) { txtCurrent.Text = "—"; txtImpact.Text = ""; return; }
            var map = p["warehouseQty"] as JObject; var current = map != null && map[wh] != null ? MoneyMath.Safe(map[wh]) : wh == "WH-MAIN" ? MoneyMath.D(p, "currentQty") : 0d;
            txtCurrent.Text = current.ToString("0.###", CultureInfo.InvariantCulture);
            double desired; var unitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(p, _store, 0);
            txtImpact.Text = !_canViewCost ? "أثر القيمة مخفي حسب الصلاحية" : MoneyMath.TryParseDoubleInput(txtNewQty.Text, out desired) ? "أثر القيمة التقريبي: " + ((desired - current) * unitCost).ToString("N2", CultureInfo.InvariantCulture) : "أدخل الكمية الفعلية لمعرفة أثر القيمة.";
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                double qty; if (!MoneyMath.TryParseDoubleInput(txtNewQty.Text, out qty)) throw new InvalidOperationException("أدخل كمية فعلية صحيحة.");
                _workspace.AdjustStock(cmbProduct.SelectedValue == null ? "" : cmbProduct.SelectedValue.ToString(), cmbWarehouse.SelectedValue == null ? "WH-MAIN" : cmbWarehouse.SelectedValue.ToString(), qty, txtReason.Text, _canManageAccounts, _userName);
                DialogResult = true; Close();
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر اعتماد تسوية الجرد", ex, "تعذر اعتماد تسوية الجرد. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; Close(); }
        private static string S(JObject o, string key) { return o == null || o[key] == null ? "" : o[key].ToString(); }
        private sealed class Choice { public string Id { get; set; } public string Display { get; set; } }
    }
}
