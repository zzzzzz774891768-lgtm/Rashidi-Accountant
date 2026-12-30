using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Rashidi.Accountant.Windows.Models;

namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class ReportsView : UserControl, IWorkspaceRecordsPage
    {
        private readonly List<CloudRow> _allRows = new List<CloudRow>();
        private ICollectionView _rowsView;
        private bool _canGeneralReports;
        private bool _canCapitalReport;
        private bool _canCashboxReports;
        private bool _canProfitReports;
        private bool _suppressDateChanged;
        private readonly DispatcherTimer _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };

        private static readonly Dictionary<string, string> ReportTitles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "capital_net_rep", "تقرير رأس المال والمركز المالي" },
            { "profit_loss", "تقرير الأرباح والخسائر" },
            { "sales_rep", "تقرير فواتير المبيعات" },
            { "purchases_rep", "تقرير فواتير المشتريات والتوريد" },
            { "customers", "تقرير ديون وأرصدة العملاء" },
            { "suppliers", "تقرير حسابات ومستحقات الموردين" },
            { "warehouse_statement_rep", "تقرير جرد المخازن والأصناف" },
            { "products_perf", "تقرير حركة وأرباح الأصناف" },
            { "stock_movement_rep", "تقرير حركة الصنف" },
            { "sales_by_product_rep", "تقرير المبيعات حسب الصنف" },
            { "purchases_by_product_rep", "تقرير المشتريات حسب الصنف" },
            { "low_stock", "تقرير نواقص المخزون والأصناف المنتهية" },
            { "cashboxes_banks_rep", "تقرير الصناديق والبنوك والمحافظ" },
            { "expenses_rep", "تقرير المصروفات التشغيلية" },
            { "daily_journal_rep", "تقرير دفتر اليومية والتسديدات" },
            { "cashflow_rep", "تقرير التدفق النقدي (الداخل والخارج)" },
            { "debt_aging", "تقرير الديون المتأخرة على العملاء" },
            { "daily_summary_rep", "التقرير الشامل لحركة العمليات" },
            { "balance_sheet", "ميزان المراجعة الشامل للحسابات" }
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
            _suppressDateChanged = true;
            try
            {
                if (DateTime.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out fromValue)) dpFrom.SelectedDate = fromValue;
                if (DateTime.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out toValue)) dpTo.SelectedDate = toValue;
                NormalizeDateRange();
            }
            finally { _suppressDateChanged = false; }
        }

        public ReportsView()
        {
            InitializeComponent();
            dpFrom.SelectedDate = new DateTime(2000, 1, 1);
            dpTo.SelectedDate = new DateTime(2099, 12, 31);
            SelectedReportKey = "sales_rep";
            _rowsView = CollectionViewSource.GetDefaultView(_allRows);
            _rowsView.Filter = FilterRow;
            gridRecords.ItemsSource = _rowsView;
            UpdateRowsSummary();
            _searchDebounce.Tick += (s, e) => { _searchDebounce.Stop(); if (_rowsView != null) { _rowsView.Refresh(); UpdateRowsSummary(); } };
            Unloaded += (s, e) => _searchDebounce.Stop();
        }

        public void ApplyReportPermissions(bool canGeneralReports, bool canCapitalReport, bool canCashboxReports, bool canProfitReports)
        {
            _canGeneralReports = canGeneralReports;
            _canCapitalReport = canCapitalReport;
            _canCashboxReports = canCashboxReports;
            _canProfitReports = canProfitReports;
            foreach (var button in ReportButtonsPanel.Children.OfType<Button>())
            {
                var key = Convert.ToString(button.Tag, CultureInfo.InvariantCulture);
                button.Visibility = IsReportAllowed(key) ? Visibility.Visible : Visibility.Collapsed;
            }
            if (!IsReportAllowed(SelectedReportKey))
            {
                var first = ReportButtonsPanel.Children.OfType<Button>().FirstOrDefault(x => x.Visibility == Visibility.Visible);
                SelectedReportKey = first == null ? String.Empty : Convert.ToString(first.Tag, CultureInfo.InvariantCulture);
                ClearRows();
                SetReportResult(first == null ? "التقارير محمية" : SelectedReportTitle,
                    first == null ? "لا تملك صلاحية عرض هذا التقرير." : "اضغط تحديث لتحميل التقرير المسموح به.",
                    new string[0], new string[0]);
                if (_rowsView != null) _rowsView.Refresh();
                UpdateRowsSummary();
            }
        }

        public string MovementProductId { get { return cmbMovementProduct.SelectedValue as string ?? String.Empty; } }

        public void ShowMovementPicker(bool visible) { cmbMovementProduct.Visibility = visible ? Visibility.Visible : Visibility.Collapsed; }

        public void SetMovementProducts(System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string, string>> products)
        {
            var selected = MovementProductId;
            var items = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>> {
                new System.Collections.Generic.KeyValuePair<string, string>("", "جميع الأصناف") };
            items.AddRange(products);
            cmbMovementProduct.ItemsSource = items;
            cmbMovementProduct.SelectedValue = selected;
        }

        public bool IsReportAllowed(string key)
        {
            if (String.IsNullOrWhiteSpace(key)) return false;
            if (key == "capital_net_rep") return _canCapitalReport;
            if (key == "balance_sheet") return _canGeneralReports && _canCashboxReports && _canCapitalReport;
            if (key == "cashboxes_banks_rep" || key == "cashflow_rep" || key == "daily_summary_rep")
                return _canGeneralReports && _canCashboxReports;
            if (key == "profit_loss" || key == "products_perf") return _canProfitReports;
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
            UpdateRowsSummary();
        }

        public void SetRows(IEnumerable<CloudRow> rows)
        {
            _allRows.Clear();
            if (rows != null) _allRows.AddRange(rows.Where(x => x != null));
            for (var i = 0; i < _allRows.Count; i++) if (String.IsNullOrWhiteSpace(_allRows[i].RowNumber)) _allRows[i].RowNumber = (i + 1).ToString(CultureInfo.InvariantCulture);
            ConfigureColumnsForSelectedReport();
            _rowsView.Refresh();
            UpdateRowsSummary();
        }

        private void ConfigureColumnsForSelectedReport()
        {
            if (gridRecords == null) return;
            var columns = new List<Tuple<string, string, double>>();
            Action<string, string, double> add = (header, property, width) => columns.Add(Tuple.Create(header, property, width));
            switch (SelectedReportKey ?? String.Empty)
            {
                case "capital_net_rep":
                    add("م", "RowNumber", 0.55); add("البيان", "Name", 2.8); add("لنا (أصول)", "Subtotal", 1.35); add("علينا (التزامات)", "PaidAmount", 1.45); break;
                case "profit_loss":
                    add("بند قائمة الدخل", "Name", 3.0); add("التصنيف", "Type", 1.5); add("المبلغ", "Total", 1.45); break;
                case "sales_rep": case "purchases_rep":
                    add("م", "RowNumber", 0.55); add("رقم الفاتورة", "Reference", 1.1); add("التاريخ", "Date", 1.0); add(SelectedReportKey == "sales_rep" ? "العميل" : "المورد", "Name", 1.7); add("الدفع", "PaymentMethod", 0.9); add("الإجمالي", "GrossAmount", 1.15); add("المرتجع", "ReturnedAmount", 1.0); add("الصافي", "Total", 1.0); add("المدفوع", "PaidAmount", 1.0); add("المتبقي آجل", "RemainingAmount", 1.0); break;
                case "customers": case "suppliers":
                    add("م", "RowNumber", 0.55); add("الاسم", "Name", 2.0); add("الهاتف", "Phone", 1.2); add("إجمالي الفواتير", "GrossAmount", 1.2); add("المسدد", "PaidAmount", 1.1); add("الرصيد الصافي", "Total", 1.2); break;
                case "stock_movement_rep":
                    add("الصنف", "Name", 2.2); add("الافتتاحي", "MinStock", 1.0); add("الوارد", "NetQuantity", 1.0); add("المنصرف", "ReturnedQuantity", 1.0); add("الرصيد", "Quantity", 1.0); break;
                case "warehouse_statement_rep":
                    add("م", "RowNumber", 0.5); add("الكود", "Code", 0.9); add("الصنف", "Name", 2.0); add("الكمية", "Quantity", 1.0); add("التكلفة", "Cost", 1.0); add("قيمة الشراء", "Subtotal", 1.2); add("قيمة البيع", "PaidAmount", 1.2); break;
                case "products_perf":
                    add("م", "RowNumber", 0.5); add("الصنف", "Name", 2.0); add("الكمية المباعة", "NetQuantity", 1.0); add("قيمة المبيعات", "Subtotal", 1.15); add("صافي الربح", "Total", 1.0); add("قيمة المخزون", "InventoryValue", 1.15); break;
                case "sales_by_product_rep": case "purchases_by_product_rep":
                    add("م", "RowNumber", 0.5); add("الصنف", "Name", 2.0); add("الوحدة", "UnitName", 0.8); add("الكمية الصافية", "NetQuantity", 1.0); add(SelectedReportKey == "sales_by_product_rep" ? "قيمة المبيعات" : "قيمة المشتريات", "Subtotal", 1.15); add("المرتجع", "ReturnedQuantity", 0.9); add("قيمة المرتجع", "ReturnedAmount", 1.15); break;
                case "low_stock":
                    add("م", "RowNumber", 0.5); add("الصنف", "Name", 2.0); add("الحالي", "Quantity", 1.0); add("الحد الأدنى", "MinStock", 1.0); add("سعر الشراء", "Cost", 1.0); add("تكلفة التوريد المقترحة", "RemainingAmount", 1.35); add("الحالة", "Status", 0.9); break;
                case "cashboxes_banks_rep":
                    add("م", "RowNumber", 0.5); add("الحساب", "Name", 2.0); add("النوع", "Type", 0.9); add("إجمالي الوارد", "PaidAmount", 1.2); add("إجمالي الصادر", "RemainingAmount", 1.2); add("الرصيد الحالي", "Total", 1.2); break;
                case "expenses_rep":
                    add("م", "RowNumber", 0.5); add("حساب المصروف", "Name", 2.2); add("النوع", "Type", 1.3); add("عدد الحركات", "ItemCount", 1.0); add("الإجمالي", "Total", 1.25); break;
                case "daily_journal_rep":
                    add("م", "RowNumber", 0.5); add("التاريخ", "Date", 1.0); add("الاسم", "Name", 1.8); add("التفاصيل", "Details", 2.6); add("الحالة", "Status", 1.0); add("المبلغ", "Total", 1.1); break;
                case "cashflow_rep":
                    add("م", "RowNumber", 0.5); add("التاريخ", "Date", 1.0); add("البيان", "Name", 2.6); add("الاتجاه", "Type", 1.2); add("المبلغ", "Total", 1.2); break;
                case "debt_aging":
                    add("م", "RowNumber", 0.5); add("العميل", "Name", 1.8); add("الهاتف", "Phone", 1.0); add("أقدم فاتورة", "Date", 1.0); add("فئة التأخر", "PaymentMethod", 1.15); add("المتبقي عليه", "Total", 1.2); break;
                case "daily_summary_rep":
                    add("م", "RowNumber", 0.5); add("التاريخ", "Date", 1.0); add("النوع", "Type", 1.2); add("البيان والتفاصيل", "Name", 2.7); add("المبلغ", "Total", 1.2); break;
                case "balance_sheet":
                    add("م", "RowNumber", 0.5); add("الكود", "Reference", 0.9); add("اسم الحساب", "Name", 2.0); add("إجمالي عليه", "DebitTotal", 1.2); add("إجمالي له", "CreditTotal", 1.2); add("الرصيد الصافي", "Total", 1.45); break;
                default:
                    add("المرجع", "Reference", 1.0); add("التاريخ", "Date", 1.0); add("الاسم / البيان", "Name", 2.0); add("النوع", "Type", 1.0); add("المبلغ", "Total", 1.0); break;
            }

            gridRecords.Columns.Clear();
            foreach (var item in columns)
            {
                gridRecords.Columns.Add(new DataGridTextColumn
                {
                    Header = item.Item1,
                    Binding = new Binding(item.Item2) { Mode = BindingMode.OneWay, TargetNullValue = "—" },
                    Width = new DataGridLength(item.Item3, DataGridLengthUnitType.Star),
                    MinWidth = 64,
                    CanUserSort = SelectedReportKey != "sales_rep" && SelectedReportKey != "purchases_rep",
                    SortMemberPath = item.Item2
                });
            }
        }

        public IList<CloudRow> GetVisibleRows()
        {
            return _rowsView == null ? new List<CloudRow>() : _rowsView.Cast<CloudRow>().ToList();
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
                Contains(row.DebitTotal, query) || Contains(row.CreditTotal, query) || Contains(row.Phone, query) || Contains(row.Barcode, query) || Contains(row.InvoiceReference, query) || Contains(row.Time, query) || Contains(row.Details, query) || Contains(row.MinStock, query) || Contains(row.InventoryValue, query);
        }

        private static bool Contains(string value, string query)
        {
            return !String.IsNullOrEmpty(value) && value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void UpdateRowsSummary()
        {
            if (txtRowsSummary == null || txtReportFooter == null) return;
            var visible = GetVisibleRows();
            if (SelectedReportKey == "balance_sheet")
            {
                var bsRows = visible.Where(x => x.Type != "summary" && x.Id != "report-total").ToList();
                var debit = bsRows.Sum(x => ParseNumber(x.DebitTotal));
                var credit = bsRows.Sum(x => ParseNumber(x.CreditTotal));
                txtRowsSummary.Text = bsRows.Count.ToString("N0", CultureInfo.InvariantCulture) + " حساب";
                txtReportFooter.Text = "إجمالي الجانب الأول: " + debit.ToString("N2", CultureInfo.InvariantCulture) +
                    " • إجمالي الجانب المقابل: " + credit.ToString("N2", CultureInfo.InvariantCulture) +
                    " • الفرق: " + Math.Abs(debit - credit).ToString("N2", CultureInfo.InvariantCulture);
                return;
            }
            var dataRows = visible.Where(x => x.Type != "summary" && x.Id != "report-total").ToList();
            var key = SelectedReportKey;
            var useSubtotal = key == "sales_by_product_rep" || key == "purchases_by_product_rep";
            double total = 0d;
            foreach (var row in dataRows)
            {
                total += ParseNumber(useSubtotal ? row.Subtotal : row.Total);
            }
            txtRowsSummary.Text = dataRows.Count.ToString("N0", CultureInfo.InvariantCulture) + " سجل";
            txtReportFooter.Text = (key == "low_stock" || key == "warehouse_statement_rep" || key == "capital_net_rep" || key == "profit_loss")
                ? "السجلات المعروضة: " + dataRows.Count.ToString("N0", CultureInfo.InvariantCulture)
                : "السجلات المعروضة: " + dataRows.Count.ToString("N0", CultureInfo.InvariantCulture) +
                    " • صافي مجموع عمود المبلغ: " + total.ToString("N2", CultureInfo.InvariantCulture);
        }

        private static string MoneyMathText(string value)
        {
            var text = (value ?? String.Empty)
                .Replace("\u200E", String.Empty).Replace("\u200F", String.Empty).Replace("\u061C", String.Empty)
                .Replace("\u202A", String.Empty).Replace("\u202B", String.Empty).Replace("\u202C", String.Empty)
                .Replace("\u2212", "-").Trim();
            var open = text.IndexOf('(');
            var close = open >= 0 ? text.IndexOf(')', open + 1) : -1;
            if (open >= 0 && close > open)
                text = "-" + text.Substring(open + 1, close - open - 1).Trim();
            var match = System.Text.RegularExpressions.Regex.Match(
                text.Replace('\u066B', '.').Replace(",", String.Empty).Replace("\u066C", String.Empty),
                @"-?\s*[\d\u0660-\u0669\u06F0-\u06F9]+(?:\.[\d\u0660-\u0669\u06F0-\u06F9]+)?");
            if (!match.Success) return String.Empty;
            var builder = new System.Text.StringBuilder(match.Value.Length);
            foreach (var ch in match.Value)
            {
                if (ch >= '\u0660' && ch <= '\u0669') builder.Append((char)('0' + ch - '\u0660'));
                else if (ch >= '\u06F0' && ch <= '\u06F9') builder.Append((char)('0' + ch - '\u06F0'));
                else if (!Char.IsWhiteSpace(ch)) builder.Append(ch);
            }
            return builder.ToString();
        }

        private static double ParseNumber(string value)
        {
            double number;
            return Double.TryParse(MoneyMathText(value), NumberStyles.Any, CultureInfo.InvariantCulture, out number) &&
                !Double.IsNaN(number) && !Double.IsInfinity(number) ? number : 0d;
        }

        // على الشاشات القصيرة نخفي العناصر الثانوية حتى يأخذ جدول المعاينة المساحة ويبقى قابلاً للتمرير.
        private void ReportLayout_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            var secondary = e.NewSize.Height < 720d ? Visibility.Collapsed : Visibility.Visible;
            panelReportIntro.Visibility = secondary;
            panelReportMetrics.Visibility = secondary;
            txtReportExplanation.Visibility = secondary;
            panelReportFooter.Visibility = secondary;
        }

        private void Report_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null || button.Tag == null) return;
            var key = button.Tag.ToString();
            if (!IsReportAllowed(key)) return;
            SelectedReportKey = key;
            txtSelectedReport.Text = SelectedReportTitle;
            ConfigureColumnsForSelectedReport();
            UpdateRowsSummary();
            ReportSelected?.Invoke(SelectedReportKey);
        }

        private void Run_Click(object sender, RoutedEventArgs e)
        {
            if (!IsReportAllowed(SelectedReportKey)) { ClearRows(); return; }
            _suppressDateChanged = true;
            try { NormalizeDateRange(); }
            finally { _suppressDateChanged = false; }
            RunRequested?.Invoke(this, EventArgs.Empty);
        }

        private void DateRange_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!IsReportAllowed(SelectedReportKey)) { ClearRows(); return; }
            if (_suppressDateChanged || !IsLoaded || dpFrom == null || dpTo == null) return;
            _suppressDateChanged = true;
            try { NormalizeDateRange(); }
            finally { _suppressDateChanged = false; }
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
            if (!IsReportAllowed(SelectedReportKey)) { ClearRows(); return; }
            var button = sender as Button;
            if (button == null) return;
            var today = DateTime.Today;
            DateTime from = today;
            DateTime to = today;
            switch (Convert.ToString(button.Tag, CultureInfo.InvariantCulture))
            {
                case "yesterday": from = today.AddDays(-1); to = from; break;
                case "week": from = today.AddDays(-6); break;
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
            _suppressDateChanged = true;
            try { dpFrom.SelectedDate = from; dpTo.SelectedDate = to; }
            finally { _suppressDateChanged = false; }
            RunRequested?.Invoke(this, EventArgs.Empty);
        }

        private void Search_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_rowsView == null) return;
            _searchDebounce.Stop();
            _searchDebounce.Start();
        }

        private void Export_Click(object sender, RoutedEventArgs e)
        {
            if (!IsReportAllowed(SelectedReportKey)) { ClearRows(); return; }
            ExportRequested?.Invoke(this, EventArgs.Empty);
        }

        private void ClearRows()
        {
            _allRows.Clear();
            if (_rowsView != null) _rowsView.Refresh();
            if (txtMetricValue1 != null) txtMetricValue1.Text = "—";
            if (txtMetricValue2 != null) txtMetricValue2.Text = "—";
            if (txtMetricValue3 != null) txtMetricValue3.Text = "—";
            if (txtMetricValue4 != null) txtMetricValue4.Text = "—";
            if (txtReportExplanation != null) txtReportExplanation.Text = String.Empty;
            UpdateRowsSummary();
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
