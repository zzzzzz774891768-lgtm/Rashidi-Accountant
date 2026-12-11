using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class ReportsView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public Action<string> ReportSelected;
        public event EventHandler RunRequested;
        public event EventHandler ExportRequested;
        public string SelectedReportKey { get; private set; }
        public string FromDate { get { return (dpFrom.SelectedDate ?? new DateTime(2000, 1, 1)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture); } }
        public string ToDate { get { return (dpTo.SelectedDate ?? new DateTime(2099, 12, 31)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture); } }
        public ReportsView()
        {
            InitializeComponent();
            dpFrom.SelectedDate = DateTime.Today;
            dpTo.SelectedDate = DateTime.Today;
            SelectedReportKey = "sales_rep";
        }
        public void SetReportResult(string title, string explanation, string[] labels, string[] values)
        {
            txtSelectedReport.Text = title ?? "التقرير";
            txtReportExplanation.Text = explanation ?? String.Empty;
            var l = labels ?? new string[0]; var v = values ?? new string[0];
            var labelControls = new[] { txtMetricLabel1, txtMetricLabel2, txtMetricLabel3, txtMetricLabel4 };
            var valueControls = new[] { txtMetricValue1, txtMetricValue2, txtMetricValue3, txtMetricValue4 };
            for (var i = 0; i < labelControls.Length; i++)
            {
                labelControls[i].Text = i < l.Length ? l[i] : "";
                valueControls[i].Text = i < v.Length ? v[i] : "—";
                labelControls[i].Parent.SetValue(UIElement.VisibilityProperty, i < l.Length ? Visibility.Visible : Visibility.Collapsed);
            }
        }
        private void Report_Click(object sender, RoutedEventArgs e)
        {
            var b = sender as Button; if (b == null || b.Tag == null) return;
            SelectedReportKey = b.Tag.ToString();
            txtSelectedReport.Text = b.Content == null ? "التقرير" : b.Content.ToString();
            ReportSelected?.Invoke(SelectedReportKey);
        }
        private void Run_Click(object sender, RoutedEventArgs e)
        {
            if (dpFrom.SelectedDate.HasValue && dpTo.SelectedDate.HasValue && dpFrom.SelectedDate.Value.Date > dpTo.SelectedDate.Value.Date)
            { var tmp = dpFrom.SelectedDate; dpFrom.SelectedDate = dpTo.SelectedDate; dpTo.SelectedDate = tmp; }
            RunRequested?.Invoke(this, EventArgs.Empty);
        }
        private void QuickDate_Click(object sender, RoutedEventArgs e)
        {
            var b = sender as Button; if (b == null) return;
            var today = DateTime.Today; DateTime from = today; DateTime to = today;
            switch (Convert.ToString(b.Tag))
            {
                case "week": from = today.AddDays(-((int)today.DayOfWeek + 6) % 7); break;
                case "month": from = new DateTime(today.Year, today.Month, 1); break;
                case "year": from = new DateTime(today.Year, 1, 1); break;
                case "all": from = new DateTime(2000, 1, 1); to = new DateTime(2099, 12, 31); break;
                default: from = today; to = today; break;
            }
            dpFrom.SelectedDate = from; dpTo.SelectedDate = to;
            RunRequested?.Invoke(this, EventArgs.Empty);
        }
        private void Export_Click(object sender, RoutedEventArgs e) { ExportRequested?.Invoke(this, EventArgs.Empty); }
    }
}
