using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
                    ? (_executedReturnsMode ? "لا توجد مرتجعات منفذة مطابقة للفترة أو البحث المحدد."
                        : _returnableInvoicesMode ? "لا توجد فواتير بيع أو شراء متبقية قابلة للإرجاع."
                        : "لا توجد فواتير مطابقة للفلاتر الحالية. ألغِ التصفية أو أنشئ فاتورة جديدة.")
                    : String.Empty;
                txtEmpty.Visibility = _invoiceRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            txtSummary.Text = "عدد الفواتير المعروضة: " + _invoiceRows.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
            if (txtCountBadge != null) txtCountBadge.Text = _invoiceRows.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
            // Assigning ItemsSource refreshes the DataGrid view; avoid duplicate refresh/layout passes. 
        }
        public Action<string> SectionSelected;
        public Action<string, string> DateRangeChanged;
        public Action<string> PaymentFilterSelected;
        public Action<string> StatusFilterSelected;
        private bool _isReady;
        private System.Collections.ObjectModel.ObservableCollection<CloudRow> _invoiceRows = new System.Collections.ObjectModel.ObservableCollection<CloudRow>();
        private bool _quotationMode;
        private bool _executedReturnsMode;
        private bool _returnableInvoicesMode;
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
        public void SetReturnDisplayMode(bool executedReturnsMode, bool returnableInvoicesMode)
        {
            _executedReturnsMode = executedReturnsMode;
            _returnableInvoicesMode = returnableInvoicesMode;
            var isReturns = executedReturnsMode;
            if (txtViewTitle != null) txtViewTitle.Text = isReturns ? "المرتجعات المنفذة" : returnableInvoicesMode ? "الفواتير القابلة للإرجاع" : _quotationMode ? "عروض الأسعار" : "الفواتير";
            if (txtFilterHint != null) txtFilterHint.Text = isReturns
                ? "يعرض هذا السجل عمليات المرتجع المرحلة فعلياً؛ انقر مرتين على العملية لعرض تفاصيل الأصناف والقيد المحاسبي."
                : returnableInvoicesMode ? "حدد فاتورة بيع أو شراء متبقية لتنفيذ مرتجع جزئي أو كامل؛ لا تُحذف الفاتورة الأصلية."
                : "استخدم مربع البحث العام للرقم أو العميل أو الصنف، أو اضغط تبويباً أعلاه للتصفية.";
            var standardVisibility = isReturns || _quotationMode ? Visibility.Collapsed : Visibility.Visible;
            cmbPaymentFilter.Visibility = isReturns || _quotationMode ? Visibility.Collapsed : Visibility.Visible;
            txtPaymentFilterLabel.Visibility = cmbPaymentFilter.Visibility;
            cmbStatusFilter.Visibility = isReturns || _quotationMode ? Visibility.Collapsed : Visibility.Visible;
            txtStatusFilterLabel.Visibility = cmbStatusFilter.Visibility;
            colPaymentMethod.Visibility = standardVisibility;
            colSubtotal.Visibility = standardVisibility;
            colDiscount.Visibility = standardVisibility;
            colTax.Visibility = standardVisibility;
            colPaid.Visibility = standardVisibility;
            colRemaining.Visibility = standardVisibility;
            colOriginalInvoice.Visibility = isReturns ? Visibility.Visible : Visibility.Collapsed;
            colReturnItems.Visibility = isReturns ? Visibility.Visible : Visibility.Collapsed;
            colItemCount.Visibility = Visibility.Visible;
            colReference.Header = isReturns ? "مرجع المرتجع" : "رقم الفاتورة";
            colTotal.Header = isReturns ? "قيمة المرتجع" : "الصافي";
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
            else if (_executedReturnsMode)
                txtSummary.Text = "عدد المرتجعات المنفذة: " + count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) +
                    " • إجمالي قيمة المرتجعات: " + total.ToString("N2", System.Globalization.CultureInfo.InvariantCulture);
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
        private void Tab_Click(object sender, RoutedEventArgs e)
        {
            var b = sender as Button;
            if (b == null || b.Tag == null) return;
            // العلامة الصفراء تنتقل فوراً إلى التبويب المختار قبل إعادة تحميل الصفوف.
            var tag = b.Tag.ToString();
            SetActiveTab(tag);
            if (SectionSelected != null) SectionSelected(tag);
        }

        /// <summary>
        /// يضع العلامة الذهبية على تبويب واحد فقط (النشط) ويعيد الباقي إلى مظهره المحايد.
        /// يُستدعى من النقر ومن التزامن مع الشريط العلوي كي لا تبقى العلامة على «الكل».
        /// </summary>
        public void SetActiveTab(string section)
        {
            var active = String.IsNullOrWhiteSpace(section) ? "invoices" : section.Trim();
            SetTabVisual(btnTabAll, active == "invoices" || active == "all");
            SetTabVisual(btnTabSales, active == "sales");
            SetTabVisual(btnTabWholesale, active == "wholesale");
            SetTabVisual(btnTabPurchases, active == "purchases");
            SetTabVisual(btnTabReturns, active == "returns");
            SetTabVisual(btnTabReturnable, active == "returnable");
            SetTabVisual(btnTabQuotations, active == "quotations");
        }

        private static void SetTabVisual(Button button, bool selected)
        {
            if (button == null) return;
            if (selected)
            {
                button.Background = new SolidColorBrush(ColorFromHex("#D9A420"));
                button.Foreground = new SolidColorBrush(ColorFromHex("#20170A"));
                button.BorderBrush = new SolidColorBrush(ColorFromHex("#A97A08"));
                button.FontWeight = FontWeights.Bold;
            }
            else
            {
                button.ClearValue(Button.BackgroundProperty);
                button.ClearValue(Button.ForegroundProperty);
                button.ClearValue(Button.BorderBrushProperty);
                button.FontWeight = FontWeights.SemiBold;
            }
        }
        public void ResetFocusModeUi()
        {
            _focusMode = false;
            if (btnFocusMode != null) btnFocusMode.Content = "ملء الشاشة";
        }
        private void FullScreen_Click(object sender, RoutedEventArgs e)
        {
            _focusMode = !_focusMode;
            var main = Window.GetWindow(this) as MainWindow;
            if (main != null) main.SetWorkspaceFocusMode(_focusMode);
            btnFocusMode.Content = _focusMode ? "استعادة الشريط" : "ملء الشاشة";
        }

        private static System.Windows.Media.Color ColorFromHex(string hex)
        {
            try { return (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex); }
            catch { return System.Windows.Media.Colors.Gray; }
        }

        public InvoicesView() { InitializeComponent(); gridRecords.ItemsSource = _invoiceRows; _isReady = true; }
    }
}
