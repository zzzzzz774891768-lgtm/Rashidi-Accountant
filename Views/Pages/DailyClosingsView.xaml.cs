using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class DailyClosingsView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public DailyClosingsView() { InitializeComponent(); }
        public void SetSummary(string text) { if (txtSummary != null) txtSummary.Text = text ?? ""; }
    }
}
