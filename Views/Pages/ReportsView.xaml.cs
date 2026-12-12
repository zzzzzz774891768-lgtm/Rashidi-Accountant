using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Rashidi.Accountant.Windows.Models;

namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class ReportsView : UserControl, IWorkspaceRecordsPage
    {
        private readonly List<CloudRow> _allRows = new List<CloudRow>();
        private ICollectionView _rowsView;
        private bool _canGeneralReports = true;
        private bool _canCapitalReport = true;
        private bool _canCashboxReports = true;

        private static readonly Dictionary<string, string> ReportTitles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "capital_net_rep", "تقرير رأس المال والمركز المالي" },
            { "profit_loss", "تقرير الأرباح والخسائر" },
            { "sales_rep", "تقرير فواتير المبيعات" },
            { "purchases_rep", "تقرير فواتير المشتريات والتوريد" },
            { "customers", "تقرير المبالغ المستحقة لنا لدى العملاء" },
            { "suppliers", "تقرير حسابات ومستحقات الموردين" },
            { "warehouse_statement_rep", "تقرير جرد المخازن والأصناف" },
            { "products_perf", "تقرير حركة وأرباح الأصناف" },
            { "sales_by_product_rep", "تقرير المبيعات حسب الصنف" },
            { "purchases_by_product_rep", "تقرير المشتريات حسب الصنف" },
            { "low_stock", "تقرير نواقص المخزون والأصناف المنتهية" },
            { "cashboxes_banks_rep", "تقرير الصناديق والبنوك والمحافظ" },
            { "expenses_rep", "تقرير المصروفات التشغيلية واليومية" },
            { "daily_journal_rep", "تقرير دفتر اليومية العام" },
            { "cashflow_rep", "تقرير التدفق النقدي" },
            { "debt_aging", "تقرير أعمار المستحقات لنا وعلينا" },
            { "daily_summary_rep", "التقرير الشامل لحركة العمليات" },
            { "balance_sheet", "الميزانية العمومية / قائمة المركز المالي" }
        };

        public DataGrid RecordsGrid { get { return gridRecords; } }
        public Action<string> ReportSelected;
        public event EventHandler RunRequested;
        public event EventHandler ExportRequested;
        public string SelectedReportKey { get; private set; }
        public string CurrentSearchText { get { return (txtRowSearch == null ? String.Empty : txtRowSearch.Text ?? String.Empty).Trim(); } }
        public string SelectedReportTitle
        {
            get
            {
                string title;
                return ReportTitles.TryGetValue(SelectedReportKey ?? String.Empty, out title) ? title : "التقرير";
            }
        }
        public string FromDate { get { return (dpFrom.SelectedDate ?? new DateTime(2000, 1, 1)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); } }
        public string ToDate { get { return (dpTo.SelectedDate ?? new DateTime(2099, 12, 31)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); } }

        public void SetDateRange(string from, string to)
        {
            DateTime fromValue, toValue;
            if (DateTime.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out fromValue)) dpFrom.SelectedDate = fromValue;
            if (DateTime.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out toValue)) dpTo.SelectedDate = toValue;
            NormalizeDateRange();
        }

        public ReportsView()
        {
            InitializeComponent();
            dpFrom.SelectedDate = DateTime.Today;
            dpTo.SelectedDate = DateTime.Today;
            SelectedReportKey = "sales_rep";
            _rowsView = CollectionViewSource.GetDefaultView(_allRows);
            _rowsView.Filter = FilterRow;
            gridRecords.ItemsSource = _rowsView;
            UpdateRowsSummary();
        }

        public void ApplyReportPermissions(bool canGeneralReports, bool canCapitalReport, bool canCashboxReports)
        {
            _canGeneralReports = canGeneralReports;
            _canCapitalReport = canCapitalReport;
            _canCashboxReports = canCashboxReports;
            foreach (var button in ReportButtonsPanel.Children.OfType<Button>())
            {
                var key = Convert.ToString(button.Tag, CultureInfo.InvariantCulture);
                button.Visibility = IsReportAllowed(key) ? Visibility.Visible : Visibility.Collapsed;
            }
            if (!IsReportAllowed(SelectedReportKey))
            {
                var first = ReportButtonsPanel.Children.OfType<Button>().FirstOrDefault(x => x.Visibility == Visibility.Visible);
                SelectedReportKey = first == null ? String.Empty : Convert.ToString(first.Tag, CultureInfo.InvariantCulture);
            }
        }

        public bool IsReportAllowed(string key)
        {
            if (key == "capital_net_rep") return _canCapitalReport;
            if (key == "balance_sheet") return _canGeneralReports && _canCashboxReports && _canCapitalReport;
            if (key == "cashboxes_banks_rep" || key == "cashflow_rep" || key == "daily_summary_rep")
                return _canGeneralReports && _canCashboxReports;
            return _canGeneralReports;
        }

        public void SetReportResult(string title, string explanation, string[] labels, string[] values)
        {
            txtSelectedReport.Text = title ?? "التقرير";
            txtReportExplanation.Text = explanation ?? String.Empty;
            var l = labels ?? new string[0];
            var v = values ?? new string[0];
            var labelControls = new[] { txtMetricLabel1, txtMetricLabel2, txtMetricLabel3, txtMetricLabel4 };
            var valueControls = new[] { txtMetricValue1, txtMetricValue2, txtMetricValue3, txtMetricValue4 };
            for (var i = 0; i < labelControls.Length; i++)
            {
                labelControls[i].Text = i < l.Length ? l[i] : String.Empty;
                valueControls[i].Text = i < v.Length ? v[i] : "—";
                var stack = labelControls[i].Parent as DependencyObject;
                var border = stack == null ? null : VisualTreeHelperCompat.GetParent(stack);
                if (border != null) border.SetValue(UIElement.VisibilityProperty, i < l.Length ? Visibility.Visible : Visibility.Collapsed);
            }
        }

        public void SetRows(IEnumerable<CloudRow> rows)
        {
            _allRows.Clear();
            if (rows != null) _allRows.AddRange(rows.Where(x => x != null));
            _rowsView.Refresh();
            UpdateRowsSummary();
        }

        public IList<CloudRow> GetVisibleRows()
        {
            return _rowsView.Cast<CloudRow>().ToList();
        }

        private bool FilterRow(object item)
        {
            var row = item as CloudRow;
            var query = CurrentSearchText;
            if (row == null) return false;
            if (query.Length == 0) return true;
            return Contains(row.Id, query) || Contains(row.Reference, query) || Contains(row.Date, query) ||
                Contains(row.Name, query) || Contains(row.Type, query) || Contains(row.Quantity, query) ||
                Contains(row.Total, query) || Contains(row.Status, query) || Contains(row.PaymentMethod, query) ||
                Contains(row.ItemCount, query) || Contains(row.PaidAmount, query) || Contains(row.RemainingAmount, query) ||
                Contains(row.Subtotal, query) || Contains(row.Discount, query) || Contains(row.Tax, query) ||
                Contains(row.Phone, query) || Contains(row.Barcode, query) || Contains(row.InvoiceReference, query) || Contains(row.Time, query);
        }

        private static bool Contains(string value, string query)
        {
            return !String.IsNullOrEmpty(value) && value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void UpdateRowsSummary()
        {
            if (txtRowsSummary == null || txtReportFooter == null) return;
            var visible = GetVisibleRows();
            double total = 0d;
            foreach (var row in visible)
            {
                double amount;
                if (Double.TryParse(MoneyMathText(row.Total), NumberStyles.Any, CultureInfo.InvariantCulture, out amount)) total += amount;
            }
            txtRowsSummary.Text = visible.Count.ToString("N0", CultureInfo.InvariantCulture) + " سجل";
            txtReportFooter.Text = "السجلات المعروضة: " + visible.Count.ToString("N0", CultureInfo.InvariantCulture) +
                " • صافي مجموع عمود المبلغ: " + total.ToString("N2", CultureInfo.InvariantCulture);
        }

        private static string MoneyMathText(string value)
        {
            return (value ?? String.Empty).Replace(",", String.Empty).Trim();
        }

        private void Report_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null || button.Tag == null) return;
            var key = button.Tag.ToString();
            if (!IsReportAllowed(key)) return;
            SelectedReportKey = key;
            txtSelectedReport.Text = SelectedReportTitle;
            ReportSelected?.Invoke(SelectedReportKey);
        }

        private void Run_Click(object sender, RoutedEventArgs e)
        {
            NormalizeDateRange();
            RunRequested?.Invoke(this, EventArgs.Empty);
        }

        private void DateRange_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || dpFrom == null || dpTo == null) return;
            NormalizeDateRange();
            RunRequested?.Invoke(this, EventArgs.Empty);
        }

        private void NormalizeDateRange()
        {
            if (dpFrom.SelectedDate.HasValue && dpTo.SelectedDate.HasValue && dpFrom.SelectedDate.Value.Date > dpTo.SelectedDate.Value.Date)
            {
                var temp = dpFrom.SelectedDate;
                dpFrom.SelectedDate = dpTo.SelectedDate;
                dpTo.SelectedDate = temp;
            }
        }

        private void QuickDate_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null) return;
            var today = DateTime.Today;
            DateTime from = today;
            DateTime to = today;
            switch (Convert.ToString(button.Tag, CultureInfo.InvariantCulture))
            {
                case "yesterday": from = today.AddDays(-1); to = from; break;
                case "week": from = today.AddDays(-((int)today.DayOfWeek + 6) % 7); break;
                case "month": from = new DateTime(today.Year, today.Month, 1); break;
                case "last_month":
                    var firstDay = new DateTime(today.Year, today.Month, 1);
                    to = firstDay.AddDays(-1);
                    from = new DateTime(to.Year, to.Month, 1);
                    break;
                case "year": from = new DateTime(today.Year, 1, 1); break;
                case "all": from = new DateTime(2000, 1, 1); to = new DateTime(2099, 12, 31); break;
                default: from = today; to = today; break;
            }
            dpFrom.SelectedDate = from;
            dpTo.SelectedDate = to;
            RunRequested?.Invoke(this, EventArgs.Empty);
        }

        private void Search_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_rowsView == null) return;
            _rowsView.Refresh();
            UpdateRowsSummary();
        }

        private void Export_Click(object sender, RoutedEventArgs e)
        {
            ExportRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    internal static class VisualTreeHelperCompat
    {
        public static DependencyObject GetParent(DependencyObject child)
        {
            if (child == null) return null;
            return System.Windows.Media.VisualTreeHelper.GetParent(child);
        }
    }
}
