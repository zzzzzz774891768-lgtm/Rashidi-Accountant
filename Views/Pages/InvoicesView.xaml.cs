using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Rashidi.Accountant.Windows.Models;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class InvoicesView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public void SetRows(IEnumerable<CloudRow> rows)
        {
            var snapshot = (rows ?? Enumerable.Empty<CloudRow>()).Where(row => row != null).ToList();
            // Replace the collection in one assignment. Some WPF DataGrid builds retained a
            // stale view after a page navigation/rebind, leaving the count updated but rows blank.
            _invoiceRows = new System.Collections.ObjectModel.ObservableCollection<CloudRow>(snapshot);
            gridRecords.ItemsSource = null;
            gridRecords.ItemsSource = _invoiceRows;
            gridRecords.IsEnabled = true;
            gridRecords.Visibility = _invoiceRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (txtEmpty != null)
            {
                txtEmpty.Text = _invoiceRows.Count == 0
                    ? "لا توجد فواتير مطابقة للفلاتر الحالية. ألغِ التصفية أو أنشئ فاتورة جديدة."
                    : String.Empty;
                txtEmpty.Visibility = _invoiceRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            txtSummary.Text = "عدد الفواتير المعروضة: " + _invoiceRows.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
            if (txtCountBadge != null) txtCountBadge.Text = _invoiceRows.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
            gridRecords.Items.Refresh();
            gridRecords.UpdateLayout();
            if (_invoiceRows.Count > 0)
            {
                // Force a refresh after the containing page has completed its current layout pass.
                gridRecords.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!gridRecords.IsLoaded) return;
                    gridRecords.Visibility = Visibility.Visible;
                    gridRecords.Items.Refresh();
                    gridRecords.UpdateLayout();
                }), System.Windows.Threading.DispatcherPriority.Loaded);
            }
        }
        public Action<string> SectionSelected;
        public Action<string, string> DateRangeChanged;
        public Action<string> PaymentFilterSelected;
        public Action<string> StatusFilterSelected;
        private bool _isReady;
        private System.Collections.ObjectModel.ObservableCollection<CloudRow> _invoiceRows = new System.Collections.ObjectModel.ObservableCollection<CloudRow>();
        private bool _quotationMode;
        private bool _focusMode;
        public string FromDate { get { return dpFrom.SelectedDate.HasValue ? dpFrom.SelectedDate.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : String.Empty; } }
        public string ToDate { get { return dpTo.SelectedDate.HasValue ? dpTo.SelectedDate.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : String.Empty; } }
        public string PaymentFilter { get { var item = cmbPaymentFilter.SelectedItem as ComboBoxItem; return item == null || item.Tag == null ? "all" : item.Tag.ToString(); } }
        public void SetQuotationMode(bool quotationMode)
        {
            _quotationMode = quotationMode;
            var visibility = quotationMode ? Visibility.Collapsed : Visibility.Visible;
            cmbPaymentFilter.Visibility = visibility;
            txtPaymentFilterLabel.Visibility = visibility;
            cmbStatusFilter.Visibility = visibility;
            txtStatusFilterLabel.Visibility = visibility;
            colPaymentMethod.Visibility = visibility;
            colSubtotal.Visibility = visibility;
            colDiscount.Visibility = visibility;
            colTax.Visibility = visibility;
            colPaid.Visibility = visibility;
            colRemaining.Visibility = visibility;
        }
        public void SetPaymentFilter(string filter)
        {
            var tag = String.IsNullOrWhiteSpace(filter) ? "all" : filter;
            foreach (var item in cmbPaymentFilter.Items)
            {
                var pick = item as ComboBoxItem;
                if (pick != null && String.Equals(pick.Tag == null ? "all" : pick.Tag.ToString(), tag, StringComparison.OrdinalIgnoreCase)) { cmbPaymentFilter.SelectedItem = pick; return; }
            }
        }
        public void SetStatusFilter(string filter)
        {
            var tag = String.IsNullOrWhiteSpace(filter) ? "all" : filter;
            foreach (var item in cmbStatusFilter.Items)
            {
                var pick = item as ComboBoxItem;
                if (pick != null && String.Equals(pick.Tag == null ? "all" : pick.Tag.ToString(), tag, StringComparison.OrdinalIgnoreCase)) { cmbStatusFilter.SelectedItem = pick; return; }
            }
        }
        public void SetSummary(int count, double total, double paid, double remaining)
        {
            if (txtSummary == null) return;
            if (_quotationMode)
                txtSummary.Text = "عدد عروض الأسعار: " + count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) +
                    " • إجمالي قيمتها: " + total.ToString("N2", System.Globalization.CultureInfo.InvariantCulture) + " • لا تؤثر مالياً قبل التحويل";
            else
                txtSummary.Text = "عدد الفواتير: " + count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) +
                    " • الإجمالي: " + total.ToString("N2", System.Globalization.CultureInfo.InvariantCulture) +
                    " • المدفوع: " + paid.ToString("N2", System.Globalization.CultureInfo.InvariantCulture) +
                    " • المتبقي: " + remaining.ToString("N2", System.Globalization.CultureInfo.InvariantCulture);
        }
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
        private void PaymentFilter_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_isReady) PaymentFilterSelected?.Invoke(PaymentFilter);
        }
        private void StatusFilter_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_isReady)
            {
                var item = cmbStatusFilter.SelectedItem as ComboBoxItem;
                StatusFilterSelected?.Invoke(item == null || item.Tag == null ? "all" : item.Tag.ToString());
            }
        }
        private void Tab_Click(object sender, RoutedEventArgs e) { var b = sender as Button; if (b != null && b.Tag != null) SectionSelected?.Invoke(b.Tag.ToString()); }
        public void ResetFocusModeUi()
        {
            _focusMode = false;
            if (btnFocusMode != null) btnFocusMode.Content = "⛶ ملء الشاشة";
        }
        private void FullScreen_Click(object sender, RoutedEventArgs e)
        {
            _focusMode = !_focusMode;
            var main = Window.GetWindow(this) as MainWindow;
            if (main != null) main.SetWorkspaceFocusMode(_focusMode);
            btnFocusMode.Content = _focusMode ? "استعادة الشريط" : "⛶ ملء الشاشة";
        }

        public InvoicesView() { InitializeComponent(); gridRecords.ItemsSource = _invoiceRows; _isReady = true; }
    }
}
