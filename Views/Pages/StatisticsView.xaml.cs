using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class StatisticsView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }

        public StatisticsView() { InitializeComponent(); }
        public void SetMetrics(string sales, string profit, string purchases, string expenses, string summary)
        {
            txtSalesMetric.Text = sales ?? "—"; txtProfitMetric.Text = profit ?? "—"; txtPurchasesMetric.Text = purchases ?? "—";
            txtExpensesMetric.Text = expenses ?? "—"; txtStatisticsSummary.Text = summary ?? "";
        }
    }
}
