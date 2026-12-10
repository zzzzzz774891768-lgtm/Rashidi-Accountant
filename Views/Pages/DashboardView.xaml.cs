using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class DashboardView : UserControl
    {
        public event Action<string> NavigateRequested;
        public event Action<string> NewRequested;
        public DashboardView() { InitializeComponent(); }
        public void SetMetrics(string accounts, string sales, string purchases, string products, string journal)
        {
            txtAccountMetric.Text = accounts ?? ""; txtSalesMetric.Text = sales ?? ""; txtPurchasesMetric.Text = purchases ?? "";
            txtProductsMetric.Text = products ?? ""; txtJournalMetric.Text = journal ?? "";
        }
        private void Navigate_Click(object sender, RoutedEventArgs e) { var b = sender as Button; if (b != null && b.Tag != null) NavigateRequested?.Invoke(b.Tag.ToString()); }
        private void New_Click(object sender, RoutedEventArgs e) { var b = sender as Button; if (b != null && b.Tag != null) NewRequested?.Invoke(b.Tag.ToString()); }
    }
}
