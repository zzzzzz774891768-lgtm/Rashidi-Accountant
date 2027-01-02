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
        private IList<JObject> _products = new List<JObject>();
        private IList<JObject> _accounts = new List<JObject>();
        private IList<JObject> _warehouses = new List<JObject>();
        private System.Threading.CancellationTokenSource _lookupCancellation;
        private bool _lookupsLoaded;
        private bool _windowClosed;
        private bool _saveInProgress;
        private readonly List<JObject> _newProducts = new List<JObject>();
        private List<ProductPick> _allProductPicks = new List<ProductPick>();
        private TextBox _productSearchEditor;
        private System.Windows.Threading.DispatcherTimer _productSearchDebounceTimer;
        private string _pendingProductSearchText = String.Empty;
        private bool _updatingProductSuggestions;
        private bool _invoiceNumberProgrammaticUpdate;
        private bool _invoiceNumberManuallyEdited;
        private IList<JObject> _invoiceNumberSnapshot = new List<JObject>();
        private JObject _storeSnapshot = new JObject();
        private readonly ObservableCollection<InvoiceLineRow> _lines = new ObservableCollection<InvoiceLineRow>();
        private readonly JObject _existing;
        private string _newCategory;
        private bool _initializing;
        private bool _updatingTotals;
        private readonly string _initialPartyId;
        private readonly bool _canExportPdf;
        private readonly bool _canSale;
        private readonly bool _canPurchase;
        private readonly bool _canReturn;
        private readonly bool _canWholesale;
        private readonly bool _canManageProducts;
        private readonly bool _canViewProductCost;
        public ObservableCollection<InvoiceLineRow> Lines { get { return _lines; } }

        public InvoiceEditorWindow(AccountingWorkspaceService workspace, string kind, JObject existing, string userName, bool wholesaleMode = false, string initialPartyId = null, bool canExportPdf = true, bool canSale = true, bool canPurchase = true, bool canReturn = true, bool canWholesale = true, bool canManageProducts = true, bool canViewProductCost = true)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _initialPartyId = initialPartyId ?? String.Empty;
            _canExportPdf = canExportPdf;
            _canSale = canSale;
            _canPurchase = canPurchase;
            _canReturn = canReturn;
            _canWholesale = canWholesale;
            _canManageProducts = canManageProducts;
            _canViewProductCost = canViewProductCost;
            Closing += (s, e) => { if (_saveInProgress) e.Cancel = true; };
            _existing = existing == null ? null : (JObject)existing.DeepClone();
            _editId = existing == null ? null : (string)existing["id"];
            _userName = userName ?? "";
            _initializing = true;
            // لا نقرأ آلاف الأصناف أثناء إنشاء نافذة WPF؛ تُحمَّل القوائم محلياً في الخلفية بعد ظهور النافذة.
            InitializeComponent(); DataContext = this;
            _productSearchDebounceTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _productSearchDebounceTimer.Tick += (s, e) =>
            {
                _productSearchDebounceTimer.Stop();
                ApplyProductSuggestions(_pendingProductSearchText);
            };
            cmbProduct.IsEnabled = false;
            cmbProduct.ToolTip = "جارٍ تحميل دليل الأصناف المحلي...";
            Closed += (s, e) =>
            {
                _windowClosed = true;
                if (_productSearchDebounceTimer != null) _productSearchDebounceTimer.Stop();
                if (_lookupCancellation != null) { try { _lookupCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            };
            Loaded += async (s, e) =>
            {
                AttachProductSearchEditor();
                await LoadLookupDataAsync();
                AttachProductSearchEditor();
            };
            _lines.CollectionChanged += Lines_CollectionChanged;
            var requestedKind = existing == null ? kind : ((string)existing["kind"] ?? kind);
            if (_canSale || String.Equals(requestedKind, "sale", StringComparison.OrdinalIgnoreCase))
                cmbKind.Items.Add(new ComboBoxItem { Content = "بيع", Tag = "sale" });
            if (_canPurchase || String.Equals(requestedKind, "purchase", StringComparison.OrdinalIgnoreCase))
                cmbKind.Items.Add(new ComboBoxItem { Content = "شراء", Tag = "purchase" });
            if (_canReturn || String.Equals(requestedKind, "sale_return", StringComparison.OrdinalIgnoreCase))
                cmbKind.Items.Add(new ComboBoxItem { Content = "مرتجع بيع", Tag = "sale_return" });
            if (cmbKind.Items.Count == 0)
                cmbKind.Items.Add(new ComboBoxItem { Content = "بيع", Tag = "sale" });
            cmbKind.SelectedItem = cmbKind.Items.Cast<ComboBoxItem>().FirstOrDefault(x => String.Equals((string)x.Tag, requestedKind, StringComparison.OrdinalIgnoreCase)) ?? cmbKind.Items[0];
            cmbPayment.SelectedIndex = 0;
            var cashPicks = _accounts.Where(a => new[] { "cashbox", "bank", "wallet" }.Contains((string)a["category"]))
                .Select(a => new PickItem((string)a["id"], (string)a["name"])).ToList();
            if (cashPicks.Count == 0) cashPicks.Add(new PickItem("ACC-CASH-MAIN", "الصندوق الرئيسي"));
            cmbCash.ItemsSource = cashPicks;
            var warehousePicks = _warehouses.Select(w => new PickItem((string)w["id"], (string)w["name"])).ToList();
            if (warehousePicks.Count == 0) warehousePicks.Add(new PickItem("WH-MAIN", "المخزن الرئيسي"));
            cmbWarehouse.ItemsSource = warehousePicks;
            cmbProduct.ItemsSource = new List<ProductPick>();
            dpDate.SelectedDate = DateTime.Today;
            if (_existing != null) LoadExisting();
            else { txtTitle.Text = "إنشاء فاتورة " + ((ComboBoxItem)cmbKind.SelectedItem).Content + (wholesaleMode ? " جملة" : ""); SelectDefaults(); }
            chkWholesale.IsChecked = _existing != null ? MoneyMath.B(_existing, "isWholesaleSaleV31") : (wholesaleMode && _canWholesale);
            RefreshWholesaleVisibility();
            RefreshParties();
            SelectDefaults();
            if (!String.IsNullOrWhiteSpace(_initialPartyId)) SelectPick(cmbParty, _initialPartyId);
            _initializing = false;
            ApplyDefaultLineQuantity();
            UpdateTotals(); UpdateNewProductButton();
        }


        private async System.Threading.Tasks.Task LoadLookupDataAsync()
        {
            if (_windowClosed || _lookupsLoaded) return;
            if (_lookupCancellation != null) { try { _lookupCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            var cancellation = new System.Threading.CancellationTokenSource();
            _lookupCancellation = cancellation;
            try
            {
                var snapshot = await System.Threading.Tasks.Task.Run(() =>
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    try { _workspace.EnsureDefaultStructures(); } catch (Exception setupError) { System.Diagnostics.Trace.TraceWarning("Invoice lookup default-structure check failed; existing structures will be used: " + setupError.Message); }
                    var workspace = _workspace.ReadWorkspaceSnapshot("products", "accounts", "warehouses", "invoices");
                    cancellation.Token.ThrowIfCancellationRequested();
                    return new InvoiceLookupSnapshot
                    {
                        Store = workspace.Store,
                        Products = workspace.Collections["products"].Where(p => p != null && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived")).ToList(),
                        Accounts = workspace.Collections["accounts"].Where(a => a != null && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")).ToList(),
                        Warehouses = workspace.Collections["warehouses"].Where(w => w != null && !MoneyMath.B(w, "isDeleted")).ToList(),
                        Invoices = workspace.Collections["invoices"].Where(i => i != null).ToList()
                    };
                }, cancellation.Token);
                if (_windowClosed || cancellation.IsCancellationRequested || !IsLoaded) return;
                _initializing = true;
                _products = snapshot.Products; _accounts = snapshot.Accounts; _warehouses = snapshot.Warehouses;
                _invoiceNumberSnapshot = snapshot.Invoices;
                _storeSnapshot = snapshot.Store ?? new JObject();
                cmbProduct.IsEnabled = true;
                cmbProduct.ToolTip = "اكتب جزءاً من اسم الصنف أو الباركود أو الكود، ثم اختر من النتائج؛ تظهر الكمية المتوفرة لكل صنف.";
                var cashPicks = _accounts.Where(a => new[] { "cashbox", "bank", "wallet" }.Contains((string)a["category"]))
                    .Select(a => new PickItem((string)a["id"], (string)a["name"])).ToList();
                if (cashPicks.Count == 0) cashPicks.Add(new PickItem("ACC-CASH-MAIN", "الصندوق الرئيسي"));
                cmbCash.ItemsSource = cashPicks;
                var warehousePicks = _warehouses.Select(w => new PickItem((string)w["id"], (string)w["name"])).ToList();
                if (warehousePicks.Count == 0) warehousePicks.Add(new PickItem("WH-MAIN", "المخزن الرئيسي"));
                cmbWarehouse.ItemsSource = warehousePicks;
                RefreshParties();
                if (_existing != null)
                {
                    SelectPick(cmbParty, (string)_existing["partyId"]);
                    SelectPick(cmbCash, (string)_existing["receiveAccountId"]);
                    SelectPick(cmbWarehouse, (string)_existing["warehouseId"]);
                    foreach (var line in _lines)
                    {
                        var product = _products.FirstOrDefault(x => String.Equals((string)x["id"], line.ProductId, StringComparison.Ordinal));
                        line.ProductSnapshot = product == null ? null : (JObject)product.DeepClone();
                    }
                }
                SelectDefaults();
                if (!String.IsNullOrWhiteSpace(_initialPartyId)) SelectPick(cmbParty, _initialPartyId);
                _lookupsLoaded = true;
                RefreshProductPickCache();
                cmbProduct.ItemsSource = _allProductPicks;
                if (_existing == null) RefreshSuggestedInvoiceNumber();
                _initializing = false;
                UpdateNewProductButton(); ApplyDefaultLineQuantity(); UpdateTotals();
            }
            catch (OperationCanceledException cancelError) { System.Diagnostics.Trace.TraceInformation("Invoice lookup load cancelled: " + cancelError.Message); }
            catch (Exception ex)
            {
                if (!_windowClosed)
                    Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تحميل قوائم الفاتورة", ex, "تعذر تحميل الأصناف والحسابات. لم تتغير بياناتك؛ أغلق النافذة وافتحها بعد التحقق من قاعدة البيانات المحلية.");
            }
            finally
            {
                if (Object.ReferenceEquals(_lookupCancellation, cancellation)) _lookupCancellation = null;
                cancellation.Dispose();
            }
        }

        private sealed class InvoiceLookupSnapshot
        {
            public JObject Store; public List<JObject> Products; public List<JObject> Accounts; public List<JObject> Warehouses; public List<JObject> Invoices;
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

        private void InvoiceNumber_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_invoiceNumberProgrammaticUpdate && !_initializing && _existing == null)
                _invoiceNumberManuallyEdited = true;
        }

        private void RefreshSuggestedInvoiceNumber()
        {
            if (txtNumber == null || _existing != null || _invoiceNumberManuallyEdited || !_lookupsLoaded) return;
            var suggestion = InvoicePostingEngine.SuggestNextInvoiceNumber(_invoiceNumberSnapshot, _storeSnapshot, Kind);
            _invoiceNumberProgrammaticUpdate = true;
            try { txtNumber.Text = suggestion; }
            finally { _invoiceNumberProgrammaticUpdate = false; }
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
                _lines.Add(new InvoiceLineRow
                {
                    ProductId = (string)item["productId"],
                    Name = (string)item["name"],
                    Unit = (string)item["unit"],
                    Barcode = (string)item["barcode"],
                    Qty = N(item, "qty"),
                    Price = N(item, "price"),
                    Discount = N(item, "discount"),
                    Cost = N(item, "cost"),
                    ProductSnapshot = p == null ? null : (JObject)p.DeepClone(),
                    CompositeComponents = item["compositeComponents"] as JArray == null ? null : (JArray)item["compositeComponents"].DeepClone(),
                    CompositeComponentCosts = item["compositeComponentCosts"] as JObject == null ? null : (JObject)item["compositeComponentCosts"].DeepClone(),
                    SourceRecordId = (string)item["sourceRecordId"],
                    SourceType = (string)item["sourceType"]
                });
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
            if (_lookupsLoaded)
            {
                RefreshProductPickCache();
                if (String.IsNullOrWhiteSpace(cmbProduct.Text)) cmbProduct.ItemsSource = _allProductPicks;
                else ApplyProductSuggestions(cmbProduct.Text);
            }
            RefreshSuggestedInvoiceNumber();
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
        private void Warehouse_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_lookupsLoaded || _initializing || cmbProduct == null) return;
            var selectedId = (cmbProduct.SelectedItem as ProductPick)?.Id;
            var query = _productSearchEditor == null ? cmbProduct.Text : _productSearchEditor.Text;
            RefreshProductPickCache();
            if (!String.IsNullOrWhiteSpace(selectedId))
            {
                _updatingProductSuggestions = true;
                try
                {
                    cmbProduct.ItemsSource = _allProductPicks;
                    cmbProduct.SelectedItem = _allProductPicks.FirstOrDefault(x => x.Id == selectedId);
                    cmbProduct.IsDropDownOpen = false;
                }
                finally { _updatingProductSuggestions = false; }
            }
            else ApplyProductSuggestions(query);
        }

        private void RefreshProductPickCache()
        {
            var warehouse = (cmbWarehouse.SelectedItem as PickItem)?.Id ?? "WH-MAIN";
            var all = _products.Concat(_newProducts).ToList();
            _allProductPicks = all.Where(p => p != null && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") &&
                    (Kind != "purchase" || !MoneyMath.B(p, "isComposite")))
                .Select(p => new ProductPick(p, all, warehouse)).ToList();
        }

        private void AttachProductSearchEditor()
        {
            if (cmbProduct == null) return;
            cmbProduct.ApplyTemplate();
            var editor = cmbProduct.Template.FindName("PART_EditableTextBox", cmbProduct) as TextBox;
            if (editor == null || Object.ReferenceEquals(editor, _productSearchEditor)) return;
            if (_productSearchEditor != null) _productSearchEditor.TextChanged -= ProductSearchEditor_TextChanged;
            _productSearchEditor = editor;
            _productSearchEditor.TextChanged += ProductSearchEditor_TextChanged;
        }

        private static string NormalizeProductSearch(string value)
        {
            var text = (value ?? String.Empty).Normalize(System.Text.NormalizationForm.FormKC).Trim();
            var result = new System.Text.StringBuilder(text.Length);
            foreach (var ch in text)
            {
                if (ch >= '\u0660' && ch <= '\u0669') result.Append((char)('0' + ch - '\u0660'));
                else if (ch >= '\u06F0' && ch <= '\u06F9') result.Append((char)('0' + ch - '\u06F0'));
                else if (ch == '\u0640' || ch == '\u200B' || ch == '\u200C' || ch == '\u200D' || ch == '\u2060' || ch == '\uFEFF') continue;
                else result.Append(Char.ToLowerInvariant(ch));
            }
            return result.ToString();
        }

        private void ProductSearchEditor_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_updatingProductSuggestions || !_lookupsLoaded || _initializing) return;
            var editor = sender as TextBox;
            var typed = editor == null ? cmbProduct.Text : editor.Text;
            var selected = cmbProduct.SelectedItem as ProductPick;
            if (selected != null && (String.Equals(typed, selected.Display, StringComparison.Ordinal) || String.Equals(typed, selected.Name, StringComparison.Ordinal)))
            {
                if (_productSearchDebounceTimer != null) _productSearchDebounceTimer.Stop();
                cmbProduct.IsDropDownOpen = false;
                return;
            }
            _pendingProductSearchText = typed ?? String.Empty;
            if (_productSearchDebounceTimer != null)
            {
                _productSearchDebounceTimer.Stop();
                _productSearchDebounceTimer.Start();
            }
            else ApplyProductSuggestions(_pendingProductSearchText);
        }

        private void ApplyProductSuggestions(string text)
        {
            if (cmbProduct == null || !_lookupsLoaded) return;
            var query = NormalizeProductSearch(text);
            if (query.Length == 0)
            {
                _updatingProductSuggestions = true;
                try
                {
                    cmbProduct.ItemsSource = _allProductPicks;
                    cmbProduct.IsDropDownOpen = false;
                }
                finally { _updatingProductSuggestions = false; }
                return;
            }

            var candidates = _products.Concat(_newProducts)
                .Where(p => p != null && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") &&
                    (Kind != "purchase" || !MoneyMath.B(p, "isComposite")))
                .Select(p => new
                {
                    Product = p,
                    Name = NormalizeProductSearch((string)p["name"]),
                    Code = NormalizeProductSearch((string)p["code"]),
                    Barcode = NormalizeProductSearch((string)p["barcode"])
                })
                .Where(x => x.Name.Contains(query) || x.Code.Contains(query) || x.Barcode.Contains(query))
                .OrderBy(x => String.Equals(x.Barcode, query, StringComparison.Ordinal) || String.Equals(x.Code, query, StringComparison.Ordinal) ? 0 :
                    x.Name.StartsWith(query, StringComparison.Ordinal) ? 1 : 2)
                .ThenBy(x => x.Name, StringComparer.Ordinal)
                .Select(x => x.Product).ToList();

            var pickById = _allProductPicks.Where(x => !String.IsNullOrWhiteSpace(x.Id))
                .GroupBy(x => x.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var all = _products.Concat(_newProducts).ToList();
            var warehouse = (cmbWarehouse.SelectedItem as PickItem)?.Id ?? "WH-MAIN";
            var suggestions = candidates.Select(p =>
            {
                ProductPick cached;
                var id = (string)p["id"] ?? String.Empty;
                return pickById.TryGetValue(id, out cached) ? cached : new ProductPick(p, all, warehouse);
            }).ToList();
            var editor = _productSearchEditor;
            var typedText = text ?? String.Empty;
            var caret = editor == null ? typedText.Length : editor.CaretIndex;
            _updatingProductSuggestions = true;
            try
            {
                cmbProduct.ItemsSource = suggestions;
                cmbProduct.SelectedIndex = -1;
                cmbProduct.IsDropDownOpen = suggestions.Count > 0;
                if (editor != null)
                {
                    editor.Text = typedText;
                    var safeCaret = Math.Min(caret, editor.Text.Length);
                    editor.Select(safeCaret, 0);
                    editor.CaretIndex = safeCaret;
                    // Opening an editable ComboBox dropdown can trigger WPF's internal SelectAll()
                    // after this method returns; clear selection on the next Input pass so typing continues cleanly.
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_productSearchEditor == editor && editor.IsKeyboardFocusWithin &&
                            String.Equals(editor.Text, typedText, StringComparison.Ordinal))
                        {
                            var finalCaret = Math.Min(safeCaret, editor.Text.Length);
                            editor.Select(finalCaret, 0);
                            editor.CaretIndex = finalCaret;
                        }
                    }), System.Windows.Threading.DispatcherPriority.Input);
                }
                else cmbProduct.Text = typedText;
                if (txtStatus != null)
                    txtStatus.Text = suggestions.Count == 0 ? "لا توجد أصناف مطابقة للاسم أو الكود أو الباركود." : "نتائج البحث: " + suggestions.Count.ToString(CultureInfo.InvariantCulture) + " صنف. اختر الصنف من القائمة؛ ويمكن تمرير النتائج.";
            }
            finally { _updatingProductSuggestions = false; }
        }

        private void Product_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || _initializing || cmbProduct == null || txtPrice == null || txtQty == null || txtLineDiscount == null || txtLineTotal == null) return;
            var pick = cmbProduct.SelectedItem as ProductPick; if (pick == null) return;
            if (_productSearchDebounceTimer != null) _productSearchDebounceTimer.Stop();
            _pendingProductSearchText = String.Empty;
            cmbProduct.IsDropDownOpen = false;
            if (AutoShowProductPrice())
                txtPrice.Text = SuggestedPrice(pick).ToString(CultureInfo.InvariantCulture);
            txtLineTotal.Text = (NText(txtQty.Text, 1) * NText(txtPrice.Text, 0) - NText(txtLineDiscount.Text, 0)).ToString(CultureInfo.InvariantCulture);
        }
        private void Product_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            var typed = NormalizeScannedCode(cmbProduct.Text);
            if (typed.Length == 0) { e.Handled = true; return; }
            var selectedPick = cmbProduct.SelectedItem as ProductPick;
            if (selectedPick != null && (String.Equals(typed, NormalizeScannedCode(selectedPick.Display), StringComparison.OrdinalIgnoreCase) ||
                String.Equals(typed, NormalizeScannedCode(selectedPick.Name), StringComparison.OrdinalIgnoreCase)))
            {
                AddLine_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            var candidates = _products.Concat(_newProducts).Where(p => p != null && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") &&
                (Kind != "purchase" || !MoneyMath.B(p, "isComposite"))).ToList();
            var barcodeMatches = candidates.Where(p => String.Equals(NormalizeScannedCode((string)p["barcode"]), typed, StringComparison.OrdinalIgnoreCase)).ToList();
            var codeMatches = barcodeMatches.Count > 0 ? new List<JObject>() : candidates.Where(p => String.Equals(NormalizeScannedCode((string)p["code"]), typed, StringComparison.OrdinalIgnoreCase)).ToList();
            var exactMatches = barcodeMatches.Count > 0 ? barcodeMatches : codeMatches;
            if (exactMatches.Count == 0)
                exactMatches = candidates.Where(p => String.Equals(NormalizeScannedCode((string)p["name"]), typed, StringComparison.OrdinalIgnoreCase)).ToList();
            JObject match = exactMatches.Count == 1 ? exactMatches[0] : null;
            if (exactMatches.Count > 1)
            {
                var picker = new ProductBarcodePickerWindow(typed, exactMatches) { Owner = this };
                if (picker.ShowDialog() == true) match = picker.SelectedProduct;
            }
            var looksLikeCode = typed.Length >= 4 && typed.Any(Char.IsDigit) && typed.All(c => Char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '/');
            if (match == null && exactMatches.Count == 0 && !looksLikeCode)
            {
                var partialMatches = candidates.Where(p => !String.IsNullOrWhiteSpace((string)p["name"]) &&
                    NormalizeScannedCode((string)p["name"]).IndexOf(typed, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (partialMatches.Count == 1) match = partialMatches[0];
                else if (partialMatches.Count > 1)
                {
                    if (_productSearchDebounceTimer != null) _productSearchDebounceTimer.Stop();
                    ApplyProductSuggestions(cmbProduct.Text);
                    cmbProduct.IsDropDownOpen = true;
                    e.Handled = true;
                    return;
                }
            }
            if (match != null)
            {
                RefreshProductPickCache();
                cmbProduct.ItemsSource = _allProductPicks;
                var pick = _allProductPicks.FirstOrDefault(x => x.Id == (string)match["id"]);
                if (pick != null) cmbProduct.SelectedItem = pick;
                try { Console.Beep(2600, 90); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                AddLine_Click(this, new RoutedEventArgs());
            }
            else if (Kind == "purchase") { txtPrice.Focus(); txtPrice.SelectAll(); }
            else MessageBox.Show("الصنف أو الباركود غير موجود في المخزن.");
            e.Handled = true;
        }
        private void UpdateNewProductButton() { if (btnNewProduct != null) { var allow = Kind == "purchase" && _canManageProducts; btnNewProduct.Visibility = allow ? Visibility.Visible : Visibility.Collapsed; btnNewProduct.IsEnabled = allow && _lookupsLoaded; } }
        private void RefreshWholesaleVisibility()
        {
            if (chkWholesale == null) return;
            var allowWholesale = Kind == "sale" && _canWholesale;
            chkWholesale.Visibility = allowWholesale ? Visibility.Visible : Visibility.Collapsed;
            if (!allowWholesale && _existing == null) chkWholesale.IsChecked = false;
        }
        private async void CompleteProduct_Click(object sender, RoutedEventArgs e)
        {
            if (!_canManageProducts) { MessageBox.Show("لا تملك صلاحية إدارة الأصناف."); return; }
            if (Kind != "purchase") return;
            var initialName = cmbProduct.Text.Trim();
            var initialPrice = NText(txtPrice.Text, 0);
            btnNewProduct.IsEnabled = false;
            try
            {
                var lookup = await System.Threading.Tasks.Task.Run(() =>
                {
                    var ws = _workspace.ReadWorkspaceSnapshot("warehouses", "products");
                    return new
                    {
                        Store = ws.Store,
                        Warehouses = ws.Collections["warehouses"],
                        Products = ws.Collections["products"]
                    };
                });
                if (_windowClosed || !IsLoaded) return;
                var editor = new ProductEditorWindow(lookup.Store, initialName, initialPrice,
                    lookup.Warehouses, lookup.Products, String.Empty, false) { Owner = this };
                editor.SetOpeningStockJournalOptionVisible(false);
                editor.SetOpeningQuantityEnabled(false); // The purchase invoice itself supplies the stock; avoid double-counting an opening quantity.
                if (editor.ShowDialog() != true) return;
                var product = editor.Product;
                _newProducts.Add(product);
                if (!String.IsNullOrWhiteSpace(editor.NewCategory)) _newCategory = editor.NewCategory;
                RefreshProductPickCache();
                cmbProduct.ItemsSource = _allProductPicks;
                var pick = _allProductPicks.FirstOrDefault(x => x.Id == (string)product["id"]);
                cmbProduct.SelectedItem = pick;
                txtPrice.Text = initialPrice.ToString(CultureInfo.InvariantCulture);
                AddLine_Click(this, new RoutedEventArgs());
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح نموذج الصنف الجديد", ex, "تعذر تحميل بيانات الأصناف. حاول مرة أخرى.");
            }
            finally
            {
                if (!_windowClosed && IsLoaded) UpdateNewProductButton();
            }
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
            if (Double.IsNaN(qty) || Double.IsInfinity(qty) || Double.IsNaN(price) || Double.IsInfinity(price) || Double.IsNaN(discount) || Double.IsInfinity(discount) || Double.IsInfinity(qty * price) || qty <= 0 || price < 0 || discount < 0 || discount > qty * price + 0.000001d) { MessageBox.Show("تحقق من الكمية والسعر والخصم."); return; }
            if (Kind == "sale" && _canViewProductCost && price + 0.000001d < N(pick.Product, "avgCost"))
                txtStatus.Text = "تنبيه: سعر البيع أقل من متوسط تكلفة الصنف (" + N(pick.Product, "avgCost").ToString("N2", CultureInfo.InvariantCulture) + ").";
            else txtStatus.Text = String.Empty;
            var existingLine = discount <= 0.000001d ? _lines.FirstOrDefault(x => x.ProductId == pick.Id && Math.Abs(x.Price - price) <= 0.000001d && Math.Abs(x.Discount) <= 0.000001d) : null;
            if (existingLine != null) existingLine.Qty = existingLine.Qty + qty;
            else _lines.Add(new InvoiceLineRow { ProductId = pick.Id, Name = pick.Name, Unit = pick.Unit, Barcode = pick.Barcode, Qty = qty, Price = price, Discount = discount, Cost = N(pick.Product, "avgCost"), ProductSnapshot = (JObject)pick.Product.DeepClone() });
            // Windows keeps the item-entry row inline (Android uses a popup). Reset it to the configured next-item quantity.
            txtQty.Text = DefaultLineQuantity().ToString(CultureInfo.InvariantCulture); txtLineDiscount.Text = "0"; txtProductReset(); UpdateTotals();
        }
        private void txtProductReset()
        {
            if (_productSearchDebounceTimer != null) _productSearchDebounceTimer.Stop();
            _pendingProductSearchText = String.Empty;
            _updatingProductSuggestions = true;
            try
            {
                cmbProduct.IsDropDownOpen = false;
                cmbProduct.ItemsSource = _allProductPicks;
                cmbProduct.SelectedItem = null;
                cmbProduct.Text = String.Empty;
                if (_productSearchEditor != null) _productSearchEditor.Clear();
            }
            finally { _updatingProductSuggestions = false; }
            txtPrice.Text = "0"; txtLineTotal.Text = "0"; cmbProduct.Focus();
        }
        private void RemoveLine_Click(object sender, RoutedEventArgs e) { var line = gridItems.SelectedItem as InvoiceLineRow; if (line != null) _lines.Remove(line); UpdateTotals(); }
        private void ApplyLineTotal_Click(object sender, RoutedEventArgs e)
        {
            var qty = NText(txtQty.Text, 0); var discount = NText(txtLineDiscount.Text, 0); var total = NText(txtLineTotal.Text, -1);
            if (Double.IsNaN(qty) || Double.IsInfinity(qty) || Double.IsNaN(discount) || Double.IsInfinity(discount) || Double.IsNaN(total) || Double.IsInfinity(total) || qty <= 0 || total < 0 || discount < 0) { MessageBox.Show("أدخل كمية وإجمالي بند صالحين."); return; }
            var computedPrice = (total + discount) / qty;
            if (Double.IsNaN(computedPrice) || Double.IsInfinity(computedPrice)) { MessageBox.Show("أدخل كمية وإجمالي بند صالحين."); return; }
            txtPrice.Text = computedPrice.ToString(CultureInfo.InvariantCulture);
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
                var rawSubtotal = _lines.Sum(x => x.Total);
                const double safeDecimalLimit = 7.9e28d;
                if (Double.IsNaN(rawSubtotal) || Double.IsInfinity(rawSubtotal) || Math.Abs(rawSubtotal) > safeDecimalLimit) rawSubtotal = 0d;
                var subtotal = (double)MoneyMath.Round(rawSubtotal);
                var discount = Math.Max(0d, NText(txtDiscount.Text, 0));
                var netAfterDiscount = Math.Max(0d, subtotal - discount);
                var store = _workspace.ReadStore() ?? new JObject();
                var taxEnabled = MoneyMath.B(store, "taxEnabled");
                var rate = Math.Max(0d, Math.Min(100d, N(store, "taxRate")));
                var taxIncluded = taxEnabled && MoneyMath.B(store, "taxIncluded");
                var tax = 0d;
                if (taxEnabled && rate > 0d)
                    tax = taxIncluded ? netAfterDiscount - (netAfterDiscount / (1d + rate / 100d)) : netAfterDiscount * rate / 100d;
                if (Double.IsNaN(tax) || Double.IsInfinity(tax) || tax < 0d || tax > 7.9e28d) tax = 0d;
                tax = (double)MoneyMath.Round(tax);
                var total = taxIncluded ? netAfterDiscount : netAfterDiscount + tax;
                if (Double.IsNaN(total) || Double.IsInfinity(total) || total < 0d || total > 7.9e28d) total = 0d;
                total = (double)MoneyMath.Round(total);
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
                else if (!_lines.Any(x => Kind == "sale" && x.Cost > 0 && (x.Qty > 0 ? Math.Max(0d, (x.Qty * x.Price - x.Discount) / x.Qty) : x.Price) + 0.005d < x.Cost)) txtStatus.Text = String.Empty;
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

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_saveInProgress) return;
            var saveKind = Kind;
            var isWholesaleChecked = saveKind == "sale" && chkWholesale != null && chkWholesale.IsChecked == true;
            var canSaveSale = _canSale || (isWholesaleChecked && _canWholesale);
            if ((saveKind == "sale" && !canSaveSale) || (saveKind == "purchase" && !_canPurchase) || (saveKind == "sale_return" && !_canReturn))
            {
                MessageBox.Show("لا تملك صلاحية حفظ هذا النوع من الفواتير.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var wasWholesale = _existing != null && MoneyMath.B(_existing, "isWholesaleSaleV31");
            if (isWholesaleChecked && !_canWholesale && !wasWholesale)
            {
                MessageBox.Show("لا تملك صلاحية فواتير الجملة.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _saveInProgress = true;
            if (btnSaveInvoice != null) { btnSaveInvoice.IsEnabled = false; btnSaveInvoice.Content = "جارٍ الترحيل..."; }
            try
            {
                if (!_lookupsLoaded) throw new InvalidOperationException("لا يزال دليل الأصناف قيد التحميل. انتظر حتى يصبح حقل الأصناف متاحاً ثم أكمل الفاتورة.");
                if (gridItems != null)
                {
                    if (!gridItems.CommitEdit(DataGridEditingUnit.Cell, true) || !gridItems.CommitEdit(DataGridEditingUnit.Row, true))
                        throw new InvalidOperationException("تحقق من صحة القيمة المعدلة داخل جدول البنود قبل الحفظ.");
                }
                if (_lines.Count == 0) throw new InvalidOperationException("أضف بنداً واحداً على الأقل.");
                foreach (var ln in _lines)
                {
                    if (Double.IsNaN(ln.Qty) || Double.IsInfinity(ln.Qty) || ln.Qty <= 0d || ln.Qty > 1000000000d)
                        throw new InvalidOperationException("كمية البند غير صالحة للصنف: " + ln.Name);
                    if (Double.IsNaN(ln.Price) || Double.IsInfinity(ln.Price) || ln.Price < 0d || ln.Price > 1000000000000d)
                        throw new InvalidOperationException("سعر البند غير صالح للصنف: " + ln.Name);
                    if (Double.IsNaN(ln.Discount) || Double.IsInfinity(ln.Discount) || ln.Discount < 0d || ln.Discount > ln.Qty * ln.Price + 0.0001d)
                        throw new InvalidOperationException("خصم البند غير صالح أو أكبر من إجمالي البند للصنف: " + ln.Name);
                    var gross = ln.Qty * ln.Price;
                    if (Double.IsNaN(gross) || Double.IsInfinity(gross) || gross > 1000000000000d)
                        throw new InvalidOperationException("إجمالي البند يتجاوز الحد المالي الآمن للصنف: " + ln.Name);
                }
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
                // No WPF control or ObservableCollection is accessed inside the worker.
                var result = await _workspace.SaveInvoiceAsync(draft, _editId, _newProducts, _newCategory, _userName);
                if (_windowClosed || !IsLoaded) return;
                MessageBox.Show("تم حفظ الفاتورة " + (string)result.Invoice["number"] + " وترحيل القيد وحركات المخزون محلياً إلى طابور مزامنة Firebase.", "تم الحفظ", MessageBoxButton.OK, MessageBoxImage.Information);
                _saveInProgress = false;
                if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = true;
                else Close();
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("لم يتم حفظ الفاتورة", ex, "تعذّرت العملية: لم يتم حفظ الفاتورة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            finally
            {
                _saveInProgress = false;
                if (btnSaveInvoice != null && IsLoaded) { btnSaveInvoice.IsEnabled = true; btnSaveInvoice.Content = "حفظ وترحيل محاسبياً"; }
            }
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { if (!_saveInProgress) { if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = false; else Close(); } }
        private bool TryAdvanceLineFieldWithSpace()
        {
            if (cmbProduct == null || txtQty == null || txtPrice == null || txtLineDiscount == null || txtLineTotal == null)
                return false;

            if (cmbProduct.IsKeyboardFocusWithin)
            {
                // لا نعترض المسافة أثناء كتابة اسم الصنف للبحث قبل اختيار صنف فعلي.
                if (cmbProduct.SelectedItem == null) return false;
                cmbProduct.IsDropDownOpen = false;
                txtQty.Focus();
                txtQty.SelectAll();
                return true;
            }
            if (txtQty.IsKeyboardFocusWithin)
            {
                txtPrice.Focus();
                txtPrice.SelectAll();
                return true;
            }
            if (txtPrice.IsKeyboardFocusWithin)
            {
                txtLineDiscount.Focus();
                txtLineDiscount.SelectAll();
                return true;
            }
            if (txtLineDiscount.IsKeyboardFocusWithin)
            {
                txtLineTotal.Focus();
                txtLineTotal.SelectAll();
                return true;
            }
            if (txtLineTotal.IsKeyboardFocusWithin)
            {
                txtQty.Focus();
                txtQty.SelectAll();
                return true;
            }
            return false;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { if (!_saveInProgress) { if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = false; else Close(); } e.Handled = true; }
            else if (e.Key == Key.F1 && cmbKind != null) { cmbKind.Focus(); e.Handled = true; }
            else if (e.Key == Key.Enter && (txtQty.IsKeyboardFocusWithin || txtPrice.IsKeyboardFocusWithin || txtLineDiscount.IsKeyboardFocusWithin || txtLineTotal.IsKeyboardFocusWithin)) { AddLine_Click(this, new RoutedEventArgs()); e.Handled = true; }
            else if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && TryAdvanceLineFieldWithSpace()) { e.Handled = true; }
        }
        private static string NormalizeScannedCode(string value)
        {
            var text = (value ?? String.Empty).Normalize(System.Text.NormalizationForm.FormKC).Trim();
            var result = new System.Text.StringBuilder(text.Length);
            foreach (var ch in text)
            {
                if (Char.IsWhiteSpace(ch) || ch == '\u200B' || ch == '\u200C' || ch == '\u200D' || ch == '\u2060' || ch == '\uFEFF') continue;
                if (ch >= '\u0660' && ch <= '\u0669') result.Append((char)('0' + ch - '\u0660'));
                else if (ch >= '\u06F0' && ch <= '\u06F9') result.Append((char)('0' + ch - '\u06F0'));
                else result.Append(Char.ToUpperInvariant(ch));
            }
            return result.ToString();
        }
        private static double N(JObject o, string key) { return o == null || o[key] == null ? 0 : MoneyMath.Safe(o[key]); }
        private static double NText(string text, double fallback) { double n; return MoneyMath.TryParseDoubleInput(text, out n) && !Double.IsNaN(n) && !Double.IsInfinity(n) ? n : fallback; }

        public sealed class PickItem
        {
            public string Id { get; private set; } public string Name { get; private set; }
            public PickItem(string id, string name) { Id = id ?? ""; Name = name ?? ""; }
        }
        public sealed class ProductPick
        {
            public string Id { get; private set; } public string Name { get; private set; } public string Barcode { get; private set; }
            public string Unit { get; private set; } public double SalePrice { get; private set; } public double WholesalePrice { get; private set; } public double PurchasePrice { get; private set; }
            public double AvailableQty { get; private set; }
            public string Display { get { return Name + (String.IsNullOrWhiteSpace(Barcode) ? "" : " • " + Barcode) + "   |   المتوفر: " + FormatQty(AvailableQty) + " " + Unit; } }
            public JObject Product { get; private set; }
            public ProductPick(JObject product) : this(product, new List<JObject> { product }, "WH-MAIN") { }
            public ProductPick(JObject product, IList<JObject> allProducts, string warehouseId)
            {
                Product = product;
                Id = (string)product["id"] ?? ""; Name = (string)product["name"] ?? ""; Barcode = (string)product["barcode"] ?? "";
                Unit = (string)product["unit"] ?? "حبة"; SalePrice = N(product, "salePrice"); WholesalePrice = N(product, "wholesalePrice"); PurchasePrice = N(product, "purchasePrice");
                AvailableQty = CompositeProductEngine.AvailableQuantity(product, allProducts, warehouseId);
            }
            private static string FormatQty(double value)
            {
                return value.ToString("0.###", CultureInfo.InvariantCulture);
            }
        }
    }

    public sealed class InvoiceLineRow : INotifyPropertyChanged
    {
        private double _qty, _price, _discount;
        public string ProductId { get; set; } public string Name { get; set; } public string Unit { get; set; } public string Barcode { get; set; }
        public double Cost { get; set; } public JObject ProductSnapshot { get; set; } public JArray CompositeComponents { get; set; } public JObject CompositeComponentCosts { get; set; } public string SourceRecordId { get; set; } public string SourceType { get; set; }
        public double Qty { get { return _qty; } set { _qty = value; OnChanged("Qty"); OnChanged("Total"); } }
        public double Quantity { get { return Qty; } set { Qty = value; } }
        public double Price { get { return _price; } set { _price = value; OnChanged("Price"); OnChanged("Total"); } }
        public double Discount { get { return _discount; } set { _discount = value; OnChanged("Discount"); OnChanged("Total"); } }
        public double Total { get { return Math.Max(0, Qty * Price - Discount); } }
        public event PropertyChangedEventHandler PropertyChanged;
        private void OnChanged(string p) { var h = PropertyChanged; if (h != null) h(this, new PropertyChangedEventArgs(p)); }
        public JObject ToJson()
        {
            var obj = new JObject { ["productId"] = ProductId, ["name"] = Name, ["unit"] = Unit, ["qty"] = Qty, ["price"] = Price, ["cost"] = Cost, ["discount"] = Discount, ["total"] = Total, ["barcode"] = Barcode };
            if (CompositeComponents != null) obj["compositeComponents"] = CompositeComponents.DeepClone();
            if (CompositeComponentCosts != null) obj["compositeComponentCosts"] = CompositeComponentCosts.DeepClone();
            if (!String.IsNullOrWhiteSpace(SourceRecordId)) obj["sourceRecordId"] = SourceRecordId;
            if (!String.IsNullOrWhiteSpace(SourceType)) obj["sourceType"] = SourceType;
            return obj;
        }
    }
}
