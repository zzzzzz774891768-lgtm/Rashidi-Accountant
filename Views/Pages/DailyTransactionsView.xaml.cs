using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class DailyTransactionsView : UserControl, IWorkspaceRecordsPage
    {
        private bool _changingDates;
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public event Action<string, string> DateRangeChanged;
        public DailyTransactionsView() { InitializeComponent(); }
        public void SetTitle(string title) { if (txtTitle != null) txtTitle.Text = title ?? "المعاملات اليومية"; }
        public void SetSummary(string text) { if (txtSummary != null) txtSummary.Text = text ?? ""; }
        public void SetDateRange(string from, string to)
        {
            _changingDates = true;
            dpFrom.SelectedDate = ParseDate(from);
            dpTo.SelectedDate = ParseDate(to);
            _changingDates = false;
        }
        private static DateTime? ParseDate(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return null;
            DateTime parsed;
            if (DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)) return parsed.Date;
            return DateTime.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.None, out parsed) ? parsed.Date : (DateTime?)null;
        }
        private void DateRange_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_changingDates) return;
            var handler = DateRangeChanged;
            if (handler == null) return;
            var from = dpFrom.SelectedDate.HasValue ? dpFrom.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : String.Empty;
            var to = dpTo.SelectedDate.HasValue ? dpTo.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : String.Empty;
            handler(from, to);
        }
    }
}
