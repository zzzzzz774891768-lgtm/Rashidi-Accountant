using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public sealed class CompositeProductEditorWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly List<JObject> _products;
        private readonly Dictionary<string, JObject> _productById;
        private readonly JObject _storeSnapshot;
        private readonly JObject _existing;
        private readonly TextBox _name, _code, _barcode, _category, _sale, _wholesale, _unit, _componentQty;
        private readonly ComboBox _component;
        private readonly ListBox _components;
        private readonly List<ComponentLine> _lines = new List<ComponentLine>();
        private readonly TextBlock _cost;
        private readonly bool _canViewCost;

        public CompositeProductEditorWindow(AccountingWorkspaceService workspace, JObject existing)
            : this(workspace, workspace == null ? null : workspace.ReadCollection("products"), workspace == null ? null : workspace.ReadStore(), existing, true) { }

        public CompositeProductEditorWindow(AccountingWorkspaceService workspace, IEnumerable<JObject> products, JObject existing)
            : this(workspace, products, workspace == null ? null : workspace.ReadStore(), existing, true) { }

        public CompositeProductEditorWindow(AccountingWorkspaceService workspace, IEnumerable<JObject> products, JObject existing, bool canViewCost)
            : this(workspace, products, workspace == null ? null : workspace.ReadStore(), existing, canViewCost) { }

        public CompositeProductEditorWindow(AccountingWorkspaceService workspace, IEnumerable<JObject> products, JObject storeSnapshot, JObject existing, bool canViewCost)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _canViewCost = canViewCost;
            // These source objects are immutable while the editor is open. Do not deep-clone the
            // entire product catalogue on low-memory x86 systems.
            _products = (products ?? Enumerable.Empty<JObject>()).Where(x => x != null).ToList();
            _productById = _products.Where(x => !String.IsNullOrWhiteSpace((string)x["id"]))
                .GroupBy(x => (string)x["id"], StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            _storeSnapshot = storeSnapshot == null ? new JObject() : (JObject)storeSnapshot.DeepClone();
            _existing = existing == null ? null : (JObject)existing.DeepClone();
            Title = _existing == null ? "إنشاء صنف مركب" : "تعديل صنف مركب"; Width = 760; Height = 680; MinWidth = 650; MinHeight = 580;
            WindowStartupLocation = WindowStartupLocation.CenterOwner; FlowDirection = FlowDirection.RightToLeft;
            var root = new Grid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var header = new StackPanel(); header.Children.Add(new TextBlock { Text = Title, FontSize = 22, FontWeight = FontWeights.Bold });
            header.Children.Add(new TextBlock { Text = "الصنف المركب لا يخزن كمية مستقلة؛ عند البيع يستهلك مكوناته الأساسية تلقائياً.", Foreground = System.Windows.Media.Brushes.DimGray, Margin = new Thickness(0, 3, 0, 8), TextWrapping = TextWrapping.Wrap });
            Grid.SetRow(header, 0); root.Children.Add(header);
            var details = new Grid(); details.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(125) }); details.ColumnDefinitions.Add(new ColumnDefinition());
            for (var i = 0; i < 7; i++) details.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _name = AddText(details, 0, "اسم الصنف *"); _code = AddText(details, 1, "كود الصنف"); _barcode = AddText(details, 2, "الباركود");
            _category = AddText(details, 3, "الفئة"); _unit = AddText(details, 4, "الوحدة"); _sale = AddText(details, 5, "سعر البيع"); _wholesale = AddText(details, 6, "سعر الجملة");
            Grid.SetRow(details, 1); root.Children.Add(details);
            var componentPanel = new Grid(); componentPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); componentPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); componentPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var addPanel = new WrapPanel { Margin = new Thickness(0, 8, 0, 8) };
            _component = new ComboBox { Width = 330, Margin = new Thickness(3), Padding = new Thickness(6), DisplayMemberPath = "Display", SelectedValuePath = "Id" };
            _componentQty = new TextBox { Width = 100, Margin = new Thickness(3), Padding = new Thickness(6), Text = "1" };
            var add = new Button { Content = "إضافة مكون", Margin = new Thickness(3), Padding = new Thickness(12, 7, 12, 7) }; add.Click += AddComponent;
            addPanel.Children.Add(new TextBlock { Text = "المكون الأساسي", VerticalAlignment = VerticalAlignment.Center }); addPanel.Children.Add(_component);
            addPanel.Children.Add(new TextBlock { Text = "الكمية المطلوبة", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0) }); addPanel.Children.Add(_componentQty); addPanel.Children.Add(add);
            Grid.SetRow(addPanel, 0); componentPanel.Children.Add(addPanel);
            _components = new ListBox { Margin = new Thickness(0, 0, 0, 6), DisplayMemberPath = "Display" }; Grid.SetRow(_components, 1); componentPanel.Children.Add(_components);
            var bottom = new DockPanel(); _cost = new TextBlock { Text = "تكلفة المكونات: 0.00", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.Bold };
            DockPanel.SetDock(_cost, Dock.Right); bottom.Children.Add(_cost);
            var remove = new Button { Content = "حذف المكون المحدد", Margin = new Thickness(3), Padding = new Thickness(10, 6, 10, 6) }; remove.Click += RemoveComponent; DockPanel.SetDock(remove, Dock.Left); bottom.Children.Add(remove);
            Grid.SetRow(bottom, 2); componentPanel.Children.Add(bottom);
            Grid.SetRow(componentPanel, 2); root.Children.Add(componentPanel);
            var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
            var genBarcode = new Button { Content = "توليد باركود", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(3) };
            genBarcode.Click += delegate { try { _barcode.Text = ProductCatalogEngine.GenerateNextBarcode(_products); } catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("خطأ في العملية", ex, "تعذّر إكمال هذه الخطوة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); } };
            var save = new Button { Content = "حفظ الصنف المركب", Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(3) }; _saveButton = save; save.Click += Save;
            var cancel = new Button { Content = "إلغاء", Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(3) }; cancel.Click += delegate { if (_saving) return; DialogResult = false; };
            footer.Children.Add(genBarcode); footer.Children.Add(save); footer.Children.Add(cancel); Grid.SetRow(footer, 3); root.Children.Add(footer); Content = root;
            Closed += (s, e) => { _closed = true; };
            Populate();
        }

        private void Populate()
        {
            var candidates = _products.Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") && !MoneyMath.B(p, "isComposite") && (string)p["id"] != (_existing == null ? "" : (string)_existing["id"]))
                .Select(p => new ComponentChoice((string)p["id"] ?? "", (string)p["name"] ?? "", (string)p["unit"] ?? "حبة")).OrderBy(x => x.Display).ToList();
            _component.ItemsSource = candidates; if (candidates.Count > 0) _component.SelectedIndex = 0;
            if (_existing == null)
            {
                _name.Text = ""; _code.Text = ProductCatalogEngine.GenerateNextCode(_products); _category.Text = "عام"; _unit.Text = "حبة"; _sale.Text = "0"; _wholesale.Text = "0";
            }
            else
            {
                _name.Text = (string)_existing["name"] ?? ""; _code.Text = (string)_existing["code"] ?? ""; _barcode.Text = (string)_existing["barcode"] ?? "";
                _category.Text = (string)_existing["category"] ?? "عام"; _unit.Text = (string)_existing["unit"] ?? "حبة";
                _sale.Text = MoneyMath.D(_existing, "salePrice").ToString(CultureInfo.InvariantCulture);
                _wholesale.Text = MoneyMath.D(_existing, "wholesalePrice").ToString(CultureInfo.InvariantCulture);
                foreach (var component in (_existing["compositeComponents"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    var id = (string)component["productId"] ?? ""; var choice = candidates.FirstOrDefault(x => x.Id == id);
                    if (choice != null) _lines.Add(new ComponentLine(choice.Id, choice.Display, MoneyMath.D(component, "quantity")));
                    else if (!String.IsNullOrWhiteSpace(id))
                    {
                        var raw = _products.FirstOrDefault(p => (string)p["id"] == id);
                        var label = raw != null ? (((string)raw["name"] ?? id) + " (مؤرشف/محذوف)") : (id + " (غير موجود)");
                        _lines.Add(new ComponentLine(id, label, MoneyMath.D(component, "quantity")));
                    }
                }
            }
            RefreshComponents();
        }
        private void AddComponent(object sender, RoutedEventArgs e)
        {
            var choice = _component.SelectedItem as ComponentChoice; double qty;
            if (choice == null) { MessageBox.Show("اختر مكوناً أساسياً."); return; }
            if (!MoneyMath.TryParseDoubleInput(_componentQty.Text, out qty) || Double.IsNaN(qty) || Double.IsInfinity(qty) || qty <= 0) { MessageBox.Show("أدخل كمية أكبر من صفر."); return; }
            var existing = _lines.FirstOrDefault(x => x.ProductId == choice.Id);
            if (existing == null) _lines.Add(new ComponentLine(choice.Id, choice.Display, qty));
            else existing.Quantity += qty;
            RefreshComponents();
        }
        private void RemoveComponent(object sender, RoutedEventArgs e) { var line = _components.SelectedItem as ComponentLine; if (line != null) { _lines.Remove(line); RefreshComponents(); } }
        protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape && _saving) { e.Handled = true; return; }
            base.OnPreviewKeyDown(e);
        }
        private void RefreshComponents()
        {
            _components.ItemsSource = null; _components.ItemsSource = _lines.ToList();
            var cost = 0d;
            foreach (var line in _lines)
            {
                JObject product;
                if (_productById.TryGetValue(line.ProductId, out product))
                    cost += line.Quantity * DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, _storeSnapshot, 0d);
            }
            _cost.Text = _canViewCost ? "تكلفة الوحدة المركبة: " + cost.ToString("N2", CultureInfo.InvariantCulture) : "بيانات التكلفة مخفية حسب الصلاحية";
        }
        private bool _saving;
        private bool _closed;
        private Button _saveButton;
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e) { if (_saving) { e.Cancel = true; return; } base.OnClosing(e); }
        private async void Save(object sender, RoutedEventArgs e)
        {
            if (_saving || _closed || !IsLoaded) return;
            double sale, wholesale;
            if (String.IsNullOrWhiteSpace(_name.Text)) { MessageBox.Show("اسم الصنف المركب مطلوب."); return; }
            if (!MoneyMath.TryParseDoubleInput(_sale.Text, out sale) || !MoneyMath.TryParseDoubleInput(_wholesale.Text, out wholesale) || Double.IsNaN(sale) || Double.IsInfinity(sale) || Double.IsNaN(wholesale) || Double.IsInfinity(wholesale) || sale < 0 || wholesale < 0)
            { MessageBox.Show("أسعار البيع غير صحيحة."); return; }
            var id = _existing == null ? "PRD-MIX-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) : (string)_existing["id"];
            var components = new JArray(_lines.Select(x => new JObject { ["productId"] = x.ProductId, ["quantity"] = x.Quantity }));
            var product = _existing == null ? new JObject() : (JObject)_existing.DeepClone();
            product["id"] = id; product["code"] = String.IsNullOrWhiteSpace(_code.Text) ? ProductCatalogEngine.GenerateNextCode(_products) : _code.Text.Trim();
            product["name"] = _name.Text.Trim(); product["barcode"] = (_barcode.Text ?? "").Trim();
            product["category"] = String.IsNullOrWhiteSpace(_category.Text) ? "عام" : _category.Text.Trim();
            product["unit"] = String.IsNullOrWhiteSpace(_unit.Text) ? "حبة" : _unit.Text.Trim();
            product["salePrice"] = sale; product["wholesalePrice"] = wholesale; product["minStock"] = 0d;
            product["isComposite"] = true; product["compositeComponents"] = components; product["currentQty"] = 0d; product["warehouseQty"] = new JObject();
            product["isDeleted"] = false; product["isArchived"] = false; product["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var error = CompositeProductEngine.ValidateComponents(components, _products, _existing == null ? "" : id);
            if (!String.IsNullOrWhiteSpace(error)) { MessageBox.Show(error); return; }
            _saving = true;
            if (_saveButton != null) _saveButton.IsEnabled = false;
            try
            {
                await _workspace.SaveCompositeProductAsync(product);
                if (_closed || !IsLoaded) return;
                _saving = false;
                if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = true;
                else Close();
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ الصنف المركب", ex, "تعذر حفظ الصنف المركب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            finally { _saving = false; if (_saveButton != null && IsLoaded) _saveButton.IsEnabled = true; }
        }
        private static TextBox AddText(Grid grid, int row, string label)
        {
            var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3) }; Grid.SetRow(text, row); grid.Children.Add(text);
            var box = new TextBox { Margin = new Thickness(3), Padding = new Thickness(6) }; Grid.SetRow(box, row); Grid.SetColumn(box, 1); grid.Children.Add(box); return box;
        }
        private sealed class ComponentChoice { public string Id { get; private set; } public string Display { get; private set; } public ComponentChoice(string id, string name, string unit) { Id = id; Display = name + " • " + unit; } }
        private sealed class ComponentLine { public string ProductId { get; private set; } public string Name { get; private set; } public double Quantity { get; set; } public string Display { get { return Name + " × " + Quantity.ToString("0.###", CultureInfo.InvariantCulture); } } public ComponentLine(string id, string name, double quantity) { ProductId = id; Name = name; Quantity = quantity; } }
    }
}
