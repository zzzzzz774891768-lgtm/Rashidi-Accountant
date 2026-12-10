using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class ReportsView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public Action<string> ReportSelected;
        private void Report_Click(object sender, RoutedEventArgs e) { var b = sender as Button; if (b == null) return; txtSelectedReport.Text = b.Content == null ? "التقرير" : b.Content.ToString(); if (b.Tag != null) ReportSelected?.Invoke(b.Tag.ToString()); }

        public ReportsView() { InitializeComponent(); }
    }
}
