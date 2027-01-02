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
        private IList<JObject> _products = new List<JObject>();
        private List<ProductPick> _allProductPicks = new List<ProductPick>();
        private System.Threading.CancellationTokenSource _lookupCancellation;
        private bool _lookupsLoaded;
        private bool _windowClosed;
        private readonly JObject _existing;
        private readonly string _userName;
        private readonly bool _canExportPdf;
        private readonly ObservableCollection<QuotationLineRow> _lines = new ObservableCollection<QuotationLineRow>();
        private TextBox _productSearchEditor;
        private System.Windows.Threading.DispatcherTimer _productSearchDebounceTimer;
        private string _pendingProductSearchText = String.Empty;
        private bool _updatingProductSuggestions;
        private bool _updatingTotal;
        public ObservableCollection<QuotationLineRow> Lines { get { return _lines; } }

        public QuotationEditorWindow(AccountingWorkspaceService workspace, JObject existing, string userName, bool canExportPdf = true)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _existing = existing == null ? null : (JObject)existing.DeepClone();
            _userName = userName ?? "";
            _canExportPdf = canExportPdf;
            InitializeComponent(); DataContext = this;
            _productSearchDebounceTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _productSearchDebounceTimer.Tick += (s, e) =>
            {
                _productSearchDebounceTimer.Stop();
                ApplyProductSuggestions(_pendingProductSearchText);
            };
            cmbProduct.IsEnabled = false; cmbProduct.ToolTip = "جارٍ تحميل دليل الأصناف المحلي...";
            _lines.CollectionChanged += Lines_CollectionChanged;
            cmbParty.ItemsSource = new List<PartyPick>();
            cmbProduct.ItemsSource = new List<ProductPick>();
            dpDate.SelectedDate = DateTime.Today;
            txtValidUntil.Text = DateTime.Today.AddDays(14).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (_existing != null) LoadExisting();
            else txtNumber.Text = String.Empty;
            Closed += (s, e) => { _windowClosed = true; if (_productSearchDebounceTimer != null) _productSearchDebounceTimer.Stop(); if (_lookupCancellation != null) { try { _lookupCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } } };
            Loaded += async (s, e) =>
            {
                AttachProductSearchEditor();
                await LoadLookupDataAsync();
                AttachProductSearchEditor();
            };
            UpdateTotal();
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
                    var products = _workspace.ReadCollection("products").Where(p => p != null && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived")).ToList();
                    cancellation.Token.ThrowIfCancellationRequested();
                    var accounts = _workspace.ReadCollection("accounts").Where(a => a != null && ((string)a["category"] == "customer" || (string)a["category"] == "customers") && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"))
                        .Select(a => new PartyPick((string)a["id"], (string)a["name"])).ToList();
                    return new QuotationLookupSnapshot { Products = products, Accounts = accounts };
                }, cancellation.Token);
                if (_windowClosed || cancellation.IsCancellationRequested || !IsLoaded) return;
                _products = snapshot.Products;
                _allProductPicks = _products.Select(p => new ProductPick(p, _products)).ToList();
                cmbParty.ItemsSource = snapshot.Accounts;
                if (_existing != null)
                {
                    var existingPartyId = (string)_existing["partyId"];
                    cmbParty.SelectedItem = snapshot.Accounts.FirstOrDefault(x => String.Equals(x.Id, existingPartyId, StringComparison.Ordinal));
                }
                cmbProduct.ItemsSource = _allProductPicks;
                cmbProduct.IsEnabled = true; cmbProduct.ToolTip = "اكتب جزءاً من الاسم أو الباركود أو الكود؛ تظهر النتائج والكمية المتوفرة، اختر الصنف مباشرة.";
                _lookupsLoaded = true;
                AttachProductSearchEditor();
            }
            catch (OperationCanceledException cancelError) { System.Diagnostics.Trace.TraceInformation("Quotation lookup load cancelled: " + cancelError.Message); }
            catch (Exception ex)
            {
                if (!_windowClosed) Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تحميل بيانات عرض السعر", ex, "تعذر تحميل دليل الأصناف والحسابات. أعد فتح النافذة بعد التحقق من قاعدة البيانات المحلية.");
            }
            finally
            {
                if (Object.ReferenceEquals(_lookupCancellation, cancellation)) _lookupCancellation = null;
                cancellation.Dispose();
            }
        }

        private sealed class QuotationLookupSnapshot
        {
            public List<JObject> Products; public List<PartyPick> Accounts;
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
            if (_updatingProductSuggestions || !_lookupsLoaded) return;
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
            if (!_lookupsLoaded || cmbProduct == null) return;
            var query = NormalizeProductSearch(text);
            if (query.Length == 0)
            {
                _updatingProductSuggestions = true;
                try { cmbProduct.ItemsSource = _allProductPicks; cmbProduct.IsDropDownOpen = false; }
                finally { _updatingProductSuggestions = false; }
                return;
            }
            var suggestions = _allProductPicks
                .Select(p => new
                {
                    Pick = p,
                    Name = NormalizeProductSearch(p.Name),
                    Code = NormalizeProductSearch(p.Code),
                    Barcode = NormalizeProductSearch(p.Barcode)
                })
                .Where(x => x.Name.Contains(query) || x.Code.Contains(query) || x.Barcode.Contains(query))
                .OrderBy(x => String.Equals(x.Code, query, StringComparison.Ordinal) || String.Equals(x.Barcode, query, StringComparison.Ordinal) ? 0 :
                    x.Name.StartsWith(query, StringComparison.Ordinal) ? 1 : 2)
                .ThenBy(x => x.Name, StringComparer.Ordinal)
                .Select(x => x.Pick).ToList();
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
                cmbProduct.ToolTip = suggestions.Count == 0 ? "لا توجد أصناف مطابقة." : "نتائج البحث: " + suggestions.Count.ToString(CultureInfo.InvariantCulture) + " صنف. اختر الصنف مباشرة أو مرّر القائمة.";
            }
            finally { _updatingProductSuggestions = false; }
        }

        private void Product_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            var selectedPick = cmbProduct.SelectedItem as ProductPick;
            if (selectedPick != null)
            {
                AddLine_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            var code = NormalizeScannedCode(cmbProduct.Text);
            if (code.Length == 0) { e.Handled = true; return; }
            var barcodeMatches = _products.Where(p => String.Equals(NormalizeScannedCode((string)p["barcode"]), code, StringComparison.OrdinalIgnoreCase)).ToList();
            var codeMatches = barcodeMatches.Count > 0 ? new List<JObject>() : _products.Where(p => String.Equals(NormalizeScannedCode((string)p["code"]), code, StringComparison.OrdinalIgnoreCase)).ToList();
            var matches = barcodeMatches.Count > 0 ? barcodeMatches : codeMatches;
            JObject product = matches.Count == 1 ? matches[0] : null;
            if (matches.Count > 1)
            {
                var picker = new ProductBarcodePickerWindow(code, matches) { Owner = this };
                if (picker.ShowDialog() == true) product = picker.SelectedProduct;
            }
            var looksLikeCode = code.Length >= 4 && code.Any(Char.IsDigit) && code.All(c => Char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '/');
            if (product == null && matches.Count == 0 && !looksLikeCode)
            {
                var search = NormalizeProductSearch(code);
                var nameMatches = _products.Where(p => NormalizeProductSearch((string)p["name"]).Contains(search)).ToList();
                if (nameMatches.Count == 1) product = nameMatches[0];
                else if (nameMatches.Count > 1)
                {
                    if (_productSearchDebounceTimer != null) _productSearchDebounceTimer.Stop();
                    ApplyProductSuggestions(cmbProduct.Text);
                    cmbProduct.IsDropDownOpen = true;
                    e.Handled = true;
                    return;
                }
            }
            if (product != null)
            {
                var selectedProduct = _allProductPicks.FirstOrDefault(p => p.Id == (string)product["id"]);
                if (selectedProduct != null)
                {
                    _updatingProductSuggestions = true;
                    try { cmbProduct.ItemsSource = _allProductPicks; cmbProduct.SelectedItem = selectedProduct; cmbProduct.IsDropDownOpen = false; }
                    finally { _updatingProductSuggestions = false; }
                }
                txtPrice.Text = N(product, "salePrice").ToString(CultureInfo.InvariantCulture);
                try { Console.Beep(2600, 90); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                AddLine_Click(this, new RoutedEventArgs());
            }
            else MessageBox.Show("الصنف غير موجود في قائمة المنتجات.");
            e.Handled = true;
        }

        private void AddLine_Click(object sender, RoutedEventArgs e)
        {
            if (!_lookupsLoaded) { MessageBox.Show("لا يزال دليل الأصناف قيد التحميل. انتظر قليلاً ثم أضف البند."); return; }
            var product = cmbProduct.SelectedItem as ProductPick;
            if (product == null) { MessageBox.Show("اختر صنفاً من القائمة."); return; }
            var qty = Parse(txtQty.Text, 0); var price = Parse(txtPrice.Text, 0); var discount = Parse(txtDiscount.Text, 0);
            if (qty <= 0 || price < 0 || discount < 0 || discount > qty * price + 0.000001d) { MessageBox.Show("الكمية والسعر والخصم غير صالحين."); return; }
            var existingLine = _lines.FirstOrDefault(x => x.ProductId == product.Id && Math.Abs(x.Price - price) <= 0.000001d && discount <= 0.000001d && Math.Abs(x.Discount) <= 0.000001d);
            if (existingLine != null) existingLine.Qty += qty;
            else _lines.Add(new QuotationLineRow { ProductId = product.Id, Name = product.Name, Qty = qty, Price = price, Discount = discount });
            if (_productSearchDebounceTimer != null) _productSearchDebounceTimer.Stop();
            _pendingProductSearchText = String.Empty;
            txtQty.Text = "1"; txtPrice.Text = "0"; txtDiscount.Text = "0"; cmbProduct.SelectedItem = null; cmbProduct.Text = ""; UpdateTotal();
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
            try
            {
                var subtotal = _lines.Sum(x => x.Total);
                var headDiscount = Math.Max(0d, Math.Min(subtotal, _existing == null ? 0d : MoneyMath.D(_existing, "discount")));
                txtTotal.Text = "الإجمالي: " + Math.Max(0d, subtotal - headDiscount).ToString("N2", CultureInfo.InvariantCulture);
            }
            finally { _updatingTotal = false; }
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

        private bool _saving;
        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (gridItems != null && (!gridItems.CommitEdit(DataGridEditingUnit.Cell, true) || !gridItems.CommitEdit(DataGridEditingUnit.Row, true))) { MessageBox.Show("يرجى تصحيح القيم غير الصالحة داخل جدول الأصناف قبل الحفظ.", "عرض السعر", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (_saving) return;
            try
            {
                if (!_lookupsLoaded) throw new InvalidOperationException("لا يزال دليل الأصناف قيد التحميل. انتظر حتى يصبح حقل الأصناف متاحاً.");
                if (_lines.Count == 0) throw new InvalidOperationException("أضف بنداً واحداً على الأقل.");
                foreach (var row in _lines)
                {
                    if (Double.IsNaN(row.Qty) || Double.IsInfinity(row.Qty) || row.Qty <= 0d || row.Qty > 1000000000d ||
                        Double.IsNaN(row.Price) || Double.IsInfinity(row.Price) || row.Price < 0d || row.Price > 1000000000000d ||
                        Double.IsNaN(row.Discount) || Double.IsInfinity(row.Discount) || row.Discount < 0d ||
                        Double.IsInfinity(row.Qty * row.Price) || row.Qty * row.Price > 1000000000000d || row.Discount > row.Qty * row.Price)
                        throw new InvalidOperationException("راجع الكميات والأسعار والخصومات داخل جدول عرض السعر قبل الحفظ.");
                }
                var party = cmbParty.SelectedItem as PartyPick;
                DateTime date, until;
                if (dpDate.SelectedDate == null) throw new InvalidOperationException("اختر تاريخ عرض السعر من التقويم أولاً.");
                date = dpDate.SelectedDate.Value;
                if (!DateTime.TryParseExact(txtValidUntil.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out until)) throw new InvalidOperationException("تاريخ انتهاء العرض غير صالح.");
                if (until.Date < date.Date) throw new InvalidOperationException("تاريخ انتهاء العرض لا يمكن أن يسبق تاريخ إصداره.");
                var id = _existing == null ? "QUO-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) : (string)_existing["id"];
                var quotationSubtotal = _lines.Sum(x => x.Total);
                var quotationDiscount = Math.Max(0d, Math.Min(quotationSubtotal, _existing == null ? 0d : MoneyMath.D(_existing, "discount")));
                var quotation = new JObject {
                    ["id"] = id, ["number"] = txtNumber.Text.Trim(),
                    ["date"] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["partyId"] = party == null ? "" : party.Id,
                    ["partyName"] = party == null ? "" : party.Name,
                    ["items"] = new JArray(_lines.Select(x => x.ToJson())), ["discount"] = quotationDiscount, ["total"] = Math.Max(0d, quotationSubtotal - quotationDiscount),
                    ["validUntil"] = until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["status"] = _existing == null ? "active" : ((string)_existing["status"] ?? "active"),
                    ["isWholesaleSaleV31"] = _existing != null && MoneyMath.B(_existing, "isWholesaleSaleV31"),
                    ["createdBy"] = _existing == null || String.IsNullOrWhiteSpace((string)_existing["createdBy"]) ? _userName : (string)_existing["createdBy"],
                    ["notes"] = (txtNotes.Text ?? String.Empty).Trim(), ["isDeleted"] = false, ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
                _saving = true;
                if (btnSave != null) btnSave.IsEnabled = false;
                await _workspace.SaveQuotationAsync(quotation);
                if (_windowClosed || !IsLoaded) return;
                MessageBox.Show("تم حفظ عرض السعر دون إنشاء حركة مخزون أو قيد مالي.", "حفظ عرض السعر", MessageBoxButton.OK, MessageBoxImage.Information);
                _saving = false;
                if (!_windowClosed && IsLoaded)
                {
                    if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = true;
                    else Close();
                }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ عرض السعر", ex, "تعذر حفظ عرض السعر. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            finally { _saving = false; if (btnSave != null && IsLoaded) btnSave.IsEnabled = true; }
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e) { if (_saving) { e.Cancel = true; return; } base.OnClosing(e); }
        private void Cancel_Click(object sender, RoutedEventArgs e) { if (!_saving) { if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = false; else Close(); } }
        private void Product_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var pick = cmbProduct.SelectedItem as ProductPick;
            if (pick != null)
            {
                if (_productSearchDebounceTimer != null) _productSearchDebounceTimer.Stop();
                _pendingProductSearchText = String.Empty;
                cmbProduct.IsDropDownOpen = false;
                txtPrice.Text = pick.SalePrice.ToString("0.######", CultureInfo.InvariantCulture);
            }
        }
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) { if (!_saving) { if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = false; else Close(); } e.Handled = true; } else if (e.Key == Key.Enter && (txtQty.IsKeyboardFocusWithin || txtPrice.IsKeyboardFocusWithin || txtDiscount.IsKeyboardFocusWithin)) { AddLine_Click(this, new RoutedEventArgs()); e.Handled = true; } }
        private static double Parse(string s, double fallback) { double x; return MoneyMath.TryParseDoubleInput(s, out x) && !Double.IsNaN(x) && !Double.IsInfinity(x) ? x : fallback; }
        private static double N(JObject o, string k) { return o == null || o[k] == null ? 0 : MoneyMath.Safe(o[k]); }

        public sealed class PartyPick { public string Id { get; private set; } public string Name { get; private set; } public PartyPick(string id, string name) { Id = id; Name = name; } }
        public sealed class ProductPick
        {
            public string Id { get; private set; }
            public string Name { get; private set; }
            public string Barcode { get; private set; }
            public string Code { get; private set; }
            public string Unit { get; private set; }
            public double SalePrice { get; private set; }
            public double AvailableQty { get; private set; }
            public string Display { get { return Name + (String.IsNullOrWhiteSpace(Barcode) ? String.Empty : " • " + Barcode) + "   |   المتوفر: " + AvailableQty.ToString("0.###", CultureInfo.InvariantCulture) + " " + Unit; } }
            public ProductPick(JObject product, IList<JObject> allProducts)
            {
                Id = (string)product["id"] ?? String.Empty;
                Name = (string)product["name"] ?? String.Empty;
                Barcode = (string)product["barcode"] ?? String.Empty;
                Code = (string)product["code"] ?? String.Empty;
                Unit = (string)product["unit"] ?? "حبة";
                SalePrice = MoneyMath.D(product, "salePrice");
                AvailableQty = CompositeProductEngine.AvailableQuantity(product, allProducts, "ALL");
            }
        }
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
