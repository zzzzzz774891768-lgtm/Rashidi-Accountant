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
using Rashidi.Accountant.Windows.Infrastructure;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class InvoiceEditorWindow : Window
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
        private bool _updatingTotals;
        private readonly bool _wholesaleMode;
        private readonly string _initialPartyId;
        private readonly bool _canExportPdf;
        public ObservableCollection<InvoiceLineRow> Lines { get { return _lines; } }

        public InvoiceEditorWindow(AccountingWorkspaceService workspace, string kind, JObject existing, string userName, bool wholesaleMode = false, string initialPartyId = null, bool canExportPdf = true)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _wholesaleMode = wholesaleMode;
            _initialPartyId = initialPartyId ?? String.Empty;
            _canExportPdf = canExportPdf;
            _existing = existing == null ? null : (JObject)existing.DeepClone();
            _editId = existing == null ? null : (string)existing["id"];
            _userName = userName ?? "";
            _initializing = true;
            // The main window seeds an empty room before invoice entry. This best-effort guard also
            // supports direct window construction in local/offline sessions without null lookups.
            try { workspace.EnsureDefaultStructures(); }
            catch (Exception) { /* The picker fallbacks below keep the editor open; save validates the real account/warehouse records. */ }
            _products = workspace.ReadCollection("products").Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived")).ToList();
            _accounts = workspace.ReadCollection("accounts").Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")).ToList();
            _warehouses = workspace.ReadCollection("warehouses").Where(w => !MoneyMath.B(w, "isDeleted")).ToList();
            InitializeComponent(); DataContext = this;
            _lines.CollectionChanged += Lines_CollectionChanged;
            cmbKind.Items.Add(new ComboBoxItem { Content = "بيع", Tag = "sale" });
            cmbKind.Items.Add(new ComboBoxItem { Content = "شراء", Tag = "purchase" });
            cmbKind.Items.Add(new ComboBoxItem { Content = "مرتجع بيع", Tag = "sale_return" });
            var requestedKind = existing == null ? kind : ((string)existing["kind"] ?? kind);
            cmbKind.SelectedItem = cmbKind.Items.Cast<ComboBoxItem>().FirstOrDefault(x => String.Equals((string)x.Tag, requestedKind, StringComparison.OrdinalIgnoreCase)) ?? cmbKind.Items[0];
            cmbPayment.SelectedIndex = 0;
            var cashPicks = _accounts.Where(a => new[] { "cashbox", "bank", "wallet" }.Contains((string)a["category"]))
                .Select(a => new PickItem((string)a["id"], (string)a["name"])).ToList();
            if (cashPicks.Count == 0) cashPicks.Add(new PickItem("ACC-CASH-MAIN", "الصندوق الرئيسي"));
            cmbCash.ItemsSource = cashPicks;
            var warehousePicks = _warehouses.Select(w => new PickItem((string)w["id"], (string)w["name"])).ToList();
            if (warehousePicks.Count == 0) warehousePicks.Add(new PickItem("WH-MAIN", "المخزن الرئيسي"));
            cmbWarehouse.ItemsSource = warehousePicks;
            cmbProduct.ItemsSource = _products.Select(p => new ProductPick(p)).ToList();
            dpDate.SelectedDate = DateTime.Today;
            if (_existing != null) LoadExisting();
            else { txtTitle.Text = "إنشاء فاتورة " + ((ComboBoxItem)cmbKind.SelectedItem).Content + (wholesaleMode ? " جملة" : ""); SelectDefaults(); }
            chkWholesale.IsChecked = _existing != null ? MoneyMath.B(_existing, "isWholesaleSaleV31") : wholesaleMode;
            RefreshWholesaleVisibility();
            RefreshParties();
            SelectDefaults();
            if (!String.IsNullOrWhiteSpace(_initialPartyId)) SelectPick(cmbParty, _initialPartyId);
            _initializing = false;
            ApplyDefaultLineQuantity();
            UpdateTotals(); UpdateNewProductButton();
        }

        private double DefaultLineQuantity()
        {
            if (!String.Equals(Kind, "sale", StringComparison.OrdinalIgnoreCase)) return 1d;
            var store = _workspace.ReadStore() ?? new JObject();
            var enabled = store["defaultQuantityOneOnSaleInvoice"] == null || MoneyMath.B(store, "defaultQuantityOneOnSaleInvoice");
            if (!enabled) return 1d;
            var configured = N(store, "defaultSaleItemQuantity");
            return configured > 0d && !Double.IsNaN(configured) && !Double.IsInfinity(configured) ? configured : 1d;
        }

        private void ApplyDefaultLineQuantity()
        {
            if (txtQty != null) txtQty.Text = DefaultLineQuantity().ToString(CultureInfo.InvariantCulture);
        }

        private bool AutoShowProductPrice()
        {
            var store = _workspace.ReadStore() ?? new JObject();
            return store["autoShowProductPrice"] == null || MoneyMath.B(store, "autoShowProductPrice");
        }

        private string Kind { get { return ((ComboBoxItem)cmbKind.SelectedItem)?.Tag?.ToString() ?? "sale"; } }
        private void LoadExisting()
        {
            txtTitle.Text = "تعديل فاتورة " + (string)_existing["number"];
            dpDate.SelectedDate = ParseStoredDate((string)_existing["date"]); txtNumber.Text = (string)_existing["number"] ?? "";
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
            var store = _workspace.ReadStore() ?? new JObject();
            var defaultCash = store["defaultCashboxId"]?.ToString();
            var defaultWarehouse = store["defaultWarehouseId"]?.ToString();
            if (cmbCash.SelectedItem == null) SelectPick(cmbCash, String.IsNullOrWhiteSpace(defaultCash) ? "ACC-CASH-MAIN" : defaultCash);
            if (cmbWarehouse.SelectedItem == null) SelectPick(cmbWarehouse, String.IsNullOrWhiteSpace(defaultWarehouse) ? "WH-MAIN" : defaultWarehouse);
            if (cmbCash.SelectedItem == null && cmbCash.Items.Count > 0) cmbCash.SelectedIndex = 0;
            if (cmbWarehouse.SelectedItem == null && cmbWarehouse.Items.Count > 0) cmbWarehouse.SelectedIndex = 0;
        }
        private void SelectComboByTag(ComboBox combo, string tag)
        {
            foreach (var item in combo.Items.OfType<ComboBoxItem>()) if ((string)item.Tag == tag) { combo.SelectedItem = item; return; }
        }
        private void SelectPick(ComboBox combo, string id)
        {
            if (combo == null || String.IsNullOrWhiteSpace(id)) return;
            var item = combo.Items.Cast<object>().FirstOrDefault(x => x is PickItem && ((PickItem)x).Id == id);
            if (item != null) combo.SelectedItem = item;
        }
        private void Kind_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // WPF may raise SelectionChanged during InitializeComponent and before ItemsSource is ready.
            if (!IsLoaded || _initializing || cmbKind == null || cmbParty == null || cmbProduct == null) return;
            RefreshParties(); UpdateNewProductButton(); RefreshWholesaleVisibility(); ApplyDefaultLineQuantity();
            if (AutoShowProductPrice())
            {
                foreach (var line in _lines)
                {
                    if (line.ProductSnapshot != null) line.Price = SuggestedPrice(new ProductPick(line.ProductSnapshot));
                }
            }
            UpdateTotals();
        }
        private void RefreshParties()
        {
            if (cmbParty == null || cmbKind == null) return;
            var category = Kind == "purchase" ? "supplier" : "customer";
            var picks = _accounts.Where(a => (string)a["category"] == category || (Kind != "purchase" && (string)a["id"] == "ACC-CUST-CASH"))
                .Select(a => new PickItem((string)a["id"], (string)a["name"])).ToList();
            if (picks.Count == 0 && Kind != "purchase") picks.Add(new PickItem("ACC-CUST-CASH", "عميل نقدي عام"));
            cmbParty.ItemsSource = picks;
            if (_existing != null) SelectPick(cmbParty, (string)_existing["partyId"]);
            if (cmbParty.SelectedItem == null && Kind == "sale") SelectPick(cmbParty, "ACC-CUST-CASH");
        }
        private void Product_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || _initializing || cmbProduct == null || txtPrice == null || txtQty == null || txtLineDiscount == null || txtLineTotal == null) return;
            var pick = cmbProduct.SelectedItem as ProductPick; if (pick == null) return;
            if (AutoShowProductPrice())
                txtPrice.Text = SuggestedPrice(pick).ToString(CultureInfo.InvariantCulture);
            txtLineTotal.Text = (NText(txtQty.Text, 1) * NText(txtPrice.Text, 0) - NText(txtLineDiscount.Text, 0)).ToString(CultureInfo.InvariantCulture);
        }
        private void Product_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            var typed = NormalizeScannedCode(cmbProduct.Text);
            if (typed.Length == 0) { e.Handled = true; return; }
            var candidates = _products.Concat(_newProducts).Where(p => p != null).ToList();
            var match = candidates.FirstOrDefault(p => String.Equals((string)p["barcode"], typed, StringComparison.OrdinalIgnoreCase))
                ?? candidates.FirstOrDefault(p => String.Equals((string)p["code"], typed, StringComparison.OrdinalIgnoreCase))
                ?? candidates.FirstOrDefault(p => !String.IsNullOrWhiteSpace((string)p["name"]) && ((string)p["name"]).IndexOf(typed, StringComparison.OrdinalIgnoreCase) >= 0);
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
        private void RefreshWholesaleVisibility()
        {
            if (chkWholesale == null) return;
            chkWholesale.Visibility = Kind == "sale" ? Visibility.Visible : Visibility.Collapsed;
            if (Kind != "sale") chkWholesale.IsChecked = false;
        }
        private void CompleteProduct_Click(object sender, RoutedEventArgs e)
        {
            if (Kind != "purchase") return;
            var initialName = cmbProduct.Text.Trim();
            var initialPrice = NText(txtPrice.Text, 0);
            var editor = new ProductEditorWindow(_workspace.ReadStore(), initialName, initialPrice,
                _workspace.ReadCollection("warehouses"), _workspace.ReadCollection("products"), String.Empty, false) { Owner = this };
            editor.SetOpeningStockJournalOptionVisible(false);
            editor.SetOpeningQuantityEnabled(false); // The purchase invoice itself supplies the stock; avoid double-counting an opening quantity.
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
            if (qty <= 0 || price < 0 || discount < 0 || discount > qty * price + 0.000001d || Double.IsNaN(qty) || Double.IsInfinity(qty) || Double.IsNaN(price) || Double.IsInfinity(price)) { MessageBox.Show("تحقق من الكمية والسعر والخصم."); return; }
            if (Kind == "sale" && price + 0.000001d < N(pick.Product, "avgCost"))
                txtStatus.Text = "تنبيه: سعر البيع أقل من متوسط تكلفة الصنف (" + N(pick.Product, "avgCost").ToString("N2", CultureInfo.InvariantCulture) + ").";
            else txtStatus.Text = String.Empty;
            var existingLine = discount <= 0.000001d ? _lines.FirstOrDefault(x => x.ProductId == pick.Id && Math.Abs(x.Price - price) <= 0.000001d && Math.Abs(x.Discount) <= 0.000001d) : null;
            if (existingLine != null) existingLine.Qty = existingLine.Qty + qty;
            else _lines.Add(new InvoiceLineRow { ProductId = pick.Id, Name = pick.Name, Unit = pick.Unit, Barcode = pick.Barcode, Qty = qty, Price = price, Discount = discount, Cost = N(pick.Product, "avgCost"), ProductSnapshot = pick.Product });
            // Windows keeps the item-entry row inline (Android uses a popup). Reset it to the configured next-item quantity.
            txtQty.Text = DefaultLineQuantity().ToString(CultureInfo.InvariantCulture); txtLineDiscount.Text = "0"; txtProductReset(); UpdateTotals();
        }
        private void txtProductReset() { cmbProduct.SelectedItem = null; cmbProduct.Text = ""; txtPrice.Text = "0"; txtLineTotal.Text = "0"; cmbProduct.Focus(); }
        private void RemoveLine_Click(object sender, RoutedEventArgs e) { var line = gridItems.SelectedItem as InvoiceLineRow; if (line != null) _lines.Remove(line); UpdateTotals(); }
        private void ApplyLineTotal_Click(object sender, RoutedEventArgs e)
        {
            var qty = NText(txtQty.Text, 0); var discount = NText(txtLineDiscount.Text, 0); var total = NText(txtLineTotal.Text, -1);
            if (qty <= 0 || total < 0) { MessageBox.Show("أدخل كمية وإجمالي بند صالحين."); return; }
            txtPrice.Text = ((total + discount) / qty).ToString(CultureInfo.InvariantCulture);
        }
        private void Totals_TextChanged(object sender, TextChangedEventArgs e) { if (!_initializing && !_updatingTotals) UpdateTotals(); }
        private void LineEntry_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (txtLineTotal == null) return;
            var qty = NText(txtQty.Text, 0); var price = NText(txtPrice.Text, 0); var discount = NText(txtLineDiscount.Text, 0);
            txtLineTotal.Text = Math.Max(0d, qty * price - discount).ToString("0.00", CultureInfo.InvariantCulture);
        }
        private void Payment_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_initializing && IsLoaded) UpdateTotals(); }
        private void WholesaleMode_Click(object sender, RoutedEventArgs e)
        {
            if (_initializing || !IsLoaded || Kind != "sale") return;
            foreach (var line in _lines)
            {
                if (line.ProductSnapshot == null) continue;
                var pick = new ProductPick(line.ProductSnapshot);
                line.Price = SuggestedPrice(pick);
            }
            UpdateTotals();
        }
        private void Lines_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems != null) foreach (InvoiceLineRow line in e.OldItems) line.PropertyChanged -= InvoiceLine_PropertyChanged;
            if (e.NewItems != null) foreach (InvoiceLineRow line in e.NewItems) line.PropertyChanged += InvoiceLine_PropertyChanged;
            if (!_initializing) UpdateTotals();
        }
        private void InvoiceLine_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (!_initializing && !_updatingTotals) UpdateTotals();
        }
        private double SuggestedPrice(ProductPick pick)
        {
            if (pick == null) return 0;
            if (Kind == "purchase") return pick.PurchasePrice;
            if (Kind == "sale" && chkWholesale != null && chkWholesale.IsChecked == true && pick.WholesalePrice > 0) return pick.WholesalePrice;
            return pick.SalePrice;
        }
        private void UpdateTotals()
        {
            if (txtSubtotal == null || _updatingTotals) return;
            _updatingTotals = true;
            try
            {
                var subtotal = (double)MoneyMath.Round((decimal)_lines.Sum(x => x.Total));
                var discount = Math.Max(0d, NText(txtDiscount.Text, 0));
                var netAfterDiscount = Math.Max(0d, subtotal - discount);
                var store = _workspace.ReadStore() ?? new JObject();
                var taxEnabled = MoneyMath.B(store, "taxEnabled");
                var rate = Math.Max(0d, Math.Min(100d, N(store, "taxRate")));
                var taxIncluded = taxEnabled && MoneyMath.B(store, "taxIncluded");
                var tax = 0d;
                if (taxEnabled && rate > 0d)
                    tax = taxIncluded ? netAfterDiscount - (netAfterDiscount / (1d + rate / 100d)) : netAfterDiscount * rate / 100d;
                tax = (double)MoneyMath.Round((decimal)Math.Max(0d, tax));
                var total = taxIncluded ? netAfterDiscount : netAfterDiscount + tax;
                total = (double)MoneyMath.Round((decimal)Math.Max(0d, total));
                var paymentTag = (cmbPayment.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "cash";
                double paid;
                if (paymentTag == "cash") { paid = total; txtPaid.IsReadOnly = true; }
                else if (paymentTag == "credit") { paid = 0d; txtPaid.IsReadOnly = true; }
                else { paid = Math.Max(0d, Math.Min(total, NText(txtPaid.Text, 0))); txtPaid.IsReadOnly = false; }
                var paidText = paid.ToString("0.00", CultureInfo.InvariantCulture);
                if (!txtPaid.IsKeyboardFocusWithin && !String.Equals(txtPaid.Text, paidText, StringComparison.Ordinal)) txtPaid.Text = paidText;
                var taxText = tax.ToString("0.00", CultureInfo.InvariantCulture);
                if (!String.Equals(txtTax.Text, taxText, StringComparison.Ordinal)) txtTax.Text = taxText;
                txtSubtotal.Text = "المجموع: " + subtotal.ToString("N2", CultureInfo.InvariantCulture);
                txtTotal.Text = "الإجمالي: " + total.ToString("N2", CultureInfo.InvariantCulture);
                txtRemaining.Text = "المتبقي: " + Math.Max(0d, total - paid).ToString("N2", CultureInfo.InvariantCulture);
                if (discount > subtotal + 0.000001d) txtStatus.Text = "تنبيه: الخصم العام أكبر من مجموع البنود.";
                else if (!_lines.Any(x => Kind == "sale" && x.Cost > 0 && x.Price + 0.000001d < x.Cost)) txtStatus.Text = String.Empty;
            }
            finally { _updatingTotals = false; }
        }
        private void PreviewDraft_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (gridItems != null)
                {
                    gridItems.CommitEdit(DataGridEditingUnit.Cell, true);
                    gridItems.CommitEdit(DataGridEditingUnit.Row, true);
                }
                if (_lines.Count == 0) throw new InvalidOperationException("أضف بنداً واحداً على الأقل لمعاينة الفاتورة.");
                UpdateTotals();
                var party = cmbParty.SelectedItem as PickItem;
                var payment = (cmbPayment.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "غير محدد";
                var number = String.IsNullOrWhiteSpace(txtNumber.Text) ? "مسودة غير مرقمة" : txtNumber.Text.Trim();
                var kindLabel = Kind == "purchase" ? "فاتورة مشتريات" : Kind == "sale_return" ? "مرتجع مبيعات" : (chkWholesale.IsChecked == true ? "فاتورة مبيعات جملة" : "فاتورة مبيعات");
                var headers = new List<string> { "الصنف", "الوحدة", "الكمية", "سعر الوحدة", "خصم البند", "الإجمالي" };
                var rows = _lines.Select(line => (IList<string>)new List<string>
                {
                    line.Name, line.Unit, line.Qty.ToString("N3", CultureInfo.InvariantCulture), line.Price.ToString("N2", CultureInfo.InvariantCulture),
                    line.Discount.ToString("N2", CultureInfo.InvariantCulture), line.Total.ToString("N2", CultureInfo.InvariantCulture)
                }).ToList();
                var store = _workspace.ReadStore() ?? new JObject();
                var partyName = party == null ? "غير محدد" : party.Name;
                var selectedWarehouse = cmbWarehouse.SelectedItem as PickItem;
                var subtitle = "رقم المستند: " + number + " • التاريخ: " + SelectedDateText() + " • الطرف: " + partyName + " • الدفع: " + payment + " • المخزن: " + (selectedWarehouse == null ? "غير محدد" : selectedWarehouse.Name);
                var showRemaining = store["showRemainingBalanceOnPrint"] == null || MoneyMath.B(store, "showRemainingBalanceOnPrint");
                var summary = txtSubtotal.Text + " • " + txtTotal.Text + " • المدفوع: " + txtPaid.Text +
                    (showRemaining ? " • المتبقي: " + txtRemaining.Text : String.Empty) +
                    " • الخصم العام: " + txtDiscount.Text + " • الضريبة: " + txtTax.Text + " • ملاحظات: " + txtNotes.Text;
                var fileName = kindLabel.Replace(" ", "_") + "_" + (number == "مسودة غير مرقمة" ? "مسودة" : number) + ".pdf";
                Action<string> export = null;
                if (_canExportPdf) export = path => PdfExportService.ExportGridReport(path, First(store, "name", "storeName"), First(store, "address"), First(store, "phone"),
                    kindLabel, subtitle, summary, _userName, headers, rows, store);
                PdfDocumentPreviewWindow.ShowPreview(this, kindLabel, subtitle, summary, headers, rows, fileName, export, store);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تجهيز معاينة الفاتورة", ex, "تعذر تجهيز معاينة الفاتورة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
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
                var paymentTag = (cmbPayment.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "cash";
                var party = cmbParty.SelectedItem as PickItem; var cash = cmbCash.SelectedItem as PickItem; var warehouse = cmbWarehouse.SelectedItem as PickItem;
                if (party == null || cash == null || warehouse == null) throw new InvalidOperationException("حدد الحساب والطريقة والمخزن.");
                var draft = new JObject {
                    ["kind"] = Kind, ["isWholesaleSaleV31"] = Kind == "sale" && chkWholesale.IsChecked == true,
                    ["paymentMethod"] = paymentTag, ["partyId"] = party.Id, ["receiveAccountId"] = cash.Id,
                    ["warehouseId"] = warehouse.Id, ["date"] = SelectedDateText(), ["number"] = txtNumber.Text.Trim(),
                    ["discount"] = NText(txtDiscount.Text, 0), ["tax"] = NText(txtTax.Text, 0), ["paidAmount"] = NText(txtPaid.Text, 0),
                    ["notes"] = txtNotes.Text, ["items"] = new JArray(_lines.Select(x => x.ToJson()))
                };
                var result = _workspace.SaveInvoice(draft, _editId, _newProducts, _newCategory, _userName);
                MessageBox.Show("تم حفظ الفاتورة " + (string)result.Invoice["number"] + " وترحيل القيد وحركات المخزون محلياً إلى طابور مزامنة Firebase.", "تم الحفظ", MessageBoxButton.OK, MessageBoxImage.Information);
                DialogResult = true;
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("لم يتم حفظ الفاتورة", ex, "تعذّرت العملية: لم يتم حفظ الفاتورة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; }
            else if (e.Key == Key.F1 && cmbKind != null) { cmbKind.Focus(); e.Handled = true; }
            else if (e.Key == Key.Enter && gridItems != null && !(gridItems.IsKeyboardFocusWithin)) { AddLine_Click(this, new RoutedEventArgs()); e.Handled = true; }
        }
        private static string NormalizeScannedCode(string value)
        {
            var text = (value ?? String.Empty).Trim();
            return text.Replace("\r", String.Empty).Replace("\n", String.Empty).Replace("\t", String.Empty);
        }
        private static double N(JObject o, string key) { return o == null || o[key] == null ? 0 : MoneyMath.Safe(o[key]); }
        private static double NText(string text, double fallback) { double n; return MoneyMath.TryParseDoubleInput(text, out n) ? n : fallback; }

        public sealed class PickItem
        {
            public string Id { get; private set; } public string Name { get; private set; }
            public PickItem(string id, string name) { Id = id ?? ""; Name = name ?? ""; }
        }
        public sealed class ProductPick
        {
            public string Id { get; private set; } public string Name { get; private set; } public string Barcode { get; private set; }
            public string Unit { get; private set; } public double SalePrice { get; private set; } public double WholesalePrice { get; private set; } public double PurchasePrice { get; private set; }
            public string Display { get { return Name + (String.IsNullOrWhiteSpace(Barcode) ? "" : " • " + Barcode); } }
            public JObject Product { get; private set; }
            public ProductPick(JObject product) { Product = (JObject)product.DeepClone(); Id = (string)product["id"] ?? ""; Name = (string)product["name"] ?? ""; Barcode = (string)product["barcode"] ?? ""; Unit = (string)product["unit"] ?? "حبة"; SalePrice = N(product, "salePrice"); WholesalePrice = N(product, "wholesalePrice"); PurchasePrice = N(product, "purchasePrice"); }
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
