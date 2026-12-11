using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class JournalView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public Action<string> SectionSelected;
        public Action<string> FilterSelected;
        public JournalView() { InitializeComponent(); }
        public void SetMode(string section)
        {
            if (txtModeDescription == null) return;
            if (section == "dailyJournalEntries") txtModeDescription.Text = "دفتر التذكيرات والالتزامات: التسديد يحدّث حالة التذكير فقط ولا ينشئ حركة مالية.";
            else if (section == "dailyTransactions") txtModeDescription.Text = "سجل موحّد للمعاملات المالية الفعلية من الفواتير والسندات والمصروفات والقيود. العرض للقراءة فقط.";
            else if (section == "transactions") txtModeDescription.Text = "القيود المحاسبية ذات الطرف المدين والدائن. يمكن إنشاء وتعديل القيود اليدوية المسموح بها فقط.";
            else if (section == "dailyClosings") txtModeDescription.Text = "محاضر جرد الصندوق اليومية، الرصيد الدفتري والجرد الفعلي وفروق التسوية المرتبطة بحساب 3105.";
            SetTabState(btnTabJournal, section == "dailyJournalEntries");
            SetTabState(btnTabDailyTransactions, section == "dailyTransactions");
            SetTabState(btnTabAccounting, section == "transactions");
            SetTabState(btnTabClosings, section == "dailyClosings");
            var showJournalFilters = section == "dailyJournalEntries";
            btnStatusAll.Visibility = showJournalFilters ? Visibility.Visible : Visibility.Collapsed;
            btnStatusUnpaid.Visibility = showJournalFilters ? Visibility.Visible : Visibility.Collapsed;
            btnStatusPartial.Visibility = showJournalFilters ? Visibility.Visible : Visibility.Collapsed;
            btnStatusPaid.Visibility = showJournalFilters ? Visibility.Visible : Visibility.Collapsed;
        }
        private static void SetTabState(Button button, bool active)
        {
            if (button == null) return;
            button.Background = active ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(251, 191, 36)) : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(226, 232, 240));
            button.FontWeight = active ? FontWeights.Bold : FontWeights.SemiBold;
        }
        public void SetSummary(string text) { if (txtSummary != null) txtSummary.Text = text ?? String.Empty; }
        private void Tab_Click(object sender, RoutedEventArgs e) { var b = sender as Button; if (b != null && b.Tag != null) SectionSelected?.Invoke(b.Tag.ToString()); }
        private void Filter_Click(object sender, RoutedEventArgs e) { var b = sender as Button; if (b != null && b.Tag != null) FilterSelected?.Invoke(b.Tag.ToString()); }
    }
}
