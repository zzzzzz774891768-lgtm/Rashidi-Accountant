using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class InvoicesView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public Action<string> SectionSelected;
        public Action<string, string> DateRangeChanged;
        private bool _isReady;
        public string FromDate { get { return dpFrom.SelectedDate.HasValue ? dpFrom.SelectedDate.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : String.Empty; } }
        public string ToDate { get { return dpTo.SelectedDate.HasValue ? dpTo.SelectedDate.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : String.Empty; } }
        public void SetDateRange(string from, string to)
        {
            DateTime parsed;
            _isReady = false;
            dpFrom.SelectedDate = DateTime.TryParseExact(from, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out parsed) ? (DateTime?)parsed : null;
            dpTo.SelectedDate = DateTime.TryParseExact(to, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out parsed) ? (DateTime?)parsed : null;
            _isReady = true;
        }
        private void DateFilter_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_isReady) return;
            var from = dpFrom.SelectedDate;
            var to = dpTo.SelectedDate;
            if (from.HasValue && to.HasValue && from.Value.Date > to.Value.Date)
            {
                var swap = from; from = to; to = swap;
                _isReady = false; dpFrom.SelectedDate = from; dpTo.SelectedDate = to; _isReady = true;
            }
            DateRangeChanged?.Invoke(FromDate, ToDate);
        }
        private void Tab_Click(object sender, RoutedEventArgs e) { var b = sender as Button; if (b != null && b.Tag != null) SectionSelected?.Invoke(b.Tag.ToString()); }

        public InvoicesView() { InitializeComponent(); _isReady = true; }
    }
}
