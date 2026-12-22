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
        private JObject _store;
        private string _initialProductId;
        private string _initialWarehouseId;
        private bool _lookupLoaded;
        private bool _saving;
        private bool _closed;
        public StockAdjustmentWindow(AccountingWorkspaceService workspace, bool canManageAccounts, string userName, string initialProductId = null, string initialWarehouseId = null, bool canViewCost = true)
        {
            InitializeComponent(); _workspace = workspace ?? throw new ArgumentNullException("workspace"); _canManageAccounts = canManageAccounts; _userName = userName ?? String.Empty; _canViewCost = canViewCost;
            _products = new List<JObject>(); _warehouses = new List<JObject>(); _store = new JObject();
            _initialProductId = initialProductId ?? String.Empty; _initialWarehouseId = initialWarehouseId ?? String.Empty;
            cmbProduct.IsEnabled = false; cmbWarehouse.IsEnabled = false; if (btnSaveAdjustment != null) btnSaveAdjustment.IsEnabled = false;
            txtCurrent.Text = "جارٍ تحميل بيانات المخزون...";
            cmbProduct.SelectionChanged += (s, e) => UpdateQuantity(); cmbWarehouse.SelectionChanged += (s, e) => UpdateQuantity(); txtNewQty.TextChanged += (s, e) => UpdateQuantity();
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) { if (_saving) { e.Handled = true; return; } if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = false; Close(); } if (e.Key == Key.Enter && _lookupLoaded && !_saving) Save_Click(this, new RoutedEventArgs()); };
            Closed += (s, e) => { _closed = true; };
            Loaded += async (s, e) => await LoadLookupDataAsync();
        }

        private async System.Threading.Tasks.Task LoadLookupDataAsync()
        {
            try
            {
                var snapshot = await System.Threading.Tasks.Task.Run(() => new
                {
                    Products = _workspace.ReadCollection("products").Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isComposite")).ToList(),
                    Warehouses = _workspace.ReadCollection("warehouses").Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived")).ToList(),
                    Store = _workspace.ReadStore()
                });
                if (_closed || !IsLoaded) return;
                _products.Clear(); _products.AddRange(snapshot.Products);
                _warehouses.Clear(); _warehouses.AddRange(snapshot.Warehouses);
                _store = snapshot.Store ?? new JObject();
                cmbProduct.ItemsSource = _products.Select(x => new Choice { Id = S(x, "id"), Display = S(x, "name") + " • " + S(x, "id") }).ToList();
                var wh = _warehouses.Select(x => new Choice { Id = S(x, "id"), Display = S(x, "name") }).ToList();
                if (wh.Count == 0) wh.Add(new Choice { Id = "WH-MAIN", Display = "المخزن الرئيسي" });
                cmbWarehouse.ItemsSource = wh;
                cmbWarehouse.SelectedValue = String.IsNullOrWhiteSpace(_initialWarehouseId) ? "WH-MAIN" : _initialWarehouseId;
                if (!String.IsNullOrWhiteSpace(_initialProductId) && _products.Any(x => S(x, "id") == _initialProductId)) cmbProduct.SelectedValue = _initialProductId;
                else if (_products.Count > 0) cmbProduct.SelectedIndex = 0;
                cmbProduct.IsEnabled = true; cmbWarehouse.IsEnabled = true; if (btnSaveAdjustment != null) btnSaveAdjustment.IsEnabled = true; _lookupLoaded = true;
                UpdateQuantity();
            }
            catch (Exception ex)
            {
                ErrorReporter.ReportOperational("تعذر تحميل بيانات تسوية المخزون", ex, "تعذر تحميل بيانات المخزون. لم يتم تنفيذ أي تسوية.");
                if (btnSaveAdjustment != null) btnSaveAdjustment.IsEnabled = false;
            }
        }
        private void UpdateQuantity()
        {
            var id = cmbProduct.SelectedValue == null ? "" : cmbProduct.SelectedValue.ToString(); var wh = cmbWarehouse.SelectedValue == null ? "WH-MAIN" : cmbWarehouse.SelectedValue.ToString();
            var p = _products.FirstOrDefault(x => S(x, "id") == id); if (p == null) { txtCurrent.Text = "—"; txtImpact.Text = ""; return; }
            var map = p["warehouseQty"] as JObject;
            var hasMap = map != null && map.Properties().Any(x => x.Value != null && x.Value.Type != JTokenType.Null);
            var current = hasMap ? (map[wh] == null ? 0d : MoneyMath.Safe(map[wh])) : wh == "WH-MAIN" ? MoneyMath.D(p, "currentQty") : 0d;
            txtCurrent.Text = current.ToString("0.###", CultureInfo.InvariantCulture);
            double desired; var unitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(p, _store, 0);
            txtImpact.Text = !_canViewCost ? "أثر القيمة مخفي حسب الصلاحية" : MoneyMath.TryParseDoubleInput(txtNewQty.Text, out desired) ? "أثر القيمة التقريبي: " + ((desired - current) * unitCost).ToString("N2", CultureInfo.InvariantCulture) : "أدخل الكمية الفعلية لمعرفة أثر القيمة.";
        }
        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_saving || _closed || !_lookupLoaded || !IsLoaded) return;
            _saving = true; if (btnSaveAdjustment != null) btnSaveAdjustment.IsEnabled = false;
            try
            {
                double qty;
                if (!MoneyMath.TryParseDoubleInput(txtNewQty.Text, out qty) || Double.IsNaN(qty) || Double.IsInfinity(qty) || qty < 0d)
                    throw new InvalidOperationException("أدخل كمية فعلية صحيحة غير سالبة.");
                if (cmbProduct.SelectedValue == null || cmbWarehouse.SelectedValue == null)
                    throw new InvalidOperationException("اختر الصنف والمخزن أولاً.");
                var productId = cmbProduct.SelectedValue.ToString();
                var warehouseId = cmbWarehouse.SelectedValue.ToString();
                var reason = txtReason.Text;
                await _workspace.AdjustStockAsync(productId, warehouseId, qty, reason, _canManageAccounts, _userName);
                if (_closed || !IsLoaded) return;
                _saving = false;
                if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = true;
                else Close();
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر اعتماد تسوية الجرد", ex, "تعذر اعتماد تسوية الجرد. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            finally { _saving = false; if (btnSaveAdjustment != null && IsLoaded) btnSaveAdjustment.IsEnabled = _lookupLoaded; }
        }
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e) { if (_saving) { e.Cancel = true; return; } base.OnClosing(e); }
        private void Cancel_Click(object sender, RoutedEventArgs e) { if (_saving) return; if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = false; Close(); }
        private static string S(JObject o, string key) { return o == null || o[key] == null ? "" : o[key].ToString(); }
        private sealed class Choice { public string Id { get; set; } public string Display { get; set; } }
    }
}
