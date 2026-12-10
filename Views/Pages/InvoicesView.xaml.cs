using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class InvoicesView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public Action<string> SectionSelected;
        private void Tab_Click(object sender, RoutedEventArgs e) { var b = sender as Button; if (b != null && b.Tag != null) SectionSelected?.Invoke(b.Tag.ToString()); }

        public InvoicesView() { InitializeComponent(); }
    }
}
