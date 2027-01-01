using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>
    /// Android-parity annual close wizard: readiness review, carry-forward preview,
    /// and a separate final confirmation requiring the user to type the year.
    /// No data is mutated until DialogResult becomes true on step three.
    /// </summary>
    public sealed class AnnualClosingConfirmWindow : Window
    {
        private readonly AnnualClosingEstimate _estimate;
        private readonly TextBox _typedYear;
        private readonly TextBlock _error;
        private readonly TextBlock _stepIndicator;
        private readonly StackPanel _body;
        private readonly Button _back;
        private readonly Button _next;
        private int _step = 1;

        public string TypedYear { get { return _typedYear.Text; } }

        public AnnualClosingConfirmWindow(AnnualClosingEstimate estimate)
        {
            if (estimate == null) throw new ArgumentNullException("estimate");
            if (!estimate.CanClose) throw new InvalidOperationException("لا يمكن فتح معالج الإغلاق لسنة غير متاحة.");
            _estimate = estimate;
            Title = "مراجعة وإغلاق السنة المالية";
            Width = 760; Height = 700; MinWidth = 650; MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.CanResize;
            FlowDirection = FlowDirection.RightToLeft;
            FontFamily = new FontFamily("Segoe UI");
            Background = new SolidColorBrush(Color.FromRgb(244, 247, 251));

            var root = new DockPanel { Margin = new Thickness(18), LastChildFill = true };
            var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            heading.Children.Add(new TextBlock
            {
                Text = "إقفال السنة المالية " + estimate.Year.ToString(CultureInfo.InvariantCulture),
                FontSize = 23, FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(26, 43, 67))
            });
            heading.Children.Add(new TextBlock
            {
                Text = "لا يتم ترحيل أي رصيد قبل إكمال المراحل الثلاث ومراجعة المعاينة.",
                FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(94, 108, 125)),
                Margin = new Thickness(0, 4, 0, 0)
            });
            _stepIndicator = new TextBlock { FontSize = 12, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(29, 145, 105)), Margin = new Thickness(0, 8, 0, 0) };
            heading.Children.Add(_stepIndicator);
            DockPanel.SetDock(heading, Dock.Top);
            root.Children.Add(heading);

            var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            _error = new TextBlock { Foreground = Brushes.DarkRed, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 2, 2, 7) };
            footer.Children.Add(_error);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
            _back = new Button { Content = "رجوع", Padding = new Thickness(15, 9, 15, 9), Margin = new Thickness(3) };
            _back.Click += Back_Click;
            _next = new Button { Content = "متابعة", Padding = new Thickness(17, 9, 17, 9), Margin = new Thickness(3), Background = new SolidColorBrush(Color.FromRgb(29, 145, 105)), Foreground = Brushes.White, FontWeight = FontWeights.Bold, IsDefault = true };
            _next.Click += Next_Click;
            var cancel = new Button { Content = "إلغاء", Padding = new Thickness(15, 9, 15, 9), Margin = new Thickness(3), IsCancel = true };
            cancel.Click += delegate { DialogResult = false; };
            buttons.Children.Add(_back);
            buttons.Children.Add(_next);
            buttons.Children.Add(cancel);
            footer.Children.Add(buttons);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            _typedYear = new TextBox { Text = String.Empty, FontSize = 19, Padding = new Thickness(9), MaxLength = 4, Width = 160, HorizontalAlignment = HorizontalAlignment.Right };
            _typedYear.TextChanged += delegate { if (_step == 3) UpdateFooter(); };
            _body = new StackPanel { Margin = new Thickness(2, 4, 2, 4) };
            root.Children.Add(new ScrollViewer
            {
                Content = _body,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            });
            Content = root;
            RenderStep();
        }

        private void RenderStep()
        {
            _body.Children.Clear();
            _error.Text = String.Empty;
            _stepIndicator.Text = "المرحلة " + _step.ToString(CultureInfo.InvariantCulture) + " من 3";
            if (_step == 1) RenderReadiness();
            else if (_step == 2) RenderPreview();
            else RenderFinalConfirmation();
            UpdateFooter();
        }

        private void RenderReadiness()
        {
            _body.Children.Add(Section("1/3 — فحص جاهزية الإغلاق"));
            _body.Children.Add(InfoCard("السنة المالية", _estimate.Year.ToString(CultureInfo.InvariantCulture)));
            _body.Children.Add(InfoCard("الفترة", _estimate.Year.ToString("0000", CultureInfo.InvariantCulture) + "-01-01 إلى " + _estimate.Year.ToString("0000", CultureInfo.InvariantCulture) + "-12-31"));
            _body.Children.Add(InfoCard("السجلات التي ستدخل في الإغلاق", _estimate.InvoiceCount.ToString("N0", CultureInfo.InvariantCulture) + " فاتورة • " + _estimate.TransactionCount.ToString("N0", CultureInfo.InvariantCulture) + " حركة"));
            _body.Children.Add(InfoCard("الأرشيف المتوقع", "مبيعات " + _estimate.ArchivedSalesCount.ToString("N0", CultureInfo.InvariantCulture) + " • مشتريات " + _estimate.ArchivedPurchasesCount.ToString("N0", CultureInfo.InvariantCulture) + " • آجلة " + _estimate.ArchivedCreditCount.ToString("N0", CultureInfo.InvariantCulture) + " • مصروفات " + _estimate.ArchivedExpensesCount.ToString("N0", CultureInfo.InvariantCulture)));
            _body.Children.Add(Section("نتيجة فحص البيانات"));
            _body.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(255, 251, 235)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(245, 190, 80)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(13),
                Child = new TextBlock { Text = String.IsNullOrWhiteSpace(_estimate.Warning) ? "لم تُكتشف تحذيرات جاهزية أساسية." : _estimate.Warning, TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(124, 75, 10)) }
            });
            _body.Children.Add(new TextBlock
            {
                Text = "راجع اكتمال الفواتير والعمليات والإقفالات اليومية والمخزون. التحذيرات لا تُخفي الأرقام ولا تُنفذ الترحيل تلقائيًا.",
                TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(94, 108, 125)), FontSize = 12, Margin = new Thickness(3, 9, 3, 3)
            });
        }

        private void RenderPreview()
        {
            _body.Children.Add(Section("2/3 — معاينة النتائج والأرصدة المرحلة"));
            var metrics = new List<Tuple<string, double>>
            {
                Tuple.Create("إجمالي المبيعات", _estimate.GrossSales),
                Tuple.Create("مرتجعات المبيعات", _estimate.SalesReturns),
                Tuple.Create("خصومات المبيعات", _estimate.SalesDiscounts),
                Tuple.Create("صافي المبيعات", _estimate.NetSales),
                Tuple.Create("تكلفة البضاعة المباعة", _estimate.CostOfGoods),
                Tuple.Create("أرباح المبيعات", _estimate.SalesProfit),
                Tuple.Create("أرباح البرمجة والطباعة", _estimate.ProgrammingProfit),
                Tuple.Create("أرباح الرصيد الإضافي", _estimate.AdditionalBalanceProfit),
                Tuple.Create("إجمالي الإيرادات", _estimate.TotalRevenue),
                Tuple.Create("المصروفات التشغيلية", _estimate.OperatingExpenses),
                Tuple.Create("المصروفات اليومية", _estimate.DailyExpenses),
                Tuple.Create("التسويات الجردية", _estimate.InventoryAdjustments),
                Tuple.Create("إجمالي المصروفات", _estimate.TotalExpenses),
                Tuple.Create("صافي الربح / الخسارة", _estimate.EstimatedNetProfit),
                Tuple.Create("قيمة المخزون الختامية", _estimate.InventoryValue),
                Tuple.Create("ديون العملاء لنا", _estimate.CustomerReceivables),
                Tuple.Create("مستحقات الموردين علينا", _estimate.SupplierPayables),
                Tuple.Create("دفعات الموردين المقدمة", _estimate.SupplierAdvances),
                Tuple.Create("الصناديق النقدية", _estimate.CashboxBalance),
                Tuple.Create("الأرصدة البنكية", _estimate.BankBalance),
                Tuple.Create("المحافظ الإلكترونية", _estimate.WalletBalance),
                Tuple.Create("إجمالي السيولة", _estimate.TotalLiquidity),
                Tuple.Create("صافي رأس المال للسنة الجديدة", _estimate.NetCapital)
            };
            var grid = new DataGrid
            {
                AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
                HeadersVisibility = DataGridHeadersVisibility.Column, RowHeight = 29,
                ColumnHeaderHeight = 32, Height = 330, Margin = new Thickness(0, 2, 0, 8),
                AlternatingRowBackground = new SolidColorBrush(Color.FromRgb(247, 249, 252))
            };
            grid.Columns.Add(new DataGridTextColumn { Header = "البند", Binding = new System.Windows.Data.Binding("Name"), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
            grid.Columns.Add(new DataGridTextColumn { Header = "القيمة", Binding = new System.Windows.Data.Binding("Value"), Width = 180 });
            grid.ItemsSource = metrics.Select(x => new MetricRow { Name = x.Item1, Value = F(x.Item2) }).ToList();
            _body.Children.Add(grid);

            _body.Children.Add(Section("جدول ترحيل أرصدة الحسابات إلى السنة التالية"));
            var carry = _estimate.CarryForwardRows ?? new JArray();
            var carryGrid = new DataGrid
            {
                AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
                HeadersVisibility = DataGridHeadersVisibility.Column, RowHeight = 29,
                ColumnHeaderHeight = 32, Height = Math.Min(250, Math.Max(80, 36 + carry.Count * 29)),
                AlternatingRowBackground = new SolidColorBrush(Color.FromRgb(247, 249, 252))
            };
            carryGrid.Columns.Add(new DataGridTextColumn { Header = "الحساب", Binding = new System.Windows.Data.Binding("Name"), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
            carryGrid.Columns.Add(new DataGridTextColumn { Header = "رصيد البداية", Binding = new System.Windows.Data.Binding("Opening"), Width = 120 });
            carryGrid.Columns.Add(new DataGridTextColumn { Header = "صافي الحركة", Binding = new System.Windows.Data.Binding("Movement"), Width = 120 });
            carryGrid.Columns.Add(new DataGridTextColumn { Header = "رصيد النهاية", Binding = new System.Windows.Data.Binding("Closing"), Width = 120 });
            carryGrid.ItemsSource = carry.OfType<JObject>().Select(x => new CarryRow
            {
                Name = S(x, "accountName"), Opening = F(MoneyMath.D(x, "openingBalance")),
                Movement = F(MoneyMath.D(x, "netMovement")), Closing = F(MoneyMath.D(x, "closingBalance"))
            }).ToList();
            _body.Children.Add(carryGrid);
            _body.Children.Add(new TextBlock
            {
                Text = "ستُحفظ الأرصدة الختامية كأرصدة افتتاحية للسنة التالية. ستُربط الحركات بمعرّف الإغلاق السنوي، ولن تُنقل إلى سلة المحذوفات.",
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(94, 108, 125)), Margin = new Thickness(3, 9, 3, 3)
            });
        }

        private void RenderFinalConfirmation()
        {
            _body.Children.Add(Section("3/3 — التأكيد النهائي القاطع"));
            _body.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(255, 241, 242)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(225, 90, 100)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(14),
                Child = new TextBlock
                {
                    Text = "هذا الإجراء سيغلق السنة " + _estimate.Year.ToString(CultureInfo.InvariantCulture) + " نهائيًا، ويربط سجلاتها بالأرشيف السنوي، ويرحّل الأرصدة الختامية إلى بداية السنة التالية. بعد الإغلاق لن يسمح النظام بتعديل الحركات المؤرخة داخل الفترة المغلقة.",
                    TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(153, 27, 27)), FontWeight = FontWeights.SemiBold
                }
            });
            _body.Children.Add(new TextBlock { Text = "للتأكيد النهائي اكتب رقم السنة كما هو:", FontWeight = FontWeights.Bold, FontSize = 14, Margin = new Thickness(3, 14, 3, 6) });
            _body.Children.Add(_typedYear);
            _body.Children.Add(new TextBlock { Text = "السنة المطلوبة: " + _estimate.Year.ToString(CultureInfo.InvariantCulture), FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(94, 108, 125)), Margin = new Thickness(3, 6, 3, 0) });
        }

        private void Next_Click(object sender, RoutedEventArgs e)
        {
            if (_step == 1) { _step = 2; RenderStep(); return; }
            if (_step == 2) { _step = 3; RenderStep(); _typedYear.Focus(); return; }
            if (!String.Equals(_typedYear.Text.Trim(), _estimate.Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                _error.Text = "رقم السنة غير مطابق. لم يتم تنفيذ أي ترحيل.";
                return;
            }
            DialogResult = true;
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (_step <= 1) { DialogResult = false; return; }
            _step--;
            RenderStep();
        }

        private void UpdateFooter()
        {
            _back.Content = _step == 1 ? "إلغاء المراجعة" : "رجوع";
            _next.Content = _step == 1 ? "نعم، متابعة إلى المعاينة" : _step == 2 ? "اعتماد المعاينة والمتابعة" : "إغلاق السنة نهائيًا";
            _next.IsEnabled = _step != 3 || String.Equals(_typedYear.Text.Trim(), _estimate.Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            _next.Background = new SolidColorBrush(_step == 3 ? Color.FromRgb(190, 55, 65) : Color.FromRgb(29, 145, 105));
        }

        private static Border Section(string title)
        {
            return new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                CornerRadius = new CornerRadius(7), Padding = new Thickness(11, 8, 11, 8),
                Margin = new Thickness(0, 8, 0, 6),
                Child = new TextBlock { Text = title, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(26, 43, 67)) }
            };
        }

        private static Border InfoCard(string label, string value)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(94, 108, 125)) });
            stack.Children.Add(new TextBlock { Text = value, FontSize = 15, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(26, 43, 67)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
            return new Border { Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(220, 227, 236)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(11), Margin = new Thickness(0, 3, 0, 3), Child = stack };
        }

        private static string S(JObject obj, string key)
        { return obj == null || obj[key] == null || obj[key].Type == JTokenType.Null ? String.Empty : obj[key].ToString(); }
        private static string F(double value) { return value.ToString("N2", CultureInfo.InvariantCulture); }

        private sealed class MetricRow { public string Name { get; set; } public string Value { get; set; } }
        private sealed class CarryRow { public string Name { get; set; } public string Opening { get; set; } public string Movement { get; set; } public string Closing { get; set; } }
    }
}
