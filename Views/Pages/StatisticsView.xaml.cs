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
        public void SetAccessAllowed(bool allowed)
        {
            _accessAllowed = allowed;
            dpFrom.IsEnabled = allowed;
            dpTo.IsEnabled = allowed;
            gridRecords.IsEnabled = allowed;
            if (!allowed)
            {
                gridRecords.ItemsSource = null;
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
