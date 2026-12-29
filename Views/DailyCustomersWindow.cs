using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public sealed class DailyCustomersPermissions
    {
        public bool Add, Edit, Delete, Pay, Sell, Export;
    }

    internal static class DailyUi
    {
        public static Brush Paint(string hex) { return (Brush)new BrushConverter().ConvertFromString(hex); }

        public static void Setup(Window w, string title, double width, double height)
        {
            w.Title = title; w.Width = width; w.Height = height;
            w.MinWidth = Math.Min(width, 420); w.MinHeight = Math.Min(height, 360);
            w.MaxHeight = SystemParameters.WorkArea.Height;
            w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            w.FlowDirection = FlowDirection.RightToLeft;
            w.FontFamily = new FontFamily("Segoe UI"); w.Background = Paint("#F8F6F0");
        }

        public static Button MakeButton(string text, Action click, string background = null, string foreground = null)
        {
            var b = new Button { Content = text, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(3), MinHeight = 32, FontWeight = FontWeights.SemiBold };
            if (background != null) b.Background = Paint(background);
            if (foreground != null) b.Foreground = Paint(foreground);
            b.Click += (s, e) =>
            {
                try { click(); }
                catch (InvalidOperationException ex) { MessageBox.Show(ErrorReporter.SafeMessage(ex, "تعذر تنفيذ العملية."), "العملاء اليوميون", MessageBoxButton.OK, MessageBoxImage.Warning); }
                catch (Exception ex) { ErrorReporter.Report("العملاء اليوميون", ex, "تعذر تنفيذ العملية. لم يتم تأكيد الحفظ."); }
            };
            return b;
        }

        public static DataGrid MakeGrid(params string[] columns)
        {
            var grid = new DataGrid
            {
                AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, SelectionMode = DataGridSelectionMode.Single,
                HeadersVisibility = DataGridHeadersVisibility.Column, RowHeight = 30, Background = Brushes.White,
                Margin = new Thickness(0, 6, 0, 6)
            };
            for (var i = 0; i < columns.Length; i++)
                grid.Columns.Add(new DataGridTextColumn { Header = columns[i], Binding = new Binding("Cells[" + i + "]"), Width = new DataGridLength(i == 1 ? 2 : 1, DataGridLengthUnitType.Star) });
            return grid;
        }

        public static string Money(decimal value) { return value.ToString("#,##0.##", CultureInfo.InvariantCulture); }
    }

    internal sealed class DailyGridRow
    {
        public string[] Cells { get; set; }
        public object Item { get; set; }
    }

    /// <summary>نموذج إدخال صغير مشترك للإضافة والتعديل والسداد والبيع.</summary>
    internal sealed class DailyFormWindow : Window
    {
        public readonly StackPanel Fields = new StackPanel { Margin = new Thickness(14) };

        public DailyFormWindow(Window owner, string title)
        {
            DailyUi.Setup(this, title, 440, 560);
            Owner = owner;
            Content = new ScrollViewer { Content = Fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        public T Add<T>(string label, T control) where T : FrameworkElement
        {
            Fields.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 3), FontWeight = FontWeights.SemiBold });
            control.MinHeight = 30;
            Fields.Children.Add(control);
            return control;
        }

        public void Finish(Action save)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
            row.Children.Add(DailyUi.MakeButton("حفظ", () => { save(); DialogResult = true; }, "#D6A22A", "#1C1408"));
            row.Children.Add(DailyUi.MakeButton("إلغاء", () => DialogResult = false));
            Fields.Children.Add(row);
        }

        public static TextBox Input(string value = "") { return new TextBox { Text = value, VerticalContentAlignment = VerticalAlignment.Center }; }
        public static DatePicker Picker(string value)
        {
            DateTime parsed;
            if (!DateTime.TryParseExact(value ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)) parsed = DateTime.Today;
            return new DatePicker { SelectedDate = parsed };
        }
        public static string DateText(DatePicker picker)
        {
            if (picker.SelectedDate == null) throw new InvalidOperationException("اختر التاريخ.");
            return picker.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        public static decimal Number(TextBox box, string label)
        {
            decimal value;
            if (!DailyCustomersEngine.TryParseNumber(box.Text, out value)) throw new InvalidOperationException("أدخل " + label + " بشكل صحيح.");
            return value;
        }
    }

    public sealed class DailyCustomersWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace;
        private readonly string _userName;
        private readonly DailyCustomersPermissions _can;
        private readonly TextBox _search = new TextBox { Width = 240, MinHeight = 30, VerticalContentAlignment = VerticalAlignment.Center };
        private readonly ComboBox _filter = new ComboBox { Width = 140, MinHeight = 30, Margin = new Thickness(8, 0, 0, 0) };
        private readonly TextBlock _totals = new TextBlock { FontSize = 14, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        private readonly DataGrid _grid = DailyUi.MakeGrid("التاريخ", "العميل والتفاصيل", "الأصل", "المسدد", "المتبقي", "الحالة");
        private List<DailyCustomerRow> _rows = new List<DailyCustomerRow>();

        public DailyCustomersWindow(AccountingWorkspaceService workspace, string userName, DailyCustomersPermissions permissions)
        {
            _workspace = workspace; _userName = userName; _can = permissions;
            DailyUi.Setup(this, "العملاء اليوميين - محاسب الراشدي", 900, 620);

            var root = new DockPanel { Margin = new Thickness(12) };
            var top = new StackPanel(); DockPanel.SetDock(top, Dock.Top);
            var bar = new WrapPanel();
            bar.Children.Add(new TextBlock { Text = "بحث: ", VerticalAlignment = VerticalAlignment.Center });
            bar.Children.Add(_search);
            foreach (var item in new[] { "الكل", "غير مسدد", "مسدد كامل" }) _filter.Items.Add(item);
            _filter.SelectedIndex = 0;
            bar.Children.Add(_filter);
            var add = DailyUi.MakeButton("＋ إضافة", () => EditEntry(this, null), "#D6A22A", "#1C1408"); add.IsEnabled = _can.Add; bar.Children.Add(add);
            var sell = DailyUi.MakeButton("بيع صنف", () => Sell(this, null)); sell.IsEnabled = _can.Sell; bar.Children.Add(sell);
            bar.Children.Add(DailyUi.MakeButton("التفاصيل والسداد", OpenSelected));
            var pdf = DailyUi.MakeButton("PDF للقائمة", ExportList); pdf.IsEnabled = _can.Export; bar.Children.Add(pdf);
            top.Children.Add(bar); top.Children.Add(_totals);
            root.Children.Add(top);
            root.Children.Add(_grid);
            Content = root;

            _search.TextChanged += (s, e) => Render();
            _filter.SelectionChanged += (s, e) => Render();
            _grid.MouseDoubleClick += (s, e) => OpenSelected();
            Loaded += (s, e) => Reload();
            Activated += (s, e) => Reload();
        }

        private void Reload()
        {
            try { _rows = DailyCustomersEngine.BuildRows(_workspace.ReadCollection("transactions")); Render(); }
            catch (Exception ex) { _totals.Text = ErrorReporter.SafeMessage(ex, "تعذرت قراءة البيانات."); }
        }

        private IEnumerable<DailyCustomerRow> Filtered()
        {
            var query = DailyCustomersEngine.NormalizeDigits(_search.Text);
            return _rows.Where(r => (_filter.SelectedIndex == 0 || (_filter.SelectedIndex == 2) == r.IsSettled) &&
                (query.Length == 0 || DailyCustomersEngine.NormalizeDigits(r.Name + " " + r.Details + " " + r.Date).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0));
        }

        private void Render()
        {
            var selected = (_grid.SelectedItem as DailyGridRow)?.Item as DailyCustomerRow;
            var list = Filtered().Select(r => new DailyGridRow
            {
                Item = r,
                Cells = new[] { r.Date, r.Details.Length == 0 ? r.Name : r.Name + " — " + r.Details, DailyUi.Money(r.Original), DailyUi.Money(r.Paid), DailyUi.Money(r.Remaining), r.Status }
            }).ToList();
            _grid.ItemsSource = list;
            if (selected != null) _grid.SelectedItem = list.FirstOrDefault(x => (string)((DailyCustomerRow)x.Item).Entry["id"] == (string)selected.Entry["id"]);
            _totals.Text = "المتبقي عليهم: " + DailyUi.Money(_rows.Where(r => r.Direction == "alayh").Sum(r => r.Remaining)) +
                "    |    المتبقي لهم: " + DailyUi.Money(_rows.Where(r => r.Direction == "lahu").Sum(r => r.Remaining)) +
                "    |    معاملات مفتوحة: " + _rows.Count(r => !r.IsSettled);
        }

        private void OpenSelected()
        {
            var row = (_grid.SelectedItem as DailyGridRow)?.Item as DailyCustomerRow;
            if (row == null) throw new InvalidOperationException("حدد معاملة أولاً.");
            ShowDetails((string)row.Entry["id"]);
            Reload();
        }

        private void ShowDetails(string entryId)
        {
            var window = new Window { Owner = this };
            DailyUi.Setup(window, "تفاصيل العميل اليومي", 760, 540);
            var root = new DockPanel { Margin = new Thickness(12) };
            var header = new TextBlock { FontSize = 14, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap };
            var buttons = new WrapPanel();
            var grid = DailyUi.MakeGrid("التاريخ", "البيان", "عليه", "له");
            DockPanel.SetDock(header, Dock.Top); DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(header); root.Children.Add(buttons); root.Children.Add(grid);
            window.Content = root;
            DailyCustomerRow row = null;

            Action refresh = () =>
            {
                row = DailyCustomersEngine.BuildRows(_workspace.ReadCollection("transactions")).FirstOrDefault(r => (string)r.Entry["id"] == entryId);
                if (row == null) { window.Close(); return; }
                header.Text = row.Name + "    |    " + row.Status + "    |    إجمالي عليه: " + DailyUi.Money(row.AlayhTotal) +
                    "    |    إجمالي له: " + DailyUi.Money(row.LahuTotal) + "    |    المتبقي: " + DailyUi.Money(row.Remaining);
                grid.ItemsSource = new[] { row.Entry }.Concat(row.Movements).Select(tx =>
                {
                    var alayh = (string)tx["lahuAlayhMode"] != "lahu";
                    var amount = DailyUi.Money(MoneyMath.Round(MoneyMath.D(tx, "amount")));
                    return new DailyGridRow { Item = tx, Cells = new[] { (string)tx["date"], (string)tx["description"], alayh ? amount : "", alayh ? "" : amount } };
                }).ToList();
            };
            Func<JObject> selected = () =>
            {
                var item = (grid.SelectedItem as DailyGridRow)?.Item as JObject;
                if (item == null) throw new InvalidOperationException("حدد حركة من الجدول أولاً.");
                return item;
            };
            Action<string, Action, bool> button = (text, click, enabled) =>
            {
                var b = DailyUi.MakeButton(text, () => { click(); refresh(); });
                b.IsEnabled = enabled; buttons.Children.Add(b);
            };

            button("سداد (له)", () => Pay(window, row, null, "lahu", 0m), _can.Pay);
            button("سداد كامل", () =>
            {
                if (row.IsSettled) throw new InvalidOperationException("الحساب مسدد بالفعل.");
                Pay(window, row, null, row.Direction == "alayh" ? "lahu" : "alayh", row.Remaining);
            }, _can.Pay);
            button("إضافة (عليه)", () => Pay(window, row, null, "alayh", 0m), _can.Pay);
            button("بيع صنف", () => Sell(window, row), _can.Sell);
            button("تعديل المحدد", () =>
            {
                var tx = selected();
                if ((string)tx["id"] == entryId) EditEntry(window, row);
                else Pay(window, row, tx, (string)tx["lahuAlayhMode"], MoneyMath.Round(MoneyMath.D(tx, "amount")));
            }, _can.Edit);
            button("حذف المحدد", () =>
            {
                var tx = selected();
                var isRoot = (string)tx["id"] == entryId;
                var question = isRoot ? "حذف المعاملة وجميع دفعاتها (" + row.Movements.Count + ")؟ سيُحدَّث الصندوق والإغلاق والمخزون." : "حذف هذه الحركة؟";
                if (MessageBox.Show(window, question, "تأكيد الحذف", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                    _workspace.DeleteDailyCustomerTransaction((string)tx["id"]);
            }, _can.Delete);
            button("PDF كشف العميل", () => ExportStatement(window, row), _can.Export);

            refresh();
            if (row != null) window.ShowDialog();
        }

        private void EditEntry(Window owner, DailyCustomerRow row)
        {
            var form = new DailyFormWindow(owner, row == null ? "إضافة معاملة عميل يومي" : "تعديل المعاملة");
            var name = form.Add("اسم العميل *", DailyFormWindow.Input(row?.Name ?? ""));
            var mode = form.Add("نوع المعاملة", new ComboBox { ItemsSource = new[] { "أعطيته (عليه)", "استلمت منه (له)" }, SelectedIndex = row != null && row.Mode == "lahu" ? 1 : 0 });
            var source = form.Add("المصدر", new ComboBox { ItemsSource = new[] { "الصندوق الرئيسي", "رصيد افتتاحي (لا يؤثر في الصندوق)" }, SelectedIndex = row != null && (string)row.Entry["counterAccountId"] == DailyCustomersEngine.CapitalAccountId ? 1 : 0 });
            var amount = form.Add("المبلغ *", DailyFormWindow.Input(row == null ? "" : row.Original.ToString("0.##", CultureInfo.InvariantCulture)));
            var date = form.Add("التاريخ", DailyFormWindow.Picker(row?.Date));
            var details = form.Add("التفاصيل (اختياري)", DailyFormWindow.Input(row?.Details ?? ""));
            form.Finish(() => _workspace.SaveDailyCustomerEntry((string)row?.Entry["id"], name.Text, details.Text,
                DailyFormWindow.Number(amount, "المبلغ"), mode.SelectedIndex == 1 ? "lahu" : "alayh",
                DailyFormWindow.DateText(date), source.SelectedIndex == 1, _userName));
            if (form.ShowDialog() == true) Reload();
        }

        private void Pay(Window owner, DailyCustomerRow row, JObject payment, string mode, decimal initial)
        {
            var form = new DailyFormWindow(owner, payment != null ? "تعديل الدفعة" : mode == "lahu" ? "سداد (يدخل الصندوق)" : "إضافة عليه (يخرج من الصندوق)");
            var amount = form.Add("المبلغ *", DailyFormWindow.Input(initial > 0m ? initial.ToString("0.##", CultureInfo.InvariantCulture) : ""));
            var date = form.Add("التاريخ", DailyFormWindow.Picker((string)payment?["date"]));
            var oldNote = ""; string unused;
            if (payment != null) DailyCustomersEngine.ParseDescription((string)payment["description"], out unused, out oldNote);
            var note = form.Add("ملاحظة (اختياري)", DailyFormWindow.Input(oldNote));
            form.Finish(() => _workspace.SaveDailyCustomerPayment((string)row.Entry["id"], (string)payment?["id"],
                DailyFormWindow.Number(amount, "المبلغ"), mode, DailyFormWindow.DateText(date), note.Text, _userName));
            form.ShowDialog();
        }

        private void Sell(Window owner, DailyCustomerRow row)
        {
            var products = _workspace.ReadCollection("products")
                .Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") && (p["active"] == null || MoneyMath.B(p, "active")))
                .OrderBy(p => (string)p["name"]).ToList();
            var form = new DailyFormWindow(owner, "بيع صنف (يُضاف عليه ويخصم من المخزون)");
            var name = form.Add("اسم العميل *", DailyFormWindow.Input(row?.Name ?? ""));
            name.IsEnabled = row == null;
            var search = form.Add("ابحث بالاسم أو الباركود", DailyFormWindow.Input());
            var list = form.Add("الصنف *", new ListBox { Height = 120, DisplayMemberPath = "Display" });
            var quantity = form.Add("الكمية *", DailyFormWindow.Input("1"));
            var price = form.Add("سعر البيع *", DailyFormWindow.Input());
            var date = form.Add("التاريخ", DailyFormWindow.Picker(null));
            var note = form.Add("ملاحظة (اختياري)", DailyFormWindow.Input());
            Action filter = () =>
            {
                var q = DailyCustomersEngine.NormalizeDigits(search.Text);
                list.ItemsSource = products.Where(p => q.Length == 0 ||
                        DailyCustomersEngine.NormalizeDigits((string)p["name"] + " " + (string)p["barcode"] + " " + (string)p["code"]).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    .Take(100).Select(p => new ProductChoice { Product = p }).ToList();
            };
            search.TextChanged += (s, e) => filter();
            list.SelectionChanged += (s, e) =>
            {
                var choice = list.SelectedItem as ProductChoice;
                if (choice != null) price.Text = MoneyMath.D(choice.Product, "salePrice").ToString("0.##", CultureInfo.InvariantCulture);
            };
            filter();
            form.Finish(() =>
            {
                var choice = list.SelectedItem as ProductChoice;
                if (choice == null) throw new InvalidOperationException("اختر الصنف أولاً.");
                _workspace.SellToDailyCustomer((string)row?.Entry["id"], name.Text, note.Text, (string)choice.Product["id"],
                    DailyFormWindow.Number(quantity, "الكمية"), DailyFormWindow.Number(price, "السعر"), DailyFormWindow.DateText(date), _userName);
            });
            if (form.ShowDialog() == true) Reload();
        }

        private sealed class ProductChoice
        {
            public JObject Product { get; set; }
            public string Display
            {
                get { return (string)Product["name"] + "   (المتوفر: " + MoneyMath.D(Product, "currentQty").ToString("0.####", CultureInfo.InvariantCulture) + ")"; }
            }
        }

        private void ExportList()
        {
            var headers = new List<string> { "التاريخ", "العميل", "الأصل", "المسدد", "المتبقي", "الحالة" };
            var rows = Filtered().Select(r => (IList<string>)new List<string> { r.Date, r.Name, DailyUi.Money(r.Original), DailyUi.Money(r.Paid), DailyUi.Money(r.Remaining), r.Status }).ToList();
            Preview(this, "كشف العملاء اليوميين", _totals.Text, headers, rows, "daily-customers");
        }

        private void ExportStatement(Window owner, DailyCustomerRow row)
        {
            var headers = new List<string> { "التاريخ", "البيان", "عليه", "له" };
            var rows = new[] { row.Entry }.Concat(row.Movements).Select(tx =>
            {
                var alayh = (string)tx["lahuAlayhMode"] != "lahu";
                var amount = DailyUi.Money(MoneyMath.Round(MoneyMath.D(tx, "amount")));
                return (IList<string>)new List<string> { (string)tx["date"], (string)tx["description"], alayh ? amount : "", alayh ? "" : amount };
            }).ToList();
            var summary = "إجمالي عليه: " + DailyUi.Money(row.AlayhTotal) + " | إجمالي له: " + DailyUi.Money(row.LahuTotal) + " | المتبقي: " + DailyUi.Money(row.Remaining) + " (" + row.Status + ")";
            Preview(owner, "كشف عميل يومي: " + row.Name, summary, headers, rows, "daily-customer");
        }

        private void Preview(Window owner, string title, string summary, List<string> headers, List<IList<string>> rows, string fileName)
        {
            var store = _workspace.ReadStore();
            var subtitle = "تاريخ الكشف: " + DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            PdfDocumentPreviewWindow.ShowPreview(owner, title, subtitle, summary, headers, rows, fileName + ".pdf",
                path => PdfExportService.ExportGridReport(path, (string)store["name"], (string)store["address"], (string)store["phone"],
                    title, subtitle, summary, _userName, headers, rows, store), store);
        }
    }
}
