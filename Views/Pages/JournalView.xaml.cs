using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class JournalView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public Action<string> FilterSelected;
        public JournalView() { InitializeComponent(); }
        public void SetSummary(string text) { if (txtSummary != null) txtSummary.Text = text ?? String.Empty; }
        private void Filter_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button != null && button.Tag != null) FilterSelected?.Invoke(button.Tag.ToString());
        }
    }
}
