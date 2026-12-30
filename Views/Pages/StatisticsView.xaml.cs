using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class StatisticsView : UserControl, IWorkspaceRecordsPage
    {
        private bool _settingDates;
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public event EventHandler OpenReportsRequested;
        public event EventHandler SmartRecapRequested;
        public event Action<string, string> DateRangeChanged;
        public string FromDate { get { return FormatDate(dpFrom.SelectedDate); } }
        public string ToDate { get { return FormatDate(dpTo.SelectedDate); } }

        public StatisticsView()
        {
            InitializeComponent();
            SetDateRange(DateTime.Today, DateTime.Today);
        }
        public void SetDateRange(DateTime? from, DateTime? to)
        {
            _settingDates = true;
            dpFrom.SelectedDate = from.HasValue ? from.Value.Date : (DateTime?)null;
            dpTo.SelectedDate = to.HasValue ? to.Value.Date : (DateTime?)null;
            _settingDates = false;
        }
        private static string FormatDate(DateTime? date)
        {
            return date.HasValue ? date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : String.Empty;
        }
        private bool _accessAllowed = true;
        private void DateRange_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_settingDates || !_accessAllowed) return;
            var handler = DateRangeChanged;
            if (handler != null) handler(FromDate, ToDate);
        }
        private void QuickDate_Click(object sender, RoutedEventArgs e)
        {
            if (!_accessAllowed) return;
            var button = sender as Button;
            var tag = button == null || button.Tag == null ? "today" : button.Tag.ToString();
            var today = DateTime.Today;
            DateTime? from = today;
            DateTime? to = today;
            if (tag == "yesterday") { from = today.AddDays(-1); to = today.AddDays(-1); }
            else if (tag == "week") { from = today.AddDays(-6); }
            else if (tag == "month") { from = new DateTime(today.Year, today.Month, 1); }
            else if (tag == "last_month")
            {
                var firstThis = new DateTime(today.Year, today.Month, 1);
                from = firstThis.AddMonths(-1);
                to = firstThis.AddDays(-1);
            }
            else if (tag == "year") { from = new DateTime(today.Year, 1, 1); }
            else if (tag == "all") { from = null; to = null; }
            SetDateRange(from, to);
            var handler = DateRangeChanged;
            if (handler != null) handler(FromDate, ToDate);
        }
        private void OpenReports_Click(object sender, RoutedEventArgs e)
        {
            var handler = OpenReportsRequested;
            if (handler != null) handler(this, EventArgs.Empty);
        }
        private void SmartRecap_Click(object sender, RoutedEventArgs e)
        {
            var handler = SmartRecapRequested;
            if (_accessAllowed && handler != null) handler(this, EventArgs.Empty);
        }

        /// <summary>مجمل الربح ورصيد الصندوق الرئيسي ورسم المقارنة المالية.</summary>
        public void SetFinancials(double sales, double cost, double gross, double expenses, double net, double mainCash,
            bool canViewProfit, bool canViewCash)
        {
            pnlFinancials.Visibility = canViewProfit || canViewCash ? Visibility.Visible : Visibility.Collapsed;
            var parts = new System.Collections.Generic.List<string>();
            if (canViewProfit) parts.Add("مجمل الربح: " + gross.ToString("#,##0.##", CultureInfo.InvariantCulture));
            if (canViewCash) parts.Add("رصيد الصندوق الرئيسي: " + mainCash.ToString("#,##0.##", CultureInfo.InvariantCulture));
            txtFinancialHeadline.Text = String.Join("    |    ", parts);
            pnlComparisonBars.Children.Clear();
            if (!canViewProfit) return;
            var maximum = Math.Max(1d, Math.Max(Math.Max(sales, cost), Math.Max(expenses, Math.Abs(net))));
            AddBar("المبيعات", sales, maximum, "#059669");
            AddBar("التكلفة", cost, maximum, "#2563EB");
            AddBar("المصروفات", expenses, maximum, "#E11D48");
            AddBar(net < 0d ? "صافي الخسارة" : "صافي الربح", net, maximum, net < 0d ? "#E11D48" : "#F59E0B");
        }

        private void AddBar(string label, double value, double maximum, string color)
        {
            var ratio = Math.Max(0.005d, Math.Min(1d, Math.Abs(value) / maximum));
            var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            var bar = new Grid { Height = 10 };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d - ratio, GridUnitType.Star) });
            bar.Children.Add(new Border { Background = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(color), CornerRadius = new CornerRadius(4) });
            var name = new TextBlock { Text = label, FontSize = 11 };
            var amount = new TextBlock { Text = value.ToString("#,##0.##", CultureInfo.InvariantCulture), FontSize = 11, Margin = new Thickness(6, 0, 0, 0) };
            Grid.SetColumn(bar, 1); Grid.SetColumn(amount, 2);
            row.Children.Add(name); row.Children.Add(bar); row.Children.Add(amount);
            pnlComparisonBars.Children.Add(row);
        }

        public void SetAccessAllowed(bool allowed)
        {
            _accessAllowed = allowed;
            dpFrom.IsEnabled = allowed;
            dpTo.IsEnabled = allowed;
            gridRecords.IsEnabled = allowed;
            if (!allowed)
            {
                gridRecords.ItemsSource = null;
                pnlFinancials.Visibility = Visibility.Collapsed;
                SetMetrics("—", "—", "—", "—", "—", "—", "تم سحب صلاحية عرض الإحصائيات.");
            }
        }

        public void SetMetrics(string sales, string profit, string purchases, string expenses, string liquidity, string inventory, string summary)
        {
            txtSalesMetric.Text = sales ?? "—";
            txtProfitMetric.Text = profit ?? "—";
            txtPurchasesMetric.Text = purchases ?? "—";
            txtExpensesMetric.Text = expenses ?? "—";
            txtLiquidityMetric.Text = liquidity ?? "—";
            txtInventoryMetric.Text = inventory ?? "—";
            txtStatisticsSummary.Text = summary ?? String.Empty;
        }
    }
}
