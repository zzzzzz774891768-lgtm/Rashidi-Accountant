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
        private void DateRange_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_settingDates) return;
            var handler = DateRangeChanged;
            if (handler != null) handler(FromDate, ToDate);
        }
        private void QuickDate_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var tag = button == null || button.Tag == null ? "today" : button.Tag.ToString();
            var today = DateTime.Today;
            DateTime from = today;
            if (tag == "week")
            {
                var offset = ((int)today.DayOfWeek + 6) % 7;
                from = today.AddDays(-offset);
            }
            else if (tag == "month") from = new DateTime(today.Year, today.Month, 1);
            SetDateRange(from, today);
            var handler = DateRangeChanged;
            if (handler != null) handler(FromDate, ToDate);
        }
        private void OpenReports_Click(object sender, RoutedEventArgs e)
        {
            var handler = OpenReportsRequested;
            if (handler != null) handler(this, EventArgs.Empty);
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
