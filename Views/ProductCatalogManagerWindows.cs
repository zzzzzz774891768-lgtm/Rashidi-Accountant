using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public sealed class ProductCategoryManagerWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly ListBox _list;
        private readonly TextBox _name;
        private readonly TextBlock _status;
        public ProductCategoryManagerWindow(AccountingWorkspaceService workspace)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            Title = "إدارة فئات المنتجات"; Width = 520; Height = 500; MinWidth = 440; MinHeight = 390;
            WindowStartupLocation = WindowStartupLocation.CenterOwner; FlowDirection = FlowDirection.RightToLeft;
            var root = new Grid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var header = new StackPanel();
            header.Children.Add(new TextBlock { Text = "فئات الأصناف", FontSize = 21, FontWeight = FontWeights.Bold });
            header.Children.Add(new TextBlock { Text = "عند حذف فئة تُنقل الأصناف المرتبطة بها إلى فئة أخرى مع الاحتفاظ بالسجل التاريخي.", Foreground = System.Windows.Media.Brushes.DimGray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10) });
            Grid.SetRow(header, 0); root.Children.Add(header);
            _list = new ListBox { DisplayMemberPath = "Name" }; Grid.SetRow(_list, 1); root.Children.Add(_list);
            var editor = new DockPanel { Margin = new Thickness(0, 8, 0, 8) };
            _name = new TextBox { Padding = new Thickness(7), MinWidth = 220 }; DockPanel.SetDock(_name, Dock.Right); editor.Children.Add(_name);
            editor.Children.Add(Button("إضافة", Add)); editor.Children.Add(Button("تعديل المحدد", Rename));
            Grid.SetRow(editor, 2); root.Children.Add(editor);
            var footer = new DockPanel();
            _status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.DimGray };
            DockPanel.SetDock(_status, Dock.Right); footer.Children.Add(_status);
            footer.Children.Add(Button("إغلاق", Close)); footer.Children.Add(Button("حذف الفئة", Delete));
            Grid.SetRow(footer, 3); root.Children.Add(footer); Content = root; RefreshList();
        }
        private void RefreshList()
        {
            var store = _workspace.ReadStore();
            var deleted = new HashSet<string>((store["deletedProductCategoriesV37"] as JArray ?? new JArray()).Select(x => x.ToString()), StringComparer.OrdinalIgnoreCase);
            var categories = (store["productCategories"] as JArray ?? new JArray("عام"))
                .Select(x => x.ToString()).Where(x => !deleted.Contains(x)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
            _list.ItemsSource = categories.Select(x => new CategoryItem { Name = x }).ToList();
            if (_list.Items.Count > 0 && _list.SelectedIndex < 0) _list.SelectedIndex = 0;
        }
        private void Add()
        {
            var name = (_name.Text ?? String.Empty).Trim(); if (name.Length == 0) { SetStatus("اسم الفئة مطلوب."); return; }
            try { _workspace.SaveProductCategory(null, name); _name.Clear(); RefreshList(); SetStatus("تمت إضافة الفئة."); }
            catch (Exception ex) { SetStatus(ex.Message); }
        }
        private void Rename()
        {
            var selected = _list.SelectedItem as CategoryItem; var name = (_name.Text ?? String.Empty).Trim();
            if (selected == null) { SetStatus("حدد فئة أولاً."); return; }
            if (selected.Name == "عام" || selected.Name == "أخرى") { SetStatus("لا يمكن تغيير الفئات الأساسية عام وأخرى."); return; }
            if (name.Length == 0) { SetStatus("أدخل الاسم الجديد."); return; }
            try { _workspace.SaveProductCategory(selected.Name, name); _name.Clear(); RefreshList(); SetStatus("تم تعديل الفئة وتحديث أصنافها."); }
            catch (Exception ex) { SetStatus(ex.Message); }
        }
        private void Delete()
        {
            var selected = _list.SelectedItem as CategoryItem; if (selected == null) { SetStatus("حدد فئة أولاً."); return; }
            if (selected.Name == "عام" || selected.Name == "أخرى") { SetStatus("لا يمكن حذف الفئتين الأساسيتين عام وأخرى."); return; }
            if (MessageBox.Show("سيتم نقل الأصناف من فئة «" + selected.Name + "» إلى «أخرى». هل تريد المتابعة؟", "حذف فئة", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try { _workspace.DeleteProductCategory(selected.Name); RefreshList(); SetStatus("تم حذف الفئة ونقل الأصناف."); }
            catch (Exception ex) { SetStatus(ex.Message); }
        }
        private void SetStatus(string value) { _status.Text = value; }
        private static Button Button(string text, Action action) { var b = new Button { Content = text, Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(3) }; b.Click += delegate { action(); }; return b; }
        private sealed class CategoryItem { public string Name { get; set; } }
    }

    public sealed class WarehouseManagerWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly bool _canSetDefault;
        private readonly string _userName;
        private readonly ListBox _list;
        private readonly TextBlock _status;
        public WarehouseManagerWindow(AccountingWorkspaceService workspace, bool canSetDefault) : this(workspace, canSetDefault, Environment.UserName) { }
        public WarehouseManagerWindow(AccountingWorkspaceService workspace, bool canSetDefault, string userName)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace"); _canSetDefault = canSetDefault; _userName = userName ?? String.Empty;
            Title = "إدارة المخازن"; Width = 650; Height = 510; MinWidth = 540; MinHeight = 400;
            WindowStartupLocation = WindowStartupLocation.CenterOwner; FlowDirection = FlowDirection.RightToLeft;
            var root = new Grid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var header = new StackPanel();
            header.Children.Add(new TextBlock { Text = "المخازن", FontSize = 21, FontWeight = FontWeights.Bold });
            header.Children.Add(new TextBlock { Text = "يُمنع حذف المخزن الرئيسي أو مخزن مرتبط بأرصدة أو فواتير أو حركات مخزنية.", Foreground = System.Windows.Media.Brushes.DimGray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10) });
            Grid.SetRow(header, 0); root.Children.Add(header);
            _list = new ListBox { DisplayMemberPath = "Display" }; Grid.SetRow(_list, 1); root.Children.Add(_list);
            var actions = new WrapPanel { Margin = new Thickness(0, 7, 0, 7) };
            actions.Children.Add(Button("＋ مخزن جديد", Add)); actions.Children.Add(Button("تعديل المحدد", Edit));
            actions.Children.Add(Button("تعيين الافتراضي", SetDefault)); actions.Children.Add(Button("حذف المحدد", Delete));
            actions.Children.Add(Button("تحويل مخزني", Transfer)); Grid.SetRow(actions, 2); root.Children.Add(actions);
            var footer = new DockPanel(); _status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.DimGray };
            DockPanel.SetDock(_status, Dock.Right); footer.Children.Add(_status); footer.Children.Add(Button("إغلاق", Close)); Grid.SetRow(footer, 3); root.Children.Add(footer);
            Content = root; RefreshList();
        }
        private void RefreshList()
        {
            var store = _workspace.ReadStore();
            var defaultId = (string)store["defaultWarehouseId"];
            if (String.IsNullOrWhiteSpace(defaultId)) defaultId = "WH-MAIN";
            var items = _workspace.ReadCollection("warehouses").Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived"))
                .Select(x => new WarehouseItem { Id = S(x, "id"), Name = S(x, "name", S(x, "id")), Location = S(x, "location"), IsDefault = S(x, "id") == defaultId })
                .OrderByDescending(x => x.IsDefault).ThenBy(x => x.Name).ToList();
            _list.ItemsSource = items; if (_list.Items.Count > 0 && _list.SelectedIndex < 0) _list.SelectedIndex = 0;
        }
        private WarehouseItem Selected { get { return _list.SelectedItem as WarehouseItem; } }
        private void Add() { EditWarehouse(null); }
        private void Edit() { if (Selected == null) { SetStatus("حدد مخزناً."); return; } EditWarehouse(Selected); }
        private void EditWarehouse(WarehouseItem current)
        {
            var dialog = new WarehouseEditorDialog(current == null ? "" : current.Name, current == null ? "" : current.Location) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            try
            {
                var id = current == null ? "WH-" + Guid.NewGuid().ToString("N").Substring(0, 10).ToUpperInvariant() : current.Id;
                JObject warehouse;
                if (current == null) warehouse = new JObject { ["id"] = id, ["createdAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["isArchived"] = false, ["isDeleted"] = false };
                else
                {
                    var existing = _workspace.ReadCollection("warehouses").FirstOrDefault(x => String.Equals(S(x, "id"), id, StringComparison.Ordinal));
                    if (existing == null || MoneyMath.B(existing, "isDeleted") || MoneyMath.B(existing, "isArchived"))
                        throw new InvalidOperationException("تغيرت حالة المخزن؛ حدّث القائمة ثم أعد المحاولة.");
                    warehouse = (JObject)existing.DeepClone();
                }
                warehouse["id"] = id;
                warehouse["name"] = dialog.WarehouseName;
                warehouse["location"] = dialog.Location;
                warehouse["isDefault"] = current != null && current.IsDefault;
                warehouse["isDeleted"] = false;
                warehouse["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _workspace.SaveWarehouse(warehouse);
                RefreshList(); SetStatus("تم حفظ المخزن.");
            }
            catch (Exception ex) { SetStatus(ex.Message); }
        }
        private void SetDefault()
        {
            if (!_canSetDefault) { SetStatus("تعيين الافتراضي متاح لمالك الحساب فقط."); return; }
            if (Selected == null) { SetStatus("حدد مخزناً."); return; }
            try { _workspace.SetDefaultWarehouse(Selected.Id); RefreshList(); SetStatus("تم تعيين المخزن الافتراضي."); }
            catch (Exception ex) { SetStatus(ex.Message); }
        }
        private void Delete()
        {
            if (Selected == null) { SetStatus("حدد مخزناً."); return; }
            if (MessageBox.Show("حذف المخزن «" + Selected.Name + "»؟ ستُرفض العملية إذا كان مستخدماً.", "حذف مخزن", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try { _workspace.DeleteWarehouse(Selected.Id); RefreshList(); SetStatus("تم حذف المخزن."); }
            catch (Exception ex) { SetStatus(ex.Message); }
        }
        private bool _transferLoading;
        private async void Transfer()
        {
            if (_transferLoading) return;
            _transferLoading = true;
            try
            {
                var data = await Task.Run(() => new { Products = _workspace.ReadCollection("products"), Warehouses = _workspace.ReadCollection("warehouses") });
                if (!IsLoaded) return;
                var dialog = new WarehouseTransferWindow(_workspace, _userName, data.Products, data.Warehouses) { Owner = this };
                if (dialog.ShowDialog() == true) { RefreshList(); SetStatus("تم التحويل المخزني."); }
            }
            catch (Exception ex) { SetStatus("تعذر تجهيز بيانات التحويل: " + ex.Message); }
            finally { _transferLoading = false; }
        }
        private void SetStatus(string text) { _status.Text = text; }
        private static string S(JObject x, string key, string fallback = "") { return x == null || x[key] == null ? fallback : x[key].ToString(); }
        private static Button Button(string text, Action action) { var b = new Button { Content = text, Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(3) }; b.Click += delegate { action(); }; return b; }
        private sealed class WarehouseItem { public string Id { get; set; } public string Name { get; set; } public string Location { get; set; } public bool IsDefault { get; set; } public string Display { get { return (IsDefault ? "★ الافتراضي • " : "") + Name + (String.IsNullOrWhiteSpace(Location) ? "" : " • " + Location) + "  [" + Id + "]"; } } }
    }

    public sealed class WarehouseEditorDialog : Window
    {
        private readonly TextBox _name; private readonly TextBox _location;
        public string WarehouseName { get { return (_name.Text ?? String.Empty).Trim(); } }
        public string Location { get { return (_location.Text ?? String.Empty).Trim(); } }
        public WarehouseEditorDialog(string name, string location)
        {
            Title = "بيانات المخزن"; Width = 420; Height = 260; WindowStartupLocation = WindowStartupLocation.CenterOwner; FlowDirection = FlowDirection.RightToLeft;
            var root = new Grid { Margin = new Thickness(16) };
            for (var i = 0; i < 5; i++) root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.Children.Add(new TextBlock { Text = "اسم المخزن *", Margin = new Thickness(2) });
            _name = new TextBox { Text = name ?? "", Margin = new Thickness(2), Padding = new Thickness(7) }; Grid.SetRow(_name, 1); root.Children.Add(_name);
            var label = new TextBlock { Text = "الموقع / الملاحظات", Margin = new Thickness(2) }; Grid.SetRow(label, 2); root.Children.Add(label);
            _location = new TextBox { Text = location ?? "", Margin = new Thickness(2), Padding = new Thickness(7) }; Grid.SetRow(_location, 3); root.Children.Add(_location);
            var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            var save = new Button { Content = "حفظ", Padding = new Thickness(16, 7, 16, 7), Margin = new Thickness(3) }; save.Click += delegate { if (WarehouseName.Length == 0) { MessageBox.Show("اسم المخزن مطلوب."); return; } DialogResult = true; };
            var cancel = new Button { Content = "إلغاء", Padding = new Thickness(16, 7, 16, 7), Margin = new Thickness(3) }; cancel.Click += delegate { DialogResult = false; };
            panel.Children.Add(save); panel.Children.Add(cancel); Grid.SetRow(panel, 4); root.Children.Add(panel); Content = root;
        }
    }

    public sealed class WarehouseTransferWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly string _userName;
        private readonly ComboBox _product; private readonly ComboBox _from; private readonly ComboBox _to; private readonly TextBox _quantity;
        private readonly Button _saveButton;
        private bool _saveRunning;
        private bool _closed;
        public WarehouseTransferWindow(AccountingWorkspaceService workspace) : this(workspace, Environment.UserName) { }
        public WarehouseTransferWindow(AccountingWorkspaceService workspace, string userName)
            : this(workspace, userName, workspace == null ? null : workspace.ReadCollection("products"), workspace == null ? null : workspace.ReadCollection("warehouses")) { }
        public WarehouseTransferWindow(AccountingWorkspaceService workspace, string userName,
            IEnumerable<JObject> productRows, IEnumerable<JObject> warehouseRows)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace"); _userName = userName ?? String.Empty;
            Closed += (s, e) => { _closed = true; };
            Title = "تحويل مخزني بين مخزنين"; Width = 520; Height = 380; MinWidth = 480; WindowStartupLocation = WindowStartupLocation.CenterOwner; FlowDirection = FlowDirection.RightToLeft;
            var root = new Grid { Margin = new Thickness(16) }; for (var i = 0; i < 6; i++) root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _product = AddCombo(root, 0, "الصنف"); _from = AddCombo(root, 1, "من مخزن"); _to = AddCombo(root, 2, "إلى مخزن"); _quantity = AddText(root, 3, "الكمية");
            var note = new TextBlock { Text = "التحويل لا يغيّر قيمة المخزون الإجمالية أو متوسط التكلفة؛ يسجل حركة إخراج وإدخال.", TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.DimGray, Margin = new Thickness(3, 8, 3, 8) }; Grid.SetRow(note, 4); root.Children.Add(note);
            var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
            _saveButton = new Button { Content = "اعتماد التحويل", Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(3) }; _saveButton.Click += Save;
            var cancel = new Button { Content = "إلغاء", Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(3) }; cancel.Click += delegate { if (_saveRunning) return; if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = false; Close(); };
            panel.Children.Add(_saveButton); panel.Children.Add(cancel); Grid.SetRow(panel, 5); root.Children.Add(panel); Content = root;
            var products = (productRows ?? Enumerable.Empty<JObject>()).Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") && !MoneyMath.B(p, "isComposite"))
                .Select(p => new Choice(S(p, "id"), S(p, "name") + " • " + S(p, "code"))).OrderBy(x => x.Name).ToList();
            var warehouses = (warehouseRows ?? Enumerable.Empty<JObject>()).Where(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived"))
                .Select(w => new Choice(S(w, "id"), S(w, "name", S(w, "id")))).ToList();
            _product.ItemsSource = products; _product.DisplayMemberPath = "Name"; _product.SelectedValuePath = "Id";
            _from.ItemsSource = warehouses; _from.DisplayMemberPath = "Name"; _from.SelectedValuePath = "Id";
            _to.ItemsSource = warehouses; _to.DisplayMemberPath = "Name"; _to.SelectedValuePath = "Id";
            if (warehouses.Count > 0) { _from.SelectedIndex = 0; _to.SelectedIndex = warehouses.Count > 1 ? 1 : 0; }
            if (products.Count > 0) _product.SelectedIndex = 0;
            _saveButton.IsEnabled = products.Count > 0 && warehouses.Count > 1;
        }
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e) { if (_saveRunning) { e.Cancel = true; return; } base.OnClosing(e); }
        private async void Save(object sender, RoutedEventArgs e)
        {
            if (_saveRunning || _closed || !IsLoaded) return;
            double qty; if (!MoneyMath.TryParseDoubleInput(_quantity.Text, out qty) || Double.IsNaN(qty) || Double.IsInfinity(qty) || qty <= 0) { MessageBox.Show("أدخل كمية أكبر من صفر."); return; }
            if (_product.SelectedValue == null || _from.SelectedValue == null || _to.SelectedValue == null) { MessageBox.Show("اختر الصنف والمخزنين."); return; }
            if (String.Equals(_from.SelectedValue.ToString(), _to.SelectedValue.ToString(), StringComparison.Ordinal)) { MessageBox.Show("اختر مخزنين مختلفين."); return; }
            _saveRunning = true; _saveButton.IsEnabled = false;
            try
            {
                await _workspace.TransferProductStockAsync(_product.SelectedValue.ToString(), _from.SelectedValue.ToString(), _to.SelectedValue.ToString(), qty, _userName);
                if (_closed || !IsLoaded) return;
                _saveRunning = false;
                if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = true;
                else Close();
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر التحويل", ex, "تعذر التحويل. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            finally { _saveRunning = false; if (IsLoaded) _saveButton.IsEnabled = _product.Items.Count > 0 && _from.Items.Count > 1; }
        }
        private static ComboBox AddCombo(Grid grid, int row, string label)
        {
            var panel = new DockPanel { Margin = new Thickness(2, 5, 2, 5) }; var caption = new TextBlock { Text = label, Width = 100, VerticalAlignment = VerticalAlignment.Center }; DockPanel.SetDock(caption, Dock.Right); panel.Children.Add(caption);
            var combo = new ComboBox { MinWidth = 300, Padding = new Thickness(6) }; panel.Children.Add(combo); Grid.SetRow(panel, row); grid.Children.Add(panel); return combo;
        }
        private static TextBox AddText(Grid grid, int row, string label)
        {
            var panel = new DockPanel { Margin = new Thickness(2, 5, 2, 5) }; var caption = new TextBlock { Text = label, Width = 100, VerticalAlignment = VerticalAlignment.Center }; DockPanel.SetDock(caption, Dock.Right); panel.Children.Add(caption);
            var box = new TextBox { MinWidth = 300, Padding = new Thickness(6), Text = "1" }; panel.Children.Add(box); Grid.SetRow(panel, row); grid.Children.Add(panel); return box;
        }
        private static string S(JObject o, string key, string fallback = "") { return o == null || o[key] == null ? fallback : o[key].ToString(); }
        private sealed class Choice { public string Id { get; private set; } public string Name { get; private set; } public Choice(string id, string name) { Id = id; Name = name; } }
    }
}
