using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Views
{
    public sealed class NotificationCenterRow
    {
        public JObject Source { get; private set; }
        public string Id { get; private set; }
        public string TypeLabel { get; private set; }
        public string Title { get; private set; }
        public string Body { get; private set; }
        public string DateLabel { get; private set; }
        public string ReadLabel { get; set; }
        public bool IsRead { get; set; }

        public NotificationCenterRow(JObject source)
        {
            Source = source == null ? new JObject() : (JObject)source.DeepClone();
            Id = (string)Source["id"] ?? String.Empty;
            var type = ((string)Source["type"] ?? String.Empty).ToLowerInvariant();
            TypeLabel = TypeName(type);
            Title = (string)Source["title"] ?? TypeLabel;
            Body = (string)Source["body"] ?? String.Empty;
            var timestamp = 0L;
            if (Source["createdAt"] != null) Int64.TryParse(Source["createdAt"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out timestamp);
            try { DateLabel = timestamp > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(timestamp).LocalDateTime.ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture) : "غير محدد"; }
            catch { DateLabel = "غير محدد"; }
            IsRead = ReadBoolean(Source["desktopIsRead"]) || ReadBoolean(Source["isRead"]);
            ReadLabel = IsRead ? "مقروء" : "جديد";
        }

        private static bool ReadBoolean(JToken token)
        {
            if (token == null) return false;
            if (token.Type == JTokenType.Boolean) return token.Value<bool>();
            return String.Equals(token.ToString(), "true", StringComparison.OrdinalIgnoreCase) || token.ToString() == "1";
        }
        private static string TypeName(string type)
        {
            switch (type)
            {
                case "low_stock": return "نقص مخزون";
                case "debt_limit": return "تنبيه سقف دين";
                case "debt_limit_exceeded": return "تجاوز سقف الدين";
                case "daily_journal": case "journal_overdue": case "daily_journal_overdue": case "overdue_journal": return "قيد يومية متأخر";
                case "smart_weekly_recap": return "ملخص أسبوعي ذكي";
                case "smart_monthly_recap": return "ملخص شهري ذكي";
                case "security_device": case "new_device_login": return "تنبيه جهاز جديد";
                case "permissions_changed": return "تغيير الصلاحيات";
                case "chat_message": return "رسالة فريق";
                default: return String.IsNullOrWhiteSpace(type) ? "إشعار" : type;
            }
        }
    }

    /// <summary>
    /// Windows notification viewer. The owner synchronizes shared room read markers; sub-users
    /// keep per-profile local read markers, matching Android's owner/sub-user distinction.
    /// </summary>
    public sealed class NotificationsCenterWindow : Window
    {
        private readonly ObservableCollection<NotificationCenterRow> _rows;
        private readonly DataGrid _grid;
        private readonly TextBlock _status;
        public event Action<IList<string>> MarkReadRequested;
        public event Action<JObject> NotificationActivated;
        public event Action ClearLogRequested;

        public NotificationsCenterWindow(IEnumerable<JObject> notifications, bool canClearLog = false)
        {
            Title = "مركز الإشعارات والتنبيهات";
            Width = 980; Height = 690; MinWidth = 760; MinHeight = 520;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FlowDirection = FlowDirection.RightToLeft;
            FontFamily = new FontFamily("Segoe UI");
            Background = Brush("#F4F1E9");
            _rows = new ObservableCollection<NotificationCenterRow>((notifications ?? Enumerable.Empty<JObject>()).Select(x => new NotificationCenterRow(x)));

            var root = new Grid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new Border { Background = Brush("#1B2430"), BorderBrush = Brush("#D6A22A"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 10) };
            var headerStack = new StackPanel();
            headerStack.Children.Add(new TextBlock { Text = "مركز الإشعارات", Foreground = Brush("#F2C557"), FontSize = 21, FontWeight = FontWeights.Bold });
            headerStack.Children.Add(new TextBlock { Text = "تنبيهات المخزون والديون واليومية والأجهزة والرسائل والملخصات الذكية حسب صلاحيات حسابك.", Foreground = Brush("#E7DFCF"), FontSize = 11.5, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
            header.Child = headerStack;
            Grid.SetRow(header, 0); root.Children.Add(header);

            var actions = new DockPanel { Margin = new Thickness(0, 0, 0, 8), LastChildFill = true };
            var actionButtons = new StackPanel { Orientation = Orientation.Horizontal };
            var markSelected = Button("تحديد المحدد كمقروء", "#D6A22A", "#1C1408");
            markSelected.Click += MarkSelected_Click;
            var markAll = Button("تحديد الكل كمقروء", "#29384A", "White");
            markAll.Click += MarkAll_Click;
            if (canClearLog)
            {
                var clearLog = Button("مسح سجل الإشعارات", "#F4E7E1", "#8B2E20");
                clearLog.Click += (s, e) =>
                {
                    if (MessageBox.Show("سيتم حذف سجل الإشعارات المحفوظ في الغرفة السحابية. التنبيهات النشطة المحسوبة من البيانات ستظل ظاهرة. هل تريد المتابعة؟",
                        "تأكيد مسح سجل الإشعارات", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                    if (ClearLogRequested != null) ClearLogRequested();
                    // Active alerts are computed from live balances and must remain visible
                    // after the owner clears only the durable notification history.
                    for (var index = _rows.Count - 1; index >= 0; index--)
                        if (!(Boolean.TryParse(_rows[index].Source["activeTransient"] == null ? String.Empty : _rows[index].Source["activeTransient"].ToString(), out var isActiveTransient) && isActiveTransient)) _rows.RemoveAt(index);
                    _status.Text = StatusText() + " • تم مسح السجل المحفوظ";
                };
                actionButtons.Children.Add(clearLog);
            }
            var close = Button("إغلاق", "#E7E0D2", "#1C2430");
            close.Click += (s, e) => Close();
            actionButtons.Children.Add(markSelected); actionButtons.Children.Add(markAll); actionButtons.Children.Add(close);
            DockPanel.SetDock(actionButtons, Dock.Left); actions.Children.Add(actionButtons);
            _status = new TextBlock { Text = StatusText(), Foreground = Brush("#657080"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            actions.Children.Add(_status);
            Grid.SetRow(actions, 1); root.Children.Add(actions);

            _grid = new DataGrid { ItemsSource = _rows, AutoGenerateColumns = false, CanUserAddRows = false, IsReadOnly = true,
                SelectionMode = DataGridSelectionMode.Extended, SelectionUnit = DataGridSelectionUnit.FullRow,
                HeadersVisibility = DataGridHeadersVisibility.Column, RowHeight = 42, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                Background = Brushes.White, BorderBrush = Brush("#E2D7C1"), BorderThickness = new Thickness(1), CanUserSortColumns = true };
            _grid.Columns.Add(Column("الحالة", "ReadLabel", 82));
            _grid.Columns.Add(Column("النوع", "TypeLabel", 145));
            _grid.Columns.Add(Column("العنوان", "Title", 190));
            _grid.Columns.Add(Column("التفاصيل", "Body", new DataGridLength(1, DataGridLengthUnitType.Star)));
            _grid.Columns.Add(Column("التاريخ", "DateLabel", 135));
            _grid.MouseDoubleClick += Grid_MouseDoubleClick;
            Grid.SetRow(_grid, 2); root.Children.Add(_grid);

            var footer = new Border { Background = Brush("#FFF8E8"), BorderBrush = Brush("#E8D5A8"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 9, 0, 0) };
            footer.Child = new TextBlock { Text = "ملاحظة: حالة القراءة لدى المالك تُزامن مع أجهزة الغرفة. أما المستخدم الفرعي فتُحفظ حالته محلياً لحسابه فقط.", Foreground = Brush("#795B18"), FontSize = 11, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(footer, 3); root.Children.Add(footer);
            Content = root;
        }

        private static DataGridTextColumn Column(string header, string path, double width)
        { return new DataGridTextColumn { Header = header, Binding = new Binding(path), Width = new DataGridLength(width), ElementStyle = CellStyle() }; }
        private static DataGridTextColumn Column(string header, string path, DataGridLength width)
        { return new DataGridTextColumn { Header = header, Binding = new Binding(path), Width = width, ElementStyle = CellStyle() }; }
        private static Style CellStyle()
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
            style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
            style.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(5, 2, 5, 2)));
            return style;
        }
        private static Button Button(string text, string background, string foreground)
        { return new Button { Content = text, Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(3), MinHeight = 34, Background = Brush(background), Foreground = Brush(foreground), BorderBrush = Brush("#C9B98F"), FontWeight = FontWeights.SemiBold, Cursor = System.Windows.Input.Cursors.Hand }; }
        private static SolidColorBrush Brush(string value) { var b = (SolidColorBrush)new BrushConverter().ConvertFromString(value); if (b != null && b.CanFreeze) b.Freeze(); return b; }
        private string StatusText() { return _rows.Count.ToString(CultureInfo.InvariantCulture) + " إشعار • غير المقروء " + _rows.Count(x => !x.IsRead).ToString(CultureInfo.InvariantCulture); }
        private void MarkSelected_Click(object sender, RoutedEventArgs e)
        {
            var selected = _grid.SelectedItems.Cast<NotificationCenterRow>().Where(x => !x.IsRead).ToList();
            MarkRead(selected);
        }
        private void MarkAll_Click(object sender, RoutedEventArgs e)
        {
            // Android keeps weekly/monthly recap items as their own period-level read state.
            var selected = _rows.Where(x => !x.IsRead && !String.Equals((string)x.Source["type"], "smart_weekly_recap", StringComparison.OrdinalIgnoreCase)
                && !String.Equals((string)x.Source["type"], "smart_monthly_recap", StringComparison.OrdinalIgnoreCase)).ToList();
            MarkRead(selected);
        }
        private void MarkRead(IList<NotificationCenterRow> rows)
        {
            if (rows == null || rows.Count == 0) { _status.Text = StatusText(); return; }
            foreach (var row in rows) { row.IsRead = true; row.ReadLabel = "مقروء"; }
            MarkReadRequested?.Invoke(rows.Select(x => x.Id).Where(x => !String.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList());
            _grid.Items.Refresh(); _status.Text = StatusText() + " • تم تسجيل التغيير للمزامنة";
        }
        private void Grid_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            var dep = e.OriginalSource as DependencyObject;
            while (dep != null && !(dep is DataGridRow))
            {
                if (dep is System.Windows.Media.Media3D.Visual3D) dep = VisualTreeHelper.GetParent(dep);
                else if (dep is Visual) dep = VisualTreeHelper.GetParent(dep);
                else dep = LogicalTreeHelper.GetParent(dep);
            }
            var dataRow = dep as DataGridRow;
            if (dataRow == null) return;
            var row = dataRow.Item as NotificationCenterRow;
            if (row == null) return;
            NotificationActivated?.Invoke(row.Source);
            Close();
        }
    }
}
