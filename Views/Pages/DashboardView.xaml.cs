using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class DashboardView : UserControl
    {
        public event Action<string> NavigateRequested;
        public event Action<string> NewRequested;
        public event Action DailyClosingRequested;
        public DashboardView()
        {
            InitializeComponent();
            txtWelcomeDate.Text = DateTime.Today.ToString("dddd، dd MMMM yyyy", CultureInfo.GetCultureInfo("ar-YE"));
        }
        public void SetMainCash(string text)
        {
            txtMainCash.Text = text ?? String.Empty;
            txtMainCash.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        }

        public void SetMetrics(string accounts, string sales, string purchases, string products, string journal, string transactions, string closing)
        {
            txtAccountMetric.Text = accounts ?? String.Empty;
            txtSalesMetric.Text = sales ?? String.Empty;
            txtPurchasesMetric.Text = purchases ?? String.Empty;
            txtProductsMetric.Text = products ?? String.Empty;
            txtJournalMetric.Text = journal ?? String.Empty;
            txtTransactionsMetric.Text = transactions ?? String.Empty;
            txtDailyClosingMetric.Text = closing ?? String.Empty;
        }
        public void SetClosingAvailable(bool available, bool canManage)
        {
            btnCloseToday.IsEnabled = available && canManage;
            btnCloseToday.Content = available ? "إغلاق اليوم" : "تم إغلاق اليوم";
        }
        public void SetTodayProfit(string value, bool enabled, bool canView)
        {
            cardTodayProfit.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            txtTodayProfitMetric.Text = canView ? (value ?? "—") : "***";
            txtTodayProfitMetric.ToolTip = canView ? "صافي الربح المحسوب للتاريخ الحالي" : "لا تملك صلاحية عرض صافي الربح";
        }
        public void SetSectionPermissions(bool canViewJournal, bool canViewTransactions, bool canViewClosings)
        {
            btnOpenJournal.Visibility = canViewJournal ? Visibility.Visible : Visibility.Collapsed;
            btnNewJournalEntry.Visibility = canViewJournal ? Visibility.Visible : Visibility.Collapsed;
            btnQuickJournalNew.Visibility = canViewJournal ? Visibility.Visible : Visibility.Collapsed;
            btnOpenTransactions.Visibility = canViewTransactions ? Visibility.Visible : Visibility.Collapsed;
            btnDailyClosings.Visibility = canViewClosings ? Visibility.Visible : Visibility.Collapsed;
            btnDailyClosings.IsEnabled = canViewClosings;
        }
        private void Navigate_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button != null && button.Tag != null) NavigateRequested?.Invoke(button.Tag.ToString());
        }
        private void New_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button != null && button.Tag != null) NewRequested?.Invoke(button.Tag.ToString());
        }
        private void DailyCustomers_Click(object sender, RoutedEventArgs e)
        {
            var main = Window.GetWindow(this) as MainWindow;
            if (main != null) main.OpenDailyCustomers();
        }

        private void DailyClosing_Click(object sender, RoutedEventArgs e) { DailyClosingRequested?.Invoke(); }
    }
}
