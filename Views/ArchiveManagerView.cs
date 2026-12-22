using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Rashidi.Accountant.Windows.Views
{
    public sealed class ArchiveRecord
    {
        public string EntityType { get; set; }
        public string TypeLabel { get; set; }
        public string Id { get; set; }
        public string Name { get; set; }
        public string Date { get; set; }
        public string Status { get; set; }
        public bool RestoreAllowed { get; set; }
        public string RestoreReason { get; set; }
        public bool HardDeleteAllowed { get; set; }
        public string HardDeleteReason { get; set; }
    }

    public sealed class ArchiveManagerView : UserControl
    {
        private readonly ObservableCollection<ArchiveRecord> _records = new ObservableCollection<ArchiveRecord>();
        private readonly DataGrid _grid;
        private readonly TextBlock _count;
        private readonly TextBlock _notice;
        private readonly Button _restore;
        private readonly Button _hardDelete;
        private readonly Button _refresh;
        private bool _canManageArchive = true;
        private readonly TextBox _search;
        private readonly ComboBox _typeFilter;
        private readonly ObservableCollection<ArchiveRecord> _filtered = new ObservableCollection<ArchiveRecord>();
        public event EventHandler RefreshRequested;
        public event Action<ArchiveRecord> RestoreRequested;
        public event Action<ArchiveRecord> HardDeleteRequested;

        public ArchiveManagerView()
        {
            FlowDirection = FlowDirection.RightToLeft;
            Background = Brushes.Transparent;
            var root = new Grid { Margin = new Thickness(5) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            _restore = new Button { Content = "استعادة المحدد", Padding = new Thickness(15, 7, 15, 7), Margin = new Thickness(4, 0, 0, 0), Background = new SolidColorBrush(Color.FromRgb(217, 164, 32)), FontWeight = FontWeights.Bold, IsEnabled = false };
            _restore.Click += (s, e) => { var selected = _grid.SelectedItem as ArchiveRecord; if (selected != null && selected.RestoreAllowed && RestoreRequested != null) RestoreRequested(selected); };
            _hardDelete = new Button { Content = "حذف نهائي", Padding = new Thickness(13, 7, 13, 7), Margin = new Thickness(4, 0, 0, 0), Background = new SolidColorBrush(Color.FromRgb(164, 48, 48)), Foreground = Brushes.White, FontWeight = FontWeights.Bold, IsEnabled = false };
            _hardDelete.Click += (s, e) => { var selected = _grid.SelectedItem as ArchiveRecord; if (selected != null && selected.HardDeleteAllowed && HardDeleteRequested != null) HardDeleteRequested(selected); };
            _refresh = new Button { Content = "تحديث القائمة", Padding = new Thickness(13, 7, 13, 7), Margin = new Thickness(4, 0, 0, 0) };
            _refresh.Click += (s, e) => { if (_canManageArchive && RefreshRequested != null) RefreshRequested(this, EventArgs.Empty); };
            DockPanel.SetDock(_refresh, Dock.Left); header.Children.Add(_refresh);
            DockPanel.SetDock(_restore, Dock.Left); header.Children.Add(_restore);
            DockPanel.SetDock(_hardDelete, Dock.Left); header.Children.Add(_hardDelete);
            var title = new StackPanel();
            title.Children.Add(new TextBlock { Text = "مدير الأرشيف المركزي", FontSize = 19, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(30, 42, 56)) });
            title.Children.Add(new TextBlock { Text = "الحسابات والفواتير والأصناف والقيود ودفتر اليومية والإغلاقات وطلبات الخدمة", FontSize = 11, Foreground = Brushes.Gray, Margin = new Thickness(0, 3, 0, 0) });
            header.Children.Add(title); root.Children.Add(header);

            _notice = new TextBlock { Text = "تُتاح الاستعادة أو الحذف النهائي فقط بعد التحقق من عدم تكرار القيود أو الإضرار بالمخزون والتاريخ المحاسبي. الحذف النهائي لا يمكن التراجع عنه، وقد يُرفض إذا وُجد أي ارتباط محاسبي.", TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(120, 77, 5)), Background = new SolidColorBrush(Color.FromRgb(255, 248, 224)), Padding = new Thickness(10), Margin = new Thickness(0, 0, 0, 7) };
            Grid.SetRow(_notice, 1); root.Children.Add(_notice);

            var filters = new DockPanel { Margin = new Thickness(0, 0, 0, 7), LastChildFill = true };
            _typeFilter = new ComboBox { Width = 175, Height = 30, Margin = new Thickness(0, 0, 7, 0), VerticalContentAlignment = VerticalAlignment.Center };
            _typeFilter.Items.Add("كل الأنواع");
            foreach (var type in new[] { "حساب", "فاتورة", "صنف", "حركة", "دفتر يومية", "إغلاق يومي", "طلب خدمة" }) _typeFilter.Items.Add(type);
            _typeFilter.SelectedIndex = 0;
            _typeFilter.SelectionChanged += (s, e) => ApplyFilter();
            DockPanel.SetDock(_typeFilter, Dock.Left); filters.Children.Add(_typeFilter);
            _search = new TextBox { Height = 30, MinWidth = 220, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 2, 8, 2), ToolTip = "ابحث بالاسم أو الرقم أو الوصف" };
            _search.TextChanged += (s, e) => ApplyFilter();
            filters.Children.Add(_search);
            Grid.SetRow(filters, 2); root.Children.Add(filters);

            _grid = new DataGrid { AutoGenerateColumns = false, CanUserAddRows = false, CanUserSortColumns = true, IsReadOnly = true, SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow, ItemsSource = _filtered, HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.All, RowHeight = 31, ColumnHeaderHeight = 34, Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(220, 214, 203)), AlternatingRowBackground = new SolidColorBrush(Color.FromRgb(250, 248, 242)), Margin = new Thickness(0, 0, 0, 6) };
            _grid.Columns.Add(new DataGridTextColumn { Header = "النوع", Binding = new System.Windows.Data.Binding("TypeLabel"), Width = 115 });
            _grid.Columns.Add(new DataGridTextColumn { Header = "الاسم / الوصف", Binding = new System.Windows.Data.Binding("Name"), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
            _grid.Columns.Add(new DataGridTextColumn { Header = "التاريخ", Binding = new System.Windows.Data.Binding("Date"), Width = 105 });
            _grid.Columns.Add(new DataGridTextColumn { Header = "الحالة", Binding = new System.Windows.Data.Binding("Status"), Width = 110 });
            _grid.Columns.Add(new DataGridTextColumn { Header = "سبب عدم الاستعادة", Binding = new System.Windows.Data.Binding("RestoreReason"), Width = new DataGridLength(1.5, DataGridLengthUnitType.Star) });
            _grid.Columns.Add(new DataGridTextColumn { Header = "حالة الحذف النهائي", Binding = new System.Windows.Data.Binding("HardDeleteReason"), Width = new DataGridLength(1.5, DataGridLengthUnitType.Star) });
            _grid.SelectionChanged += (s, e) => UpdateRestoreButton();
            Grid.SetRow(_grid, 3); root.Children.Add(_grid);

            var footer = new DockPanel();
            _count = new TextBlock { Text = "0 سجل", Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center };
            footer.Children.Add(_count);
            Grid.SetRow(footer, 4); root.Children.Add(footer);
            Content = root;
        }

        public void SetCanManageArchive(bool allowed)
        {
            _canManageArchive = allowed;
            _grid.IsEnabled = allowed;
            _search.IsEnabled = allowed;
            _typeFilter.IsEnabled = allowed;
            _refresh.IsEnabled = allowed;
            if (!allowed) _filtered.Clear();
            UpdateRestoreButton();
            if (!allowed) _notice.Text = "تم سحب صلاحية إدارة الأرشيف؛ أُخفيت السجلات وأُوقفت جميع العمليات.";
        }

        public void SetRecords(System.Collections.Generic.IEnumerable<ArchiveRecord> records)
        {
            if (!_canManageArchive) return;
            _records.Clear();
            foreach (var item in records ?? new ArchiveRecord[0]) _records.Add(item);
            _count.Text = _records.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " سجل في الأرشيف وسلة المحذوفات";
            ApplyFilter();
        }

        private void ApplyFilter()
        {
            var query = (_search == null ? String.Empty : _search.Text ?? String.Empty).Trim();
            var type = _typeFilter == null ? "كل الأنواع" : _typeFilter.SelectedItem as string;
            _filtered.Clear();
            foreach (var item in _records)
            {
                if (item == null) continue;
                if (!String.IsNullOrWhiteSpace(type) && type != "كل الأنواع" && !String.Equals(item.TypeLabel, type, StringComparison.Ordinal)) continue;
                if (query.Length > 0 && !new[] { item.Name, item.Id, item.Date, item.Status, item.TypeLabel }.Any(value => (value ?? String.Empty).IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0)) continue;
                _filtered.Add(item);
            }
            _count.Text = _filtered.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " من " + _records.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " سجل";
            UpdateRestoreButton();
        }

        private void UpdateRestoreButton()
        {
            var item = _grid.SelectedItem as ArchiveRecord;
            _restore.IsEnabled = _canManageArchive && item != null && item.RestoreAllowed;
            _restore.ToolTip = item == null ? "حدد سجلاً" : item.RestoreAllowed ? "استعادة السجل المحدد" : (item.RestoreReason ?? "غير قابل للاستعادة من هذه الشاشة");
            _hardDelete.IsEnabled = _canManageArchive && item != null && item.HardDeleteAllowed;
            _hardDelete.ToolTip = item == null ? "حدد سجلاً" : item.HardDeleteAllowed ? "حذف نهائي بعد فحص الارتباطات" : (item.HardDeleteReason ?? "الحذف النهائي غير مسموح");
        }
    }
}
