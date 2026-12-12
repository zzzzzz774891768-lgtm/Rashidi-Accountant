using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views
{
    public sealed class AnnualClosingConfirmWindow : Window
    {
        private readonly TextBox _typedYear;
        private readonly TextBlock _error;
        public string TypedYear { get { return _typedYear.Text; } }

        public AnnualClosingConfirmWindow(AnnualClosingEstimate estimate)
        {
            if (estimate == null) throw new ArgumentNullException("estimate");
            Title = "معاينة الإغلاق السنوي"; Width = 560; Height = 620; MinWidth = 520; MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterOwner; ResizeMode = ResizeMode.CanResize;
            FlowDirection = FlowDirection.RightToLeft; FontFamily = new FontFamily("Segoe UI"); Background = new SolidColorBrush(Color.FromRgb(244, 246, 249));
            var root = new DockPanel { Margin = new Thickness(18), LastChildFill = true };
            var title = new TextBlock { Text = "إقفال السنة المالية " + estimate.Year.ToString(CultureInfo.InvariantCulture), FontSize = 23, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(30, 64, 175)), Margin = new Thickness(0, 0, 0, 14) };
            DockPanel.SetDock(title, Dock.Top); root.Children.Add(title);
            var footer = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 12, 0, 0) };
            _error = new TextBlock { Foreground = Brushes.DarkRed, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 4, 2, 6) }; footer.Children.Add(_error);
            footer.Children.Add(new TextBlock { Text = "لتأكيد الترحيل اكتب السنة نفسها مرة أخرى:", FontWeight = FontWeights.SemiBold });
            _typedYear = new TextBox { Text = estimate.Year.ToString(CultureInfo.InvariantCulture), FontSize = 18, Padding = new Thickness(8), Margin = new Thickness(0, 6, 0, 8), MaxLength = 4 }; footer.Children.Add(_typedYear);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
            var confirm = new Button { Content = "اعتماد الإغلاق وترحيل الأرصدة", Padding = new Thickness(14, 9, 14, 9), Margin = new Thickness(3), Background = new SolidColorBrush(Color.FromRgb(30, 64, 175)), Foreground = Brushes.White, FontWeight = FontWeights.Bold };
            confirm.Click += (s, e) => { if (String.Equals(_typedYear.Text.Trim(), estimate.Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)) DialogResult = true; else _error.Text = "رقم السنة غير مطابق؛ لم يتم تنفيذ أي ترحيل."; };
            var cancel = new Button { Content = "إلغاء", Padding = new Thickness(14, 9, 14, 9), Margin = new Thickness(3) }; cancel.Click += (s, e) => DialogResult = false;
            buttons.Children.Add(confirm); buttons.Children.Add(cancel); footer.Children.Add(buttons); DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
            var warning = new TextBlock { Text = estimate.Warning ?? "", Foreground = new SolidColorBrush(Color.FromRgb(180, 83, 9)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
            var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 25, Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
                Text = "إجمالي المبيعات: " + F(estimate.GrossSales) + "\n" + "مرتجعات المبيعات: " + F(estimate.SalesReturns) + "\n" + "الخصومات: " + F(estimate.SalesDiscounts) + "\n" + "صافي المبيعات: " + F(estimate.NetSales) + "\n" + "تكلفة البضاعة المباعة: " + F(estimate.CostOfGoods) + "\n" + "أرباح المبيعات: " + F(estimate.SalesProfit) + "\n" + "أرباح البرمجة والطباعة: " + F(estimate.ProgrammingProfit) + "\n" + "الإيرادات الأخرى: " + F(estimate.AdditionalBalanceProfit) + "\n" + "المصروفات التشغيلية واليومية: " + F(estimate.TotalExpenses) + "\n" + "صافي الربح / الخسارة: " + F(estimate.EstimatedNetProfit) + "\n" + "قيمة المخزون الختامية: " + F(estimate.InventoryValue) + "\n" + "إجمالي السيولة: " + F(estimate.TotalLiquidity) + "\n" + "الصناديق النقدية: " + F(estimate.CashboxBalance) + "\n" + "الأرصدة البنكية: " + F(estimate.BankBalance) + "\n" + "المحافظ الإلكترونية: " + F(estimate.WalletBalance) + "\n" + "مبالغ مستحقة لنا لدى العملاء: " + F(estimate.CustomerReceivables) + "\n" + "مستحقات الموردين: " + F(estimate.SupplierPayables) + "\n" + "دفعات الموردين المقدمة: " + F(estimate.SupplierAdvances) + "\n" + "صافي رأس المال للسنة الجديدة: " + F(estimate.NetCapital) + "\n" + "عدد الفواتير: " + estimate.InvoiceCount + " • عدد القيود: " + estimate.TransactionCount };
            var body = new StackPanel(); body.Children.Add(warning); body.Children.Add(new Border { Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14), Child = summary });
            if (!estimate.CanClose) { confirm.IsEnabled = false; _error.Text = estimate.BlockReason ?? "الإغلاق غير متاح حالياً."; }
            var scroller = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; root.Children.Add(scroller); Content = root;
        }
        private static string F(double value) { return value.ToString("N2", CultureInfo.InvariantCulture); }
    }
}
