using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class StockAdjustmentView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public event EventHandler NewAdjustmentRequested;
        private void NewAdjustment_Click(object sender, RoutedEventArgs e) { NewAdjustmentRequested?.Invoke(this, EventArgs.Empty); }

        public event EventHandler EditAdjustmentRequested;
        private void EditAdjustment_Click(object sender, RoutedEventArgs e) { EditAdjustmentRequested?.Invoke(this, EventArgs.Empty); }

        public StockAdjustmentView() { InitializeComponent(); }
    }
}
