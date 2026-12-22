using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>Small structured editor for the same collection records persisted by Android settings.</summary>
    public sealed class SettingsCollectionEditorWindow : Window
    {
        private sealed class ColumnSpec
        {
            public string Key; public string Header; public Type DataType;
            public ColumnSpec(string key, string header, Type type = null) { Key = key; Header = header; DataType = type ?? typeof(string); }
        }

        private readonly string _collectionKind;
        private readonly DataTable _table = new DataTable();
        private readonly DataGrid _grid;
        private readonly TextBlock _status;
        public JArray Result { get; private set; }

        public SettingsCollectionEditorWindow(string title, string collectionKind, JArray source)
        {
            _collectionKind = collectionKind ?? "service_types";
            Title = title ?? "إدارة العناصر";
            Width = 1050; Height = 650; MinWidth = 760; MinHeight = 440;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FlowDirection = FlowDirection.RightToLeft;
            Background = Brush("#F1F5F9"); FontFamily = new FontFamily("Segoe UI");

            var root = new Grid { Margin = new Thickness(14) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var heading = new StackPanel { Margin = new Thickness(4, 0, 4, 10) };
            heading.Children.Add(new TextBlock { Text = Title, FontSize = 20, FontWeight = FontWeights.Bold, Foreground = Brush("#142B45") });
            heading.Children.Add(new TextBlock { Text = "أضف أو عدّل أو احذف السجلات. تحفظ المعرفات الحالية كما هي حتى لا تنفصل السجلات المرتبطة بها.", FontSize = 12, Foreground = Brush("#64748B"), Margin = new Thickness(0, 4, 0, 0) });
            root.Children.Add(heading);

            _grid = new DataGrid
            {
                AutoGenerateColumns = true, CanUserAddRows = false, CanUserDeleteRows = false,
                IsReadOnly = false, SelectionMode = DataGridSelectionMode.Extended,
                SelectionUnit = DataGridSelectionUnit.FullRow, HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.All, RowHeight = 34,
                FontSize = 13, Background = Brushes.White, Foreground = Brush("#142B45"),
                BorderBrush = Brush("#CBD5E1"), BorderThickness = new Thickness(1),
                HorizontalGridLinesBrush = Brush("#CBD5E1"), VerticalGridLinesBrush = Brush("#CBD5E1"),
                Margin = new Thickness(0, 0, 0, 10)
            };
            _grid.AutoGeneratingColumn += Grid_AutoGeneratingColumn;
            Grid.SetRow(_grid, 1); root.Children.Add(_grid);

            var footer = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 0) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var add = new Button { Content = "＋ إضافة", MinWidth = 96, Margin = new Thickness(3), Padding = new Thickness(13, 8, 13, 8), Background = Brush("#F2B544"), Foreground = Brush("#142B45"), FontWeight = FontWeights.Bold };
            add.Click += Add_Click; buttons.Children.Add(add);
            var remove = new Button { Content = "حذف المحدد", MinWidth = 110, Margin = new Thickness(3), Padding = new Thickness(13, 8, 13, 8), Background = Brush("#FEE2E2"), Foreground = Brush("#991B1B") };
            remove.Click += Remove_Click; buttons.Children.Add(remove);
            var save = new Button { Content = "حفظ التغييرات", MinWidth = 125, Margin = new Thickness(3), Padding = new Thickness(13, 8, 13, 8), Background = Brush("#142B45"), Foreground = Brushes.White, FontWeight = FontWeights.Bold };
            save.Click += Save_Click; buttons.Children.Add(save);
            var cancel = new Button { Content = "إلغاء", MinWidth = 80, Margin = new Thickness(3), Padding = new Thickness(13, 8, 13, 8), Background = Brush("#E2E8F0"), Foreground = Brush("#142B45") };
            cancel.Click += (s, e) => { DialogResult = false; }; buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Right); footer.Children.Add(buttons);
            _status = new TextBlock { Text = "", Foreground = Brush("#64748B"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4) };
            footer.Children.Add(_status); Grid.SetRow(footer, 2); root.Children.Add(footer);
            Content = root;

            BuildColumns(); LoadRows(source);
        }

        private void BuildColumns()
        {
            foreach (var column in Columns())
                _table.Columns.Add(new DataColumn(column.Key, column.DataType) { Caption = column.Header });
            _grid.ItemsSource = _table.DefaultView;
        }

        private IList<ColumnSpec> Columns()
        {
            if (_collectionKind == "product_categories" || _collectionKind == "currencies")
                return new List<ColumnSpec> { new ColumnSpec("name", _collectionKind == "currencies" ? "رمز / اسم العملة" : "اسم الفئة") };
            if (_collectionKind == "daily_closing_fields") return new List<ColumnSpec> {
                new ColumnSpec("id", "المعرف"), new ColumnSpec("name", "اسم الحقل"), new ColumnSpec("effect", "التأثير: add / subtract"),
                new ColumnSpec("defaultAmount", "المبلغ الافتراضي", typeof(double)), new ColumnSpec("linkedTargetType", "الربط: none / category / account"),
                new ColumnSpec("linkedCategory", "الفئة المرتبطة"), new ColumnSpec("linkedAccountId", "معرف الحساب"), new ColumnSpec("linkedTxMode", "نوع الحركة: alayh / lahu / both")
            };
            return new List<ColumnSpec> {
                new ColumnSpec("id", "المعرف"), new ColumnSpec("name", "اسم الخدمة"), new ColumnSpec("defaultPrice", "السعر الافتراضي", typeof(double))
            };
        }

        private void LoadRows(JArray source)
        {
            if (source == null) return;
            foreach (var item in source)
            {
                var row = _table.NewRow();
                if (_collectionKind == "product_categories" || _collectionKind == "currencies")
                {
                    row["name"] = item == null ? String.Empty : item.ToString();
                }
                else
                {
                    var obj = item as JObject;
                    if (obj == null) continue;
                    foreach (DataColumn column in _table.Columns)
                    {
                        var token = obj[column.ColumnName];
                        if (token == null || token.Type == JTokenType.Null) row[column] = column.DataType == typeof(double) ? (object)0d : String.Empty;
                        else if (column.DataType == typeof(double))
                        {
                            double amount; row[column] = Double.TryParse(token.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out amount) ? (object)amount : 0d;
                        }
                        else row[column] = token.ToString();
                    }
                }
                _table.Rows.Add(row);
            }
        }

        private void Grid_AutoGeneratingColumn(object sender, DataGridAutoGeneratingColumnEventArgs e)
        {
            var column = _table.Columns[e.PropertyName];
            if (column != null) e.Column.Header = column.Caption;
            e.Column.MinWidth = e.PropertyName == "id" ? 150 : 105;
            e.Column.Width = new DataGridLength(1, DataGridLengthUnitType.Star);
        }

        private void Add_Click(object sender, RoutedEventArgs e)
        {
            var row = _table.NewRow();
            if (_collectionKind == "product_categories" || _collectionKind == "currencies")
            {
                row["name"] = _collectionKind == "currencies" ? "عملة جديدة" : "فئة جديدة";
            }
            else if (_collectionKind == "daily_closing_fields")
            {
                row["id"] = "DCF-" + Guid.NewGuid().ToString("N").Substring(0, 10).ToUpperInvariant();
                row["name"] = "حقل جديد"; row["effect"] = "add"; row["defaultAmount"] = 0d;
                row["linkedTargetType"] = "none"; row["linkedCategory"] = String.Empty; row["linkedAccountId"] = String.Empty; row["linkedTxMode"] = "alayh";
            }
            else
            {
                row["id"] = "SRVTYPE-" + Guid.NewGuid().ToString("N").Substring(0, 10).ToUpperInvariant();
                row["name"] = "خدمة جديدة"; row["defaultPrice"] = 0d;
            }
            _table.Rows.Add(row); _grid.SelectedItem = _table.DefaultView[_table.Rows.Count - 1]; _status.Text = "أضيف صف جديد؛ أكمل بياناته قبل الحفظ.";
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            var selected = _grid.SelectedItems.Cast<object>().OfType<DataRowView>().ToList();
            foreach (var row in selected) row.Delete();
            _status.Text = selected.Count == 0 ? "حدد صفاً واحداً على الأقل للحذف." : "تم حذف " + selected.Count.ToString(CultureInfo.InvariantCulture) + " صف مؤقتاً؛ اضغط حفظ لتأكيد التغيير.";
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _grid.CommitEdit(DataGridEditingUnit.Cell, true); _grid.CommitEdit(DataGridEditingUnit.Row, true);
                var result = new JArray(); var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (DataRow row in _table.Rows)
                {
                    if (row.RowState == DataRowState.Deleted) continue;
                    var name = Convert.ToString(row["name"], CultureInfo.InvariantCulture).Trim();
                    if (name.Length == 0) throw new InvalidOperationException("اسم العنصر مطلوب.");
                    if (_collectionKind == "product_categories" || _collectionKind == "currencies")
                    {
                        if (!ids.Add(name)) throw new InvalidOperationException("يوجد عنصر مكرر: " + name);
                        result.Add(name);
                        continue;
                    }
                    var id = Convert.ToString(row["id"], CultureInfo.InvariantCulture).Trim();
                    if (id.Length == 0) throw new InvalidOperationException("معرف السجل مطلوب.");
                    if (!ids.Add(id)) throw new InvalidOperationException("يوجد معرف مكرر: " + id);
                    var obj = new JObject { ["id"] = id, ["name"] = name };
                    if (_collectionKind == "daily_closing_fields")
                    {
                        var effect = Convert.ToString(row["effect"], CultureInfo.InvariantCulture).Trim();
                        var target = Convert.ToString(row["linkedTargetType"], CultureInfo.InvariantCulture).Trim();
                        var mode = Convert.ToString(row["linkedTxMode"], CultureInfo.InvariantCulture).Trim();
                        double amount; if (!MoneyMath.TryParseDoubleInput(Convert.ToString(row["defaultAmount"], CultureInfo.InvariantCulture), out amount) || Double.IsNaN(amount) || Double.IsInfinity(amount) || amount < 0d || amount > 1000000000000d) throw new InvalidOperationException("المبلغ الافتراضي يجب أن يكون رقماً صالحاً بين صفر و1,000,000,000,000.");
                        if (effect != "add" && effect != "subtract") throw new InvalidOperationException("قيمة التأثير يجب أن تكون add أو subtract.");
                        if (target != "none" && target != "category" && target != "account") throw new InvalidOperationException("نوع الربط يجب أن يكون none أو category أو account.");
                        if (mode != "alayh" && mode != "lahu" && mode != "both") throw new InvalidOperationException("نوع الحركة يجب أن يكون alayh أو lahu أو both.");
                        obj["effect"] = effect; obj["defaultAmount"] = amount; obj["linkedTargetType"] = target;
                        obj["linkedCategory"] = Convert.ToString(row["linkedCategory"], CultureInfo.InvariantCulture);
                        obj["linkedAccountId"] = Convert.ToString(row["linkedAccountId"], CultureInfo.InvariantCulture); obj["linkedTxMode"] = mode;
                    }
                    else
                    {
                        double price; if (!MoneyMath.TryParseDoubleInput(Convert.ToString(row["defaultPrice"], CultureInfo.InvariantCulture), out price) || Double.IsNaN(price) || Double.IsInfinity(price) || price < 0d || price > 1000000000000d) throw new InvalidOperationException("السعر الافتراضي يجب أن يكون رقماً صالحاً بين صفر و1,000,000,000,000.");
                        obj["defaultPrice"] = price;
                    }
                    result.Add(obj);
                }
                if (_collectionKind == "currencies" && result.Count == 0)
                    throw new InvalidOperationException("يجب الاحتفاظ بعملة واحدة على الأقل.");
                Result = result; DialogResult = true;
            }
            catch (Exception ex) { _status.Text = ex.Message; }
        }

        private static SolidColorBrush Brush(string value) { return (SolidColorBrush)new BrushConverter().ConvertFromString(value); }
    }
}
