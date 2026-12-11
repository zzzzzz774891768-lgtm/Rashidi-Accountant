using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class DailyTransactionsView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public DailyTransactionsView() { InitializeComponent(); }
        public void SetTitle(string title) { if (txtTitle != null) txtTitle.Text = title ?? "المعاملات اليومية"; }
        public void SetSummary(string text) { if (txtSummary != null) txtSummary.Text = text ?? ""; }
    }
}
