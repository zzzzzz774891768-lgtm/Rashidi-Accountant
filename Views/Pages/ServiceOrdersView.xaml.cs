using System;
using System.Windows;
using System.Windows.Controls;
using Rashidi.Accountant.Windows.Models;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class ServiceOrdersView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public event EventHandler NewRequested;
        public event EventHandler EditRequested;
        public event EventHandler DeleteRequested;
        public event EventHandler DailyInvoiceRequested;
        public event Action<string> StatusRequested;
        public event Action<string, string> FilterRequested;
        public ServiceOrdersView() { InitializeComponent(); }
        public void SetSummary(int count, double total) { txtSummary.Text = "عدد الطلبات المعروضة: " + count + " • إجمالي مبالغها: " + total.ToString("N2", System.Globalization.CultureInfo.InvariantCulture); }
        private void New_Click(object sender, RoutedEventArgs e) { NewRequested?.Invoke(this, EventArgs.Empty); }
        private void Edit_Click(object sender, RoutedEventArgs e) { EditRequested?.Invoke(this, EventArgs.Empty); }
        private void Delete_Click(object sender, RoutedEventArgs e) { DeleteRequested?.Invoke(this, EventArgs.Empty); }
        private void DailyInvoice_Click(object sender, RoutedEventArgs e) { DailyInvoiceRequested?.Invoke(this, EventArgs.Empty); }
        private void Status_Click(object sender, RoutedEventArgs e) { var b = sender as Button; if (b != null) StatusRequested?.Invoke(Convert.ToString(b.Tag)); }
        private void Filter_Click(object sender, RoutedEventArgs e) { var b = sender as Button; if (b != null) FilterRequested?.Invoke(Convert.ToString(b.Tag), txtSearch.Text); }
        private void Search_TextChanged(object sender, TextChangedEventArgs e) { FilterRequested?.Invoke("search", txtSearch == null ? "" : txtSearch.Text); }
    }
}
