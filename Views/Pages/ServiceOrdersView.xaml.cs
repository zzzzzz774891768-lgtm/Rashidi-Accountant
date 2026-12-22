using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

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
        private readonly DispatcherTimer _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        public event EventHandler PhoneProgrammingRequested;

        public ServiceOrdersView()
        {
            InitializeComponent();
            _searchDebounce.Tick += (s, e) => { _searchDebounce.Stop(); FilterRequested?.Invoke("search", txtSearch == null ? String.Empty : txtSearch.Text); };
            Unloaded += (s, e) => _searchDebounce.Stop();
        }

        public void SetSummary(int count, double total)
        {
            txtSummary.Text = "عدد الطلبات المعروضة: " + count + " • إجمالي مبالغها: " + total.ToString("N2", CultureInfo.InvariantCulture);
        }

        private void New_Click(object sender, RoutedEventArgs e) { NewRequested?.Invoke(this, EventArgs.Empty); }
        private void PhoneProgramming_Click(object sender, RoutedEventArgs e) { PhoneProgrammingRequested?.Invoke(this, EventArgs.Empty); }
        private void Edit_Click(object sender, RoutedEventArgs e) { EditRequested?.Invoke(this, EventArgs.Empty); }
        private void Delete_Click(object sender, RoutedEventArgs e) { DeleteRequested?.Invoke(this, EventArgs.Empty); }
        private void DailyInvoice_Click(object sender, RoutedEventArgs e) { DailyInvoiceRequested?.Invoke(this, EventArgs.Empty); }
        private void Status_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button != null) StatusRequested?.Invoke(Convert.ToString(button.Tag));
        }
        private void Filter_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button != null) FilterRequested?.Invoke(Convert.ToString(button.Tag), txtSearch.Text);
        }
        private void Search_TextChanged(object sender, TextChangedEventArgs e)
        {
            _searchDebounce.Stop();
            _searchDebounce.Start();
        }
    }
}
