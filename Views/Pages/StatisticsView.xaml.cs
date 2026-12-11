using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class StatisticsView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public event EventHandler OpenReportsRequested;

        public StatisticsView() { InitializeComponent(); }
        private void OpenReports_Click(object sender, RoutedEventArgs e)
        {
            var handler = OpenReportsRequested;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        public void SetMetrics(string sales, string profit, string purchases, string expenses, string summary)
        {
            txtSalesMetric.Text = sales ?? "—"; txtProfitMetric.Text = profit ?? "—"; txtPurchasesMetric.Text = purchases ?? "—";
            txtExpensesMetric.Text = expenses ?? "—"; txtStatisticsSummary.Text = summary ?? "";
        }
    }
}
