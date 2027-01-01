using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>
    /// Dedicated annual-close workspace matching the Android flow: a landing page for the next
    /// fiscal close, prior close records, and a read-only archive split into sales, purchases,
    /// credit invoices, expenses, suppliers, customers, banks and wallets.
    /// </summary>
    public sealed class AnnualClosingCenterView : UserControl
    {
        private static readonly Color Navy = Color.FromRgb(26, 43, 67);
        private static readonly Color Gold = Color.FromRgb(218, 166, 43);
        private static readonly Color Surface = Color.FromRgb(255, 255, 255);
        private static readonly Color Muted = Color.FromRgb(94, 108, 125);
        private static readonly string[] ArchiveTabNames = new[]
        {
            "فواتير المبيعات", "فواتير المشتريات", "الفواتير الآجلة", "المصروفات",
            "الموردون", "العملاء", "البنوك", "المحافظ"
        };

        private readonly TabControl _tabs;
        private readonly TabControl _archiveTabsControl;
        private readonly StackPanel _overviewHost;
        private readonly DataGrid _annualGrid;
        private readonly TextBlock _yearText;
        private readonly TextBlock _periodText;
        private readonly TextBlock _readinessText;
        private readonly Button _closeButton;
        private Button _openArchiveButton;
        private readonly TextBlock _overviewCount;
        private readonly List<ArchiveTabState> _archiveTabs = new List<ArchiveTabState>();
        private JObject _store = new JObject();
        private List<JObject> _accounts = new List<JObject>();
        private List<JObject> _invoices = new List<JObject>();
        private List<JObject> _transactions = new List<JObject>();
        private List<JObject> _dailyClosings = new List<JObject>();
        private List<JObject> _products = new List<JObject>();
        private List<JObject> _stockMovements = new List<JObject>();
        private List<JObject> _stockAdjustments = new List<JObject>();
        private List<JObject> _annualRecords = new List<JObject>();
        private int _nextYear;
        private bool _canPerformClosing;
        private bool _canViewClosing;
        private bool _canViewArchive;
        private bool _canExport;
        private bool _loadingArchiveFilters;

        public event EventHandler CloseAnnualRequested;
        public event EventHandler RefreshRequested;
        public event EventHandler ArchiveRequested;
        public event EventHandler ClosingRequested;

        public AnnualClosingCenterView(bool startInArchive = false)
        {
            FlowDirection = FlowDirection.RightToLeft;
            Background = Brushes.Transparent;
            var root = new DockPanel { Margin = new Thickness(8), LastChildFill = true };

            var heading = new Border
            {
                Background = new SolidColorBrush(Navy),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(18, 13, 18, 13),
                Margin = new Thickness(0, 0, 0, 10)
            };
            var headingDock = new DockPanel();
            var refresh = CreateButton("تحديث البيانات", Brushes.White, new SolidColorBrush(Color.FromRgb(48, 65, 88)));
            refresh.Click += delegate { if (RefreshRequested != null) RefreshRequested(this, EventArgs.Empty); };
            DockPanel.SetDock(refresh, Dock.Left);
            headingDock.Children.Add(refresh);
            var headingStack = new StackPanel();
            headingStack.Children.Add(new TextBlock { Text = "الإغلاق السنوي والأرشيف المالي", Foreground = Brushes.White, FontSize = 21, FontWeight = FontWeights.Bold });
            headingStack.Children.Add(new TextBlock { Text = "إدارة إقفال السنوات ومراجعة السجلات المرحلة دون خلطها بسلة المحذوفات", Foreground = new SolidColorBrush(Color.FromRgb(220, 228, 238)), FontSize = 11, Margin = new Thickness(0, 4, 0, 0) });
            headingDock.Children.Add(headingStack);
            heading.Child = headingDock;
            DockPanel.SetDock(heading, Dock.Top);
            root.Children.Add(heading);

            _tabs = new TabControl { Background = Brushes.Transparent, BorderThickness = new Thickness(0), FontSize = 13 };
            _overviewHost = new StackPanel { Margin = new Thickness(3), Orientation = Orientation.Vertical };
            var overviewScroll = new ScrollViewer { Content = _overviewHost, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            _annualGrid = CreateGrid();
            _annualGrid.Columns.Add(TextColumn("السنة", "Year", 72));
            _annualGrid.Columns.Add(TextColumn("الفترة", "Period", 170));
            _annualGrid.Columns.Add(TextColumn("أُغلق بواسطة", "ClosedBy", 130));
            _annualGrid.Columns.Add(TextColumn("صافي الربح / الخسارة", "NetResult", 150));
            _annualGrid.Columns.Add(TextColumn("إجمالي السيولة", "Liquidity", 130));
            _annualGrid.Columns.Add(TextColumn("سجلات مؤرشفة", "ArchivedCount", 110));
            _annualGrid.MouseDoubleClick += AnnualGrid_DoubleClick;
            _annualGrid.SelectionChanged += AnnualGrid_SelectionChanged;
            _overviewCount = new TextBlock { Foreground = new SolidColorBrush(Muted), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            _yearText = new TextBlock { FontSize = 31, FontWeight = FontWeights.Black, Foreground = new SolidColorBrush(Navy) };
            _periodText = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Muted), Margin = new Thickness(0, 4, 0, 0) };
            _readinessText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Muted), Margin = new Thickness(0, 7, 0, 0) };
            _closeButton = CreateButton("بدء مراجعة وإغلاق السنة", Brushes.White, new SolidColorBrush(Color.FromRgb(29, 145, 105)));
            _closeButton.Height = 42;
            _closeButton.FontSize = 14;
            _closeButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            _closeButton.Click += delegate { if (_canPerformClosing && CloseAnnualRequested != null) CloseAnnualRequested(this, EventArgs.Empty); };
            BuildOverviewContent(overviewScroll);
            _tabs.Items.Add(new TabItem { Header = "الإغلاق السنوي", Content = overviewScroll });

            _archiveTabsControl = new TabControl { Background = Brushes.Transparent, BorderThickness = new Thickness(0), FontSize = 12 };
            for (int i = 0; i < ArchiveTabNames.Length; i++)
            {
                var state = CreateArchiveTab(i, ArchiveTabNames[i]);
                var archiveTab = new TabItem { Header = ArchiveTabNames[i], Content = state.Root };
                state.Tab = archiveTab;
                _archiveTabs.Add(state);
                _archiveTabsControl.Items.Add(archiveTab);
            }
            _archiveTabsControl.SelectionChanged += ArchiveTabs_SelectionChanged;

            var archiveRoot = new DockPanel { Margin = new Thickness(3) };
            var archiveHeader = new DockPanel { Margin = new Thickness(5, 4, 5, 9) };
            var backToClosing = CreateButton("العودة إلى الإغلاق السنوي", Brushes.White, new SolidColorBrush(Navy));
            backToClosing.Click += delegate { if (ClosingRequested != null) ClosingRequested(this, EventArgs.Empty); };
            DockPanel.SetDock(backToClosing, Dock.Left);
            archiveHeader.Children.Add(backToClosing);
            var archiveTitle = new StackPanel();
            archiveTitle.Children.Add(new TextBlock { Text = "الأرشيف السنوي", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Navy) });
            archiveTitle.Children.Add(new TextBlock { Text = "الفواتير والآجلة والمصروفات والحسابات والحركات المرحلة في السنوات المغلقة", FontSize = 11, Foreground = new SolidColorBrush(Muted), Margin = new Thickness(0, 3, 0, 0) });
            archiveHeader.Children.Add(archiveTitle);
            DockPanel.SetDock(archiveHeader, Dock.Top);
            archiveRoot.Children.Add(archiveHeader);
            archiveRoot.Children.Add(_archiveTabsControl);
            _tabs.Items.Add(new TabItem { Header = "الأرشيف السنوي", Content = archiveRoot });
            _tabs.SelectionChanged += Tabs_SelectionChanged;
            root.Children.Add(_tabs);
            Content = root;
            if (startInArchive) _tabs.SelectedIndex = 1;
        }

        public void SetData(JObject store, IEnumerable<JObject> accounts, IEnumerable<JObject> invoices,
            IEnumerable<JObject> transactions, IEnumerable<JObject> dailyClosings, IEnumerable<JObject> products,
            IEnumerable<JObject> stockMovements, IEnumerable<JObject> stockAdjustments, bool canPerformClosing,
            bool canViewClosing, bool canViewArchive, bool canExport)
        {
            _store = store == null ? new JObject() : (JObject)store.DeepClone();
            _accounts = CloneList(accounts);
            _invoices = CloneList(invoices);
            _transactions = CloneList(transactions);
            _dailyClosings = CloneList(dailyClosings);
            _products = CloneList(products);
            _stockMovements = CloneList(stockMovements);
            _stockAdjustments = CloneList(stockAdjustments);
            _canPerformClosing = canPerformClosing;
            _canViewClosing = canViewClosing;
            _canViewArchive = canViewArchive;
            _canExport = canExport;
            if (_openArchiveButton != null) _openArchiveButton.IsEnabled = _canViewArchive;
            _annualRecords = ParseAnnualRecords(_store);

            var today = DateTime.Today;
            _nextYear = AnnualClosingEngine.NextEligibleYear(_store, new JArray(_annualRecords), new JArray(_invoices), new JArray(_transactions),
                new JArray(_dailyClosings), today);
            var estimate = AnnualClosingEngine.Estimate(_nextYear, _store, new JArray(_annualRecords), new JArray(_invoices),
                new JArray(_transactions), new JArray(_dailyClosings), new JArray(_accounts), new JArray(_products),
                new JArray(_stockMovements), new JArray(_stockAdjustments), today);

            _yearText.Text = _nextYear.ToString(CultureInfo.InvariantCulture);
            _periodText.Text = "الفترة المالية: " + _nextYear.ToString("0000", CultureInfo.InvariantCulture) + "-01-01  إلى  " + _nextYear.ToString("0000", CultureInfo.InvariantCulture) + "-12-31";
            if (!_canPerformClosing)
            {
                _closeButton.IsEnabled = false;
                _readinessText.Text = "لا تملك صلاحية تنفيذ الإغلاق السنوي. يمكنك مراجعة السجلات التي تسمح بها صلاحياتك.";
            }
            else if (estimate == null || !estimate.CanClose)
            {
                _closeButton.IsEnabled = false;
                _readinessText.Text = estimate == null ? "تعذر إعداد فحص جاهزية السنة." : (estimate.BlockReason ?? "السنة غير متاحة للإغلاق حالياً.");
            }
            else
            {
                _closeButton.IsEnabled = true;
                _readinessText.Text = "جاهز للمراجعة. " + (estimate.Warning ?? String.Empty) + " لا يتم تنفيذ الإغلاق من هذه الشاشة مباشرة؛ ستراجع الجاهزية والأرصدة ثم تؤكد الترحيل النهائي.";
            }

            if (!_canViewClosing)
            {
                _annualGrid.ItemsSource = null;
                _overviewCount.Text = "ليس لديك صلاحية عرض سجلات الإغلاق السابقة.";
            }
            else
            {
                var rows = _annualRecords.OrderByDescending(x => YearOf(x)).Select(x => new AnnualRecordRow(x)).ToList();
                _annualGrid.ItemsSource = rows;
                _overviewCount.Text = rows.Count.ToString("N0", CultureInfo.InvariantCulture) + " إغلاق سنوي محفوظ";
            }

            _loadingArchiveFilters = true;
            foreach (var state in _archiveTabs) ConfigureArchiveFilters(state);
            _loadingArchiveFilters = false;
            for (int i = 0; i < _archiveTabs.Count; i++)
            {
                var state = _archiveTabs[i];
                state.Tab.IsEnabled = true;
                state.AccessNotice.Visibility = _canViewArchive ? Visibility.Collapsed : Visibility.Visible;
                state.Grid.Visibility = _canViewArchive ? Visibility.Visible : Visibility.Collapsed;
                RefreshArchiveTab(state);
            }
        }

        private void BuildOverviewContent(ScrollViewer overviewScroll)
        {
            var content = new StackPanel { Margin = new Thickness(4) };
            var hero = new Border { Background = new SolidColorBrush(Color.FromRgb(247, 249, 252)), BorderBrush = new SolidColorBrush(Color.FromRgb(220, 227, 236)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(13), Padding = new Thickness(18), Margin = new Thickness(0, 0, 0, 10) };
            var heroStack = new StackPanel();
            var title = new TextBlock { Text = "إقفال السنة المالية التالية", FontSize = 17, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Navy) };
            heroStack.Children.Add(title);
            heroStack.Children.Add(new TextBlock { Text = "السنة المقترحة", FontSize = 11, Foreground = new SolidColorBrush(Muted), Margin = new Thickness(0, 8, 0, 0) });
            heroStack.Children.Add(_yearText);
            heroStack.Children.Add(_periodText);
            heroStack.Children.Add(_readinessText);
            heroStack.Children.Add(_closeButton);
            _openArchiveButton = CreateButton("فتح الأرشيف السنوي: الفواتير والحسابات والسجلات", Brushes.White, new SolidColorBrush(Navy));
            _openArchiveButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            _openArchiveButton.Margin = new Thickness(3, 7, 3, 0);
            _openArchiveButton.Click += delegate { if (_canViewArchive && ArchiveRequested != null) ArchiveRequested(this, EventArgs.Empty); };
            heroStack.Children.Add(_openArchiveButton);
            hero.Child = heroStack;
            content.Children.Add(hero);

            var historyHeader = new DockPanel { Margin = new Thickness(2, 6, 2, 7) };
            var headerActions = new StackPanel { Orientation = Orientation.Horizontal };
            var details = CreateButton("تفاصيل الإغلاق المحدد", Brushes.White, new SolidColorBrush(Navy));
            details.Click += delegate { OpenSelectedAnnualRecord(); };
            headerActions.Children.Add(details);
            DockPanel.SetDock(headerActions, Dock.Left);
            historyHeader.Children.Add(headerActions);
            historyHeader.Children.Add(new TextBlock { Text = "الإغلاقات السنوية السابقة", FontSize = 17, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Navy), VerticalAlignment = VerticalAlignment.Center });
            content.Children.Add(historyHeader);
            content.Children.Add(_overviewCount);
            content.Children.Add(new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(220, 227, 236)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Background = Brushes.White, Padding = new Thickness(4), Child = _annualGrid, Height = 250, Margin = new Thickness(0, 5, 0, 0) });
            content.Children.Add(new TextBlock { Text = "للوصول إلى تفاصيل السنة، حدد الإغلاق ثم اضغط «عرض التفاصيل» أو انقر عليه مرتين. أقسام الأرشيف السنوي موجودة في علامات التبويب أعلاه.", FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Muted), Margin = new Thickness(3, 8, 3, 4) });
            overviewScroll.Content = content;
        }

        private ArchiveTabState CreateArchiveTab(int index, string title)
        {
            var state = new ArchiveTabState { Index = index, Title = title };
            var root = new DockPanel { Margin = new Thickness(7), LastChildFill = true };
            state.Root = root;
            var top = new StackPanel();
            state.AccessNotice = new TextBlock { Text = "تتطلب مشاهدة الأرشيف السنوي صلاحية view_annual_archive.", Foreground = Brushes.DarkRed, FontWeight = FontWeights.Bold, Margin = new Thickness(6), Visibility = Visibility.Collapsed };
            top.Children.Add(state.AccessNotice);

            var filters = new WrapPanel { Margin = new Thickness(0, 0, 0, 8), VerticalAlignment = VerticalAlignment.Center };
            filters.Children.Add(new TextBlock { Text = "السنة", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4) });
            state.Year = new ComboBox { Width = 105, Height = 30, Margin = new Thickness(3), VerticalContentAlignment = VerticalAlignment.Center };
            state.Year.SelectionChanged += delegate
            {
                if (_loadingArchiveFilters || state.SuppressFilterEvents) return;
                ApplyYearDateRange(state);
                RefreshArchiveTab(state);
            };
            filters.Children.Add(state.Year);
            filters.Children.Add(new TextBlock { Text = "من", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4) });
            state.From = new DatePicker { Width = 135, Height = 30, Margin = new Thickness(3), SelectedDateFormat = DatePickerFormat.Short };
            state.From.SelectedDateChanged += delegate { if (!state.SuppressFilterEvents) RefreshArchiveTab(state); };
            filters.Children.Add(state.From);
            filters.Children.Add(new TextBlock { Text = "إلى", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4) });
            state.To = new DatePicker { Width = 135, Height = 30, Margin = new Thickness(3), SelectedDateFormat = DatePickerFormat.Short };
            state.To.SelectedDateChanged += delegate { if (!state.SuppressFilterEvents) RefreshArchiveTab(state); };
            filters.Children.Add(state.To);
            state.Search = new TextBox { Width = 185, Height = 30, Margin = new Thickness(3), Padding = new Thickness(7, 2, 7, 2), VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "ابحث بالرقم أو الاسم أو البيان" };
            state.Search.TextChanged += delegate { RefreshArchiveTab(state); };
            filters.Children.Add(state.Search);
            if (index == 3)
            {
                filters.Children.Add(new TextBlock { Text = "نوع المصروف", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4) });
                state.ExpenseFilter = new ComboBox { Width = 145, Height = 30, Margin = new Thickness(3), VerticalContentAlignment = VerticalAlignment.Center };
                state.ExpenseFilter.Items.Add("الكل");
                state.ExpenseFilter.Items.Add("المصروفات التشغيلية");
                state.ExpenseFilter.Items.Add("المصروفات اليومية");
                state.ExpenseFilter.SelectedIndex = 0;
                state.ExpenseFilter.SelectionChanged += delegate { RefreshArchiveTab(state); };
                filters.Children.Add(state.ExpenseFilter);
            }
            var export = CreateButton("تصدير PDF", Brushes.White, new SolidColorBrush(Navy));
            export.Margin = new Thickness(3);
            export.Click += delegate { ExportArchiveTab(state); };
            filters.Children.Add(export);
            DockPanel.SetDock(top, Dock.Top);
            top.Children.Add(filters);

            state.Summary = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Navy), Margin = new Thickness(3, 0, 3, 7) };
            top.Children.Add(state.Summary);
            root.Children.Add(top);

            state.Grid = CreateGrid();
            state.Grid.Columns.Add(TextColumn("الرقم / البيان", "Name", new DataGridLength(2, DataGridLengthUnitType.Star)));
            state.Grid.Columns.Add(TextColumn("التاريخ", "Date", 105));
            state.Grid.Columns.Add(TextColumn("الطرف / النوع", "PartyOrType", 150));
            state.Grid.Columns.Add(TextColumn("التصنيف / الدفع", "MethodOrCategory", 125));
            state.Grid.Columns.Add(TextColumn("الإجمالي / الرصيد", "AmountText", 125));
            state.Grid.Columns.Add(TextColumn("المتبقي / السجلات", "SecondaryText", 115));
            state.Grid.MouseDoubleClick += delegate { OpenSelectedArchiveRow(state); };
            state.Log = new Expander { Header = "سجل عمليات الأرشفة السنوية", IsExpanded = false, Margin = new Thickness(0, 7, 0, 0), Background = new SolidColorBrush(Color.FromRgb(247, 249, 252)), Padding = new Thickness(7) };
            state.LogList = new StackPanel();
            state.Log.Content = new ScrollViewer { Content = state.LogList, MaxHeight = 115, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            DockPanel.SetDock(state.Log, Dock.Bottom);
            root.Children.Add(state.Log);
            root.Children.Add(state.Grid);
            return state;
        }

        private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, _tabs)) return;
            if (_tabs.SelectedIndex == 1 && _archiveTabsControl.SelectedItem is TabItem)
            {
                var selected = _archiveTabsControl.SelectedIndex;
                if (selected >= 0 && selected < _archiveTabs.Count) RefreshArchiveTab(_archiveTabs[selected]);
            }
        }

        private void ArchiveTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, _archiveTabsControl)) return;
            var selected = _archiveTabsControl.SelectedIndex;
            if (selected >= 0 && selected < _archiveTabs.Count) RefreshArchiveTab(_archiveTabs[selected]);
        }

        private void ConfigureArchiveFilters(ArchiveTabState state)
        {
            if (state == null || state.Year == null) return;
            var priorYear = Convert.ToString(state.Year.SelectedItem, CultureInfo.InvariantCulture);
            var years = new List<string> { "الكل" };
            years.AddRange(_annualRecords.OrderByDescending(YearOf).Select(x => YearOf(x).ToString(CultureInfo.InvariantCulture)).Distinct());
            state.Year.ItemsSource = years;
            state.Year.SelectedItem = years.Contains(priorYear) ? priorYear : "الكل";
            if (state.ExpenseFilter != null && state.ExpenseFilter.SelectedIndex < 0) state.ExpenseFilter.SelectedIndex = 0;
            if (state.Year.SelectedItem == null) state.Year.SelectedItem = "الكل";
            ApplyYearDateRange(state);
        }

        private void ApplyYearDateRange(ArchiveTabState state)
        {
            if (state == null || state.Year == null) return;
            int year;
            var selected = Convert.ToString(state.Year.SelectedItem, CultureInfo.InvariantCulture);
            state.SuppressFilterEvents = true;
            try
            {
                if (Int32.TryParse(selected, NumberStyles.Integer, CultureInfo.InvariantCulture, out year))
                {
                    state.From.SelectedDate = new DateTime(year, 1, 1);
                    state.To.SelectedDate = new DateTime(year, 12, 31);
                }
                else if (_annualRecords.Count > 0)
                {
                    var minDate = _annualRecords.Select(x => NormalizeDate(S(x, "dateFrom"))).Where(x => x.Length == 10).OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault();
                    var maxDate = _annualRecords.Select(x => NormalizeDate(S(x, "dateTo"))).Where(x => x.Length == 10).OrderByDescending(x => x, StringComparer.Ordinal).FirstOrDefault();
                    DateTime parsed;
                    state.From.SelectedDate = DateTime.TryParseExact(minDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed) ? parsed : (DateTime?)null;
                    state.To.SelectedDate = DateTime.TryParseExact(maxDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed) ? parsed : (DateTime?)null;
                }
                else { state.From.SelectedDate = null; state.To.SelectedDate = null; }
            }
            finally { state.SuppressFilterEvents = false; }
        }

        private void RefreshArchiveTab(ArchiveTabState state)
        {
            if (state == null || state.Grid == null || _annualRecords == null) return;
            if (!_canViewArchive)
            {
                state.Grid.ItemsSource = null;
                state.Summary.Text = "لا تملك صلاحية عرض الأرشيف السنوي.";
                return;
            }
            if (state.SuppressFilterEvents) return;
            var records = SelectedRecords(state);
            var invoices = GetArchivedInvoices(records).ToList();
            var transactions = GetArchivedTransactions(records).ToList();
            var rows = new List<AnnualArchiveRow>();
            if (state.Index <= 2)
            {
                IEnumerable<JObject> selected = invoices;
                if (state.Index == 0) selected = selected.Where(x => S(x, "kind") == "sale" || S(x, "kind") == "sale_return");
                else if (state.Index == 1) selected = selected.Where(x => S(x, "kind") == "purchase" || S(x, "kind") == "purchase_return");
                else selected = selected.Where(x => S(x, "paymentMethod") != "cash" || MoneyMath.D(x, "remainingAmount") > 0.005d);
                foreach (var invoice in selected)
                {
                    var party = FindAccountName(S(invoice, "partyId"));
                    rows.Add(new AnnualArchiveRow
                    {
                        Id = S(invoice, "id"), Name = S(invoice, "number").Length == 0 ? S(invoice, "id") : S(invoice, "number"),
                        Date = S(invoice, "date"), Time = S(invoice, "time"), PartyOrType = party,
                        MethodOrCategory = PaymentLabel(S(invoice, "paymentMethod")), Amount = MoneyMath.D(invoice, "total"),
                        Remaining = MoneyMath.D(invoice, "remainingAmount"), AmountText = F(MoneyMath.D(invoice, "total")),
                        SecondaryText = MoneyMath.D(invoice, "remainingAmount") > 0.005d ? "متبقي " + F(MoneyMath.D(invoice, "remainingAmount")) : PaymentLabel(S(invoice, "paymentMethod")),
                        Raw = (JObject)invoice.DeepClone(), Kind = "invoice"
                    });
                }
            }
            else if (state.Index == 3)
            {
                var expenseFilter = state.ExpenseFilter == null ? "الكل" : Convert.ToString(state.ExpenseFilter.SelectedItem, CultureInfo.InvariantCulture);
                foreach (var tx in transactions.Where(IsExpenseTransaction).Where(x => expenseFilter == "الكل" || (expenseFilter == "المصروفات اليومية" ? IsDailyExpense(x) : !IsDailyExpense(x))))
                {
                    var daily = IsDailyExpense(tx);
                    rows.Add(new AnnualArchiveRow
                    {
                        Id = S(tx, "id"), Name = First(tx, "description", "typeLabel", "memo", "notes"),
                        Date = S(tx, "date"), Time = S(tx, "time"), PartyOrType = daily ? "مصروف يومي" : "مصروف تشغيلي",
                        MethodOrCategory = S(tx, "user"), Amount = MoneyMath.D(tx, "amount"), AmountText = F(MoneyMath.D(tx, "amount")),
                        SecondaryText = S(tx, "reference"), Raw = (JObject)tx.DeepClone(), Kind = "expense"
                    });
                }
            }
            else
            {
                var expectedCategory = state.Index == 4 ? "supplier" : state.Index == 5 ? "customer" : state.Index == 6 ? "bank" : "wallet";
                var activeIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var invoice in invoices) AddIfCategoryAccount(activeIds, S(invoice, "partyId"), expectedCategory);
                foreach (var tx in transactions) AddTouchedAccountsForCategory(activeIds, tx, expectedCategory);
                var firstRecord = records.OrderBy(YearOf).FirstOrDefault();
                var latestRecord = records.OrderByDescending(YearOf).FirstOrDefault();
                foreach (var account in _accounts.Where(x => !MoneyMath.B(x, "isDeleted") && S(x, "category") == expectedCategory && activeIds.Contains(S(x, "id"))))
                {
                    var id = S(account, "id");
                    var partyInvoices = invoices.Where(x => S(x, "partyId") == id).ToList();
                    var partyTransactions = transactions.Where(x => TouchesAccount(x, id)).ToList();
                    var lastDate = partyInvoices.Select(x => NormalizeDate(S(x, "date"))).Concat(partyTransactions.Select(x => NormalizeDate(S(x, "date")))).OrderByDescending(x => x).FirstOrDefault() ?? "";
                    var firstCarry = FindCarryRow(firstRecord, id);
                    var lastCarry = FindCarryRow(latestRecord, id);
                    var opening = MoneyMath.D(firstCarry, "openingBalance");
                    var closing = MoneyMath.D(lastCarry, "closingBalance");
                    rows.Add(new AnnualArchiveRow
                    {
                        Id = id, Name = S(account, "name"), Date = lastDate, PartyOrType = CategoryLabel(expectedCategory),
                        MethodOrCategory = partyInvoices.Count.ToString(CultureInfo.InvariantCulture) + " فاتورة",
                        Amount = closing, AmountText = F(Math.Abs(closing)), SecondaryText = partyTransactions.Count.ToString(CultureInfo.InvariantCulture) + " حركة",
                        Raw = (JObject)account.DeepClone(), Kind = "account", ClosingBalance = closing,
                        OpeningBalance = opening, Movement = closing - opening,
                        InvoiceCount = partyInvoices.Count, TransactionCount = partyTransactions.Count
                    });
                }
            }

            var from = state.From.SelectedDate.HasValue ? state.From.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
            var to = state.To.SelectedDate.HasValue ? state.To.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
            var query = (state.Search.Text ?? String.Empty).Trim();
            rows = rows.Where(x => state.Index >= 4 || ((from.Length == 0 || NormalizeDate(x.Date).CompareTo(from) >= 0) && (to.Length == 0 || NormalizeDate(x.Date).CompareTo(to) <= 0)))
                .Where(x => query.Length == 0 || Contains(x.Name, query) || Contains(x.Id, query) || Contains(x.PartyOrType, query) || Contains(x.Date, query) || Contains(x.MethodOrCategory, query))
                .OrderByDescending(x => NormalizeDate(x.Date)).ThenBy(x => x.Time).ToList();
            state.Grid.ItemsSource = rows;
            var amountSum = rows.Where(x => x.Kind != "account").Sum(x => x.Amount);
            state.Summary.Text = "السنة: " + (state.Year.SelectedItem ?? "الكل") + "  •  السجلات المعروضة: " + rows.Count.ToString("N0", CultureInfo.InvariantCulture) +
                (state.Index <= 3 ? "  •  الإجمالي: " + F(amountSum) : "  •  الحسابات المرتبطة: " + rows.Count.ToString("N0", CultureInfo.InvariantCulture));
            RefreshArchiveLog(state, records);
        }

        private void RefreshArchiveLog(ArchiveTabState state, IList<JObject> records)
        {
            state.LogList.Children.Clear();
            foreach (var record in records.OrderByDescending(YearOf))
            {
                var when = FormatTimestamp(MoneyMath.D(record, "archivedAt"));
                var text = when + "  •  سنة " + S(record, "year") + "  •  بواسطة " + First(record, "archivedBy", "closedBy") +
                    "  •  مبيعات " + S(record, "archivedSalesCount") + "، مشتريات " + S(record, "archivedPurchasesCount") +
                    "، آجلة " + S(record, "archivedCreditCount") + "، مصروفات " + S(record, "archivedExpensesCount");
                state.LogList.Children.Add(new TextBlock { Text = text, FontSize = 11, Foreground = new SolidColorBrush(Muted), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 3, 2, 3) });
            }
            if (records.Count == 0) state.LogList.Children.Add(new TextBlock { Text = "لا توجد عمليات أرشفة سنوية." , FontSize = 11, Foreground = new SolidColorBrush(Muted) });
        }

        private List<JObject> SelectedRecords(ArchiveTabState state)
        {
            var selectedYear = state.Year == null ? "الكل" : Convert.ToString(state.Year.SelectedItem, CultureInfo.InvariantCulture);
            return _annualRecords.Where(x => selectedYear == "الكل" || YearOf(x).ToString(CultureInfo.InvariantCulture) == selectedYear).ToList();
        }

        private IEnumerable<JObject> GetArchivedInvoices(IList<JObject> records)
        {
            var ids = new HashSet<string>(records.Select(x => S(x, "id")), StringComparer.Ordinal);
            return _invoices.Where(x => !MoneyMath.B(x, "isDeleted") &&
                (ids.Contains(S(x, "annualClosingId")) || (String.IsNullOrWhiteSpace(S(x, "annualClosingId")) && !MoneyMath.B(x, "isArchived") && IsDateInRecords(S(x, "date"), records))));
        }

        private IEnumerable<JObject> GetArchivedTransactions(IList<JObject> records)
        {
            var ids = new HashSet<string>(records.Select(x => S(x, "id")), StringComparer.Ordinal);
            return _transactions.Where(x => !MoneyMath.B(x, "isDeleted") &&
                (ids.Contains(S(x, "annualClosingId")) || (String.IsNullOrWhiteSpace(S(x, "annualClosingId")) && !MoneyMath.B(x, "isArchived") && IsDateInRecords(S(x, "date"), records))));
        }

        private bool IsDateInRecords(string rawDate, IList<JObject> records)
        {
            var date = NormalizeDate(rawDate);
            if (date.Length == 0) return false;
            return records.Any(x => date.CompareTo(NormalizeDate(S(x, "dateFrom"))) >= 0 && date.CompareTo(NormalizeDate(S(x, "dateTo"))) <= 0);
        }

        private bool IsExpenseTransaction(JObject tx)
        {
            var type = S(tx, "type");
            if (type == "expense" || type == "daily_expense") return true;
            var lines = tx["lines"] as JArray;
            return lines != null && lines.OfType<JObject>().Any(line => S(line, "accountId") == "ACC-EXP-DAILY" ||
                _accounts.Any(a => S(a, "id") == S(line, "accountId") && S(a, "category") == "daily_expense"));
        }

        private bool IsDailyExpense(JObject tx)
        {
            if (S(tx, "type") == "daily_expense") return true;
            var lines = tx["lines"] as JArray;
            return lines != null && lines.OfType<JObject>().Any(line => S(line, "accountId") == "ACC-EXP-DAILY" ||
                _accounts.Any(a => S(a, "id") == S(line, "accountId") && S(a, "category") == "daily_expense"));
        }

        private void AddIfCategoryAccount(HashSet<string> ids, string accountId, string category)
        {
            if (String.IsNullOrWhiteSpace(accountId)) return;
            if (_accounts.Any(a => S(a, "id") == accountId && S(a, "category") == category)) ids.Add(accountId);
        }

        private void AddTouchedAccountsForCategory(HashSet<string> ids, JObject tx, string category)
        {
            foreach (var key in new[] { "partyId", "fromAccountId", "toAccountId", "counterAccountId" })
                AddIfCategoryAccount(ids, S(tx, key), category);
            var lines = tx["lines"] as JArray;
            if (lines != null)
                foreach (var line in lines.OfType<JObject>()) AddIfCategoryAccount(ids, S(line, "accountId"), category);
        }

        private bool TouchesAccount(JObject tx, string accountId)
        {
            if (new[] { "partyId", "fromAccountId", "toAccountId", "counterAccountId" }.Any(key => S(tx, key) == accountId)) return true;
            var lines = tx["lines"] as JArray;
            return lines != null && lines.OfType<JObject>().Any(x => S(x, "accountId") == accountId);
        }

        private JObject FindCarryRow(JObject record, string accountId)
        {
            var rows = record == null ? null : record["carryForwardRows"] as JArray;
            return rows == null ? null : rows.OfType<JObject>().FirstOrDefault(x => S(x, "accountId") == accountId);
        }

        private void OpenSelectedArchiveRow(ArchiveTabState state)
        {
            var row = state == null ? null : state.Grid.SelectedItem as AnnualArchiveRow;
            if (row == null) return;
            if (row.Kind == "account") OpenAccountArchiveDetails(row, state);
            else OpenRecordDetails(row.Raw, row.Kind == "invoice" ? "تفاصيل الفاتورة المؤرشفة" : "تفاصيل المصروف المؤرشف");
        }

        private void OpenAccountArchiveDetails(AnnualArchiveRow row, ArchiveTabState state)
        {
            var records = SelectedRecords(state).OrderBy(YearOf).ToList();
            if (records.Count == 0) return;
            var firstDate = records.Select(x => NormalizeDate(S(x, "dateFrom"))).Where(x => x.Length == 10).OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault();
            var lastDate = records.Select(x => NormalizeDate(S(x, "dateTo"))).Where(x => x.Length == 10).OrderByDescending(x => x, StringComparer.Ordinal).FirstOrDefault();
            DateTime parsed;
            var window = NewDetailsWindow("كشف الحساب في الأرشيف السنوي", row.Name + "  •  " + row.PartyOrType);
            window.Width = 1080; window.Height = 760; window.MinWidth = 850; window.MinHeight = 620;
            var body = new DockPanel { Margin = new Thickness(12) };
            var filters = new WrapPanel { Margin = new Thickness(0, 0, 0, 8), VerticalAlignment = VerticalAlignment.Center };
            filters.Children.Add(new TextBlock { Text = "من", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5) });
            var fromPicker = new DatePicker { Width = 135, Height = 30, Margin = new Thickness(3), SelectedDateFormat = DatePickerFormat.Short };
            if (DateTime.TryParseExact(firstDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)) fromPicker.SelectedDate = parsed;
            filters.Children.Add(fromPicker);
            filters.Children.Add(new TextBlock { Text = "إلى", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5) });
            var toPicker = new DatePicker { Width = 135, Height = 30, Margin = new Thickness(3), SelectedDateFormat = DatePickerFormat.Short };
            if (DateTime.TryParseExact(lastDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)) toPicker.SelectedDate = parsed;
            filters.Children.Add(toPicker);
            var apply = CreateButton("تطبيق الفترة", Brushes.White, new SolidColorBrush(Navy));
            filters.Children.Add(apply);
            var export = CreateButton("تصدير كشف الحساب PDF", Brushes.White, new SolidColorBrush(Color.FromRgb(29, 145, 105)));
            export.IsEnabled = _canExport;
            filters.Children.Add(export);
            DockPanel.SetDock(filters, Dock.Top); body.Children.Add(filters);

            var summary = new TextBlock { FontSize = 12, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Navy), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 2, 8) };
            DockPanel.SetDock(summary, Dock.Top); body.Children.Add(summary);
            var tabs = new TabControl { FontSize = 12 };
            var allGrid = CreateGrid();
            allGrid.Columns.Add(TextColumn("التاريخ", "Date", 112));
            allGrid.Columns.Add(TextColumn("النوع", "Type", 110));
            allGrid.Columns.Add(TextColumn("البيان", "Description", new DataGridLength(2, DataGridLengthUnitType.Star)));
            allGrid.Columns.Add(TextColumn("له", "Lahu", 105));
            allGrid.Columns.Add(TextColumn("عليه", "Alayh", 105));
            allGrid.Columns.Add(TextColumn("الرصيد", "Balance", 120));
            allGrid.Columns.Add(TextColumn("الحالة", "Status", 100));
            var invoiceGrid = CreateGrid();
            invoiceGrid.Columns.Add(TextColumn("رقم الفاتورة", "Number", 135));
            invoiceGrid.Columns.Add(TextColumn("التاريخ", "Date", 110));
            invoiceGrid.Columns.Add(TextColumn("النوع", "Type", 105));
            invoiceGrid.Columns.Add(TextColumn("الدفع", "Payment", 100));
            invoiceGrid.Columns.Add(TextColumn("الإجمالي", "Amount", 120));
            invoiceGrid.Columns.Add(TextColumn("المتبقي", "Remaining", 120));
            var ledgerGrid = CreateGrid();
            ledgerGrid.Columns.Add(TextColumn("م", "Number", 45));
            ledgerGrid.Columns.Add(TextColumn("التاريخ", "Date", 125));
            ledgerGrid.Columns.Add(TextColumn("البيان", "Description", new DataGridLength(2, DataGridLengthUnitType.Star)));
            ledgerGrid.Columns.Add(TextColumn("مدين / عليه", "Alayh", 110));
            ledgerGrid.Columns.Add(TextColumn("دائن / له", "Lahu", 110));
            ledgerGrid.Columns.Add(TextColumn("الرصيد الجاري", "Balance", 125));
            ledgerGrid.Columns.Add(TextColumn("الحالة", "Status", 95));
            tabs.Items.Add(new TabItem { Header = "الكل", Content = allGrid });
            tabs.Items.Add(new TabItem { Header = "الفواتير", Content = invoiceGrid });
            tabs.Items.Add(new TabItem { Header = "المعاملات", Content = ledgerGrid });
            body.Children.Add(tabs);
            SetDetailsBody(window, body);

            List<JObject> visibleInvoices = new List<JObject>();
            AnnualLedgerSnapshot ledger = null;
            Action refresh = delegate
            {
                var from = fromPicker.SelectedDate.HasValue ? fromPicker.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
                var to = toPicker.SelectedDate.HasValue ? toPicker.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
                if (from.Length > 0 && to.Length > 0 && String.CompareOrdinal(from, to) > 0)
                {
                    MessageBox.Show("تاريخ البداية يجب ألا يكون بعد تاريخ النهاية.", "فترة كشف الحساب", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                visibleInvoices = GetArchivedInvoices(records).Where(x => S(x, "partyId") == row.Id && InDateRange(S(x, "date"), from, to))
                    .OrderBy(x => NormalizeDate(S(x, "date")), StringComparer.Ordinal).ThenBy(x => S(x, "time"), StringComparer.Ordinal).ToList();
                ledger = BuildAnnualArchivedLedger(row.Raw, records, from, to);
                invoiceGrid.ItemsSource = visibleInvoices.Select(x => new ArchivedInvoiceRow
                {
                    Raw = x, Number = First(x, "number", "id"), Date = S(x, "date"), Type = InvoiceKindLabel(S(x, "kind")),
                    Payment = PaymentLabel(S(x, "paymentMethod")), Amount = F(MoneyMath.D(x, "total")), Remaining = F(MoneyMath.D(x, "remainingAmount"))
                }).ToList();
                ledgerGrid.ItemsSource = ledger.Rows;
                var combined = new List<AnnualCombinedArchiveRow>();
                foreach (var inv in visibleInvoices)
                {
                    var invTotal = MoneyMath.D(inv, "total");
                    combined.Add(new AnnualCombinedArchiveRow { Date = S(inv, "date"), Type = InvoiceKindLabel(S(inv, "kind")), Description = "فاتورة " + First(inv, "number", "id"), Lahu = "—", Alayh = "—", Balance = "—", Status = PaymentLabel(S(inv, "paymentMethod")), Amount = F(invTotal), Raw = inv });
                }
                foreach (var entry in ledger.Rows)
                    combined.Add(new AnnualCombinedArchiveRow { Date = entry.Date, Type = entry.Type, Description = entry.Description, Lahu = entry.Lahu, Alayh = entry.Alayh, Balance = entry.Balance, Status = entry.Status, Amount = "", Raw = null });
                allGrid.ItemsSource = combined.OrderBy(x => NormalizeDate(x.Date), StringComparer.Ordinal).ThenBy(x => x.Type, StringComparer.Ordinal).ToList();
                summary.Text = "رصيد بداية الفترة: " + F(ledger.PeriodOpening) + "   •   له: " + F(ledger.TotalLahu) + "   •   عليه: " + F(ledger.TotalAlayh) + "   •   الرصيد الختامي: " + F(ledger.ClosingBalance) +
                    "   •   الفواتير: " + visibleInvoices.Count.ToString("N0", CultureInfo.InvariantCulture) + "   •   الحركات: " + ledger.TransactionCount.ToString("N0", CultureInfo.InvariantCulture);
            };
            apply.Click += delegate { refresh(); };
            allGrid.MouseDoubleClick += delegate { var selected = allGrid.SelectedItem as AnnualCombinedArchiveRow; if (selected != null && selected.Raw != null) OpenRecordDetails(selected.Raw, "تفاصيل الفاتورة المؤرشفة"); };
            invoiceGrid.MouseDoubleClick += delegate { var selected = invoiceGrid.SelectedItem as ArchivedInvoiceRow; if (selected != null) OpenRecordDetails(selected.Raw, "تفاصيل الفاتورة المؤرشفة"); };
            export.Click += delegate { if (ledger != null) ExportArchivedAccountStatement(row, visibleInvoices, ledger); };
            refresh();
            window.ShowDialog();
        }

        private AnnualLedgerSnapshot BuildAnnualArchivedLedger(JObject account, IList<JObject> records, string from, string to)
        {
            var result = new AnnualLedgerSnapshot();
            if (account == null || records == null || records.Count == 0) return result;
            var accountId = S(account, "id");
            var orderedClosings = records.OrderBy(x => NormalizeDate(S(x, "dateFrom")), StringComparer.Ordinal).ToList();
            var firstCarry = FindCarryRow(orderedClosings[0], accountId);
            var carriedOpening = firstCarry == null ? MoneyMath.D(account, "openingBalance") : MoneyMath.D(firstCarry, "openingBalance");
            var selectedIds = new HashSet<string>(records.Select(x => S(x, "id")), StringComparer.Ordinal);
            var accountMap = _accounts.Where(x => !String.IsNullOrWhiteSpace(S(x, "id"))).GroupBy(x => S(x, "id"), StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            var selectedTransactions = _transactions.Where(tx => !MoneyMath.B(tx, "isDeleted") && selectedIds.Contains(S(tx, "annualClosingId")))
                .Where(tx => (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Any(line => S(line, "accountId") == accountId))
                .OrderBy(tx => NormalizeDate(S(tx, "date")), StringComparer.Ordinal).ThenBy(tx => S(tx, "time"), StringComparer.Ordinal).ThenBy(tx => MoneyMath.D(tx, "timestamp")).ToList();
            var explicitOpening = selectedTransactions.Any(tx => IsOpeningForArchiveAccount(tx, accountId));
            var opening = explicitOpening ? 0d : carriedOpening;
            var running = opening;
            var periodOpening = running;
            var started = false;
            var rows = new List<ArchivedLedgerRow>();
            double lahuTotal = 0d, alayhTotal = 0d;
            var index = 0;
            foreach (var tx in selectedTransactions)
            {
                var date = NormalizeDate(S(tx, "date"));
                if (date.Length == 0 && (from.Length > 0 || to.Length > 0)) continue;
                var lines = (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(line => S(line, "accountId") == accountId).ToList();
                if (lines.Count == 0) continue;
                var debit = lines.Sum(line => MoneyMath.D(line, "debit"));
                var credit = lines.Sum(line => MoneyMath.D(line, "credit"));
                var inverted = IsInvertedDebitPartyTransactionForArchive(tx, accountMap);
                var delta = DoubleEntryAndBalanceEngine.ComputeSignedLineDelta(account, tx, debit, credit, inverted, DoubleEntryAndBalanceEngine.IsDebitPartyAccount(account));
                if (from.Length > 0 && String.CompareOrdinal(date, from) < 0)
                {
                    running = MoneyMath.Add(running, delta);
                    periodOpening = running;
                    continue;
                }
                if (to.Length > 0 && String.CompareOrdinal(date, to) > 0) continue;
                if (!started) { periodOpening = running; started = true; }
                running = MoneyMath.Add(running, delta);
                var category = S(account, "category").ToLowerInvariant();
                var invertColumns = category == "bank" || category == "wallet" || category == "expense" || category == "daily_expense";
                var lahu = invertColumns ? Math.Max(0d, -delta) : Math.Max(0d, delta);
                var alayh = invertColumns ? Math.Max(0d, delta) : Math.Max(0d, -delta);
                lahuTotal = MoneyMath.Add(lahuTotal, lahu);
                alayhTotal = MoneyMath.Add(alayhTotal, alayh);
                var counterpartIds = (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(line => S(line, "accountId") != accountId).Select(line => S(line, "accountId")).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
                var counterpartNames = String.Join("، ", counterpartIds.Select(id => accountMap.ContainsKey(id) ? S(accountMap[id], "name") : id));
                rows.Add(new ArchivedLedgerRow
                {
                    Number = (++index).ToString(CultureInfo.InvariantCulture), Date = date + (S(tx, "time").Length > 0 ? " " + S(tx, "time") : String.Empty),
                    Type = First(tx, "typeLabel", "type"), Description = First(tx, "description", "notes", "docRef", "id") + (counterpartNames.Length > 0 ? " • " + counterpartNames : String.Empty),
                    Reference = First(tx, "docRef", "reference", "id"), Lahu = lahu > 0.005d ? F(lahu) : "—", Alayh = alayh > 0.005d ? F(alayh) : "—",
                    Balance = F(running), Status = ArchiveAccountBalanceStatus(account, running), Debit = debit, Credit = credit, RunningBalance = running, Delta = delta,
                    TransactionId = S(tx, "id"), InvoiceId = S(tx, "invoiceId")
                });
            }
            if (String.IsNullOrWhiteSpace(from) && !explicitOpening)
            {
                var category = S(account, "category").ToLowerInvariant();
                var invertColumns = category == "bank" || category == "wallet" || category == "expense" || category == "daily_expense";
                var openingLahu = invertColumns ? (opening < -0.005d ? Math.Abs(opening) : 0d) : (opening > 0.005d ? opening : 0d);
                var openingAlayh = invertColumns ? (opening > 0.005d ? opening : 0d) : (opening < -0.005d ? Math.Abs(opening) : 0d);
                lahuTotal = MoneyMath.Add(lahuTotal, openingLahu); alayhTotal = MoneyMath.Add(alayhTotal, openingAlayh);
                rows.Insert(0, new ArchivedLedgerRow { Number = "—", Date = NormalizeDate(S(orderedClosings[0], "dateFrom")), Type = "رصيد مرحّل", Description = "الرصيد الافتتاحي للسنة المحددة", Lahu = openingLahu > 0.005d ? F(openingLahu) : "—", Alayh = openingAlayh > 0.005d ? F(openingAlayh) : "—", Balance = F(opening), Status = ArchiveAccountBalanceStatus(account, opening), RunningBalance = opening });
            }
            else
            {
                rows.Insert(0, new ArchivedLedgerRow { Number = "—", Date = "قبل " + from, Type = "رصيد سابق / منقول", Description = "الرصيد المرحّل من الحركات السابقة للفترة", Lahu = "—", Alayh = "—", Balance = F(periodOpening), Status = ArchiveAccountBalanceStatus(account, periodOpening), RunningBalance = periodOpening });
            }
            result.Rows = rows;
            result.PeriodOpening = periodOpening;
            result.TotalLahu = lahuTotal;
            result.TotalAlayh = alayhTotal;
            result.ClosingBalance = running;
            result.TransactionCount = index;
            return result;
        }

        private static bool IsOpeningForArchiveAccount(JObject tx, string accountId)
        {
            var type = S(tx, "type");
            if (type != "opening" && type != "opening_balance") return false;
            var partyId = S(tx, "partyId");
            if (partyId.Length > 0) return partyId == accountId;
            var counterId = S(tx, "counterAccountId");
            return (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Any(line => S(line, "accountId") == accountId && accountId != counterId);
        }

        private static bool IsInvertedDebitPartyTransactionForArchive(JObject tx, IDictionary<string, JObject> accountsById)
        {
            if (DoubleEntryAndBalanceEngine.IsInvertedDebitPartyTransaction(tx, accountsById)) return true;
            if (tx == null || !((tx["lahuAlayhMode"] != null) && tx["lahuAlayhMode"].Type != JTokenType.Null)) return false;
            var docRef = S(tx, "docRef");
            if (docRef == "DCUST_ENTRY" || docRef.StartsWith("DCUST_PAY:", StringComparison.Ordinal)) return false;
            var partyId = S(tx, "partyId");
            if (partyId.Length > 0 && accountsById.ContainsKey(partyId)) return DoubleEntryAndBalanceEngine.IsDebitPartyAccount(accountsById[partyId]);
            return (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Any(line =>
            {
                var id = S(line, "accountId"); return id.Length > 0 && accountsById.ContainsKey(id) && DoubleEntryAndBalanceEngine.IsDebitPartyAccount(accountsById[id]);
            });
        }

        private static string ArchiveAccountBalanceStatus(JObject account, double balance)
        {
            var category = S(account, "category").ToLowerInvariant();
            if (category == "bank" || category == "wallet") return Math.Abs(balance) < 0.005d ? "متزن" : balance > 0 ? "رصيد متاح" : "رصيد سالب";
            if (category == "expense" || category == "daily_expense") return DoubleEntryAndBalanceEngine.BalanceStatus(-balance);
            return DoubleEntryAndBalanceEngine.BalanceStatus(balance);
        }

        private static bool InDateRange(string rawDate, string from, string to)
        {
            var date = NormalizeDate(rawDate);
            return date.Length > 0 && (from.Length == 0 || String.CompareOrdinal(date, from) >= 0) && (to.Length == 0 || String.CompareOrdinal(date, to) <= 0);
        }

        private void ExportArchivedAccountStatement(AnnualArchiveRow row, IList<JObject> invoices, AnnualLedgerSnapshot ledger)
        {
            if (!_canExport || ledger == null) return;
            var headers = new List<string> { "م", "التاريخ", "النوع", "البيان", "له", "عليه", "الرصيد الجاري", "الحالة" };
            var rows = ledger.Rows.Select(x => (IList<string>)new List<string> { x.Number, x.Date, x.Type, x.Description, x.Lahu, x.Alayh, x.Balance, x.Status }).ToList();
            var title = "كشف الحساب في الأرشيف السنوي - " + row.Name;
            var subtitle = "رصيد بداية الفترة: " + F(ledger.PeriodOpening) + " • الرصيد الختامي: " + F(ledger.ClosingBalance);
            var summary = "الفواتير المرتبطة: " + (invoices == null ? 0 : invoices.Count).ToString("N0", CultureInfo.InvariantCulture) + " • الحركات: " + ledger.TransactionCount.ToString("N0", CultureInfo.InvariantCulture) + " • له: " + F(ledger.TotalLahu) + " • عليه: " + F(ledger.TotalAlayh);
            PdfDocumentPreviewWindow.ShowPreview(Window.GetWindow(this), title, subtitle, summary, headers, rows, "كشف_حساب_أرشيف_سنوي_" + row.Id + ".pdf", path =>
            {
                PdfExportService.ExportGridReport(path, First(_store, "name", "storeName"), S(_store, "address"), S(_store, "phone"), title, subtitle, summary, First(_store, "ownerName"), headers, rows, _store);
            }, _store);
        }

        private void OpenRecordDetails(JObject record, string title)
        {
            if (record == null) return;
            var window = NewDetailsWindow(title, First(record, "number", "id") + "  •  " + S(record, "date"));
            var body = new StackPanel { Margin = new Thickness(12) };
            var fields = new[]
            {
                Tuple.Create("رقم / معرّف", First(record, "number", "id")),
                Tuple.Create("التاريخ", S(record, "date")),
                Tuple.Create("الوقت", S(record, "time")),
                Tuple.Create("الطرف", FindAccountName(S(record, "partyId"))),
                Tuple.Create("طريقة الدفع", PaymentLabel(S(record, "paymentMethod"))),
                Tuple.Create("قبل الخصم والضريبة", F(DAny(record, "subtotal", "subTotal"))),
                Tuple.Create("الخصم", F(MoneyMath.D(record, "discount"))),
                Tuple.Create("الضريبة", F(MoneyMath.D(record, "tax"))),
                Tuple.Create("الإجمالي", F(MoneyMath.D(record, "total"))),
                Tuple.Create("المدفوع", F(MoneyMath.D(record, "paidAmount"))),
                Tuple.Create("المتبقي", F(MoneyMath.D(record, "remainingAmount"))),
                Tuple.Create("ملاحظات", First(record, "notes", "description", "memo"))
            };
            foreach (var field in fields) body.Children.Add(DetailField(field.Item1, field.Item2));
            var items = record["items"] as JArray ?? record["lines"] as JArray;
            if (items != null && items.Count > 0)
            {
                body.Children.Add(new TextBlock { Text = "تفاصيل الأصناف", FontSize = 15, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 10, 0, 5) });
                var grid = CreateGrid();
                grid.Height = Math.Min(260, 42 + items.Count * 30);
                grid.Columns.Add(TextColumn("الصنف", "Name", new DataGridLength(2, DataGridLengthUnitType.Star)));
                grid.Columns.Add(TextColumn("الكمية", "Quantity", 85));
                grid.Columns.Add(TextColumn("السعر", "Price", 100));
                grid.Columns.Add(TextColumn("الإجمالي", "Total", 110));
                grid.ItemsSource = items.OfType<JObject>().Select(x => new { Name = First(x, "productName", "name", "title", "productId"), Quantity = First(x, "quantity", "qty"), Price = F(MoneyMath.D(x, "price")), Total = F(DAny(x, "total", "lineTotal")) }).ToList();
                body.Children.Add(grid);
            }
            if (record["items"] != null || record["number"] != null)
            {
                var invoiceExport = CreateButton("عرض / طباعة تفاصيل الفاتورة PDF", Brushes.White, new SolidColorBrush(Navy));
                invoiceExport.HorizontalAlignment = HorizontalAlignment.Stretch;
                invoiceExport.IsEnabled = _canExport;
                invoiceExport.Click += delegate { ExportArchivedInvoice(record, title); };
                body.Children.Add(invoiceExport);
            }
            SetDetailsBody(window, new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            window.ShowDialog();
        }

        private void ExportArchivedInvoice(JObject invoice, string title)
        {
            if (!_canExport || invoice == null) return;
            var headers = new List<string> { "البند", "القيمة" };
            var rows = new List<IList<string>>
            {
                new List<string> { "رقم الفاتورة", First(invoice, "number", "id") },
                new List<string> { "التاريخ", S(invoice, "date") + " " + S(invoice, "time") },
                new List<string> { "الطرف", FindAccountName(S(invoice, "partyId")) },
                new List<string> { "طريقة الدفع", PaymentLabel(S(invoice, "paymentMethod")) },
                new List<string> { "قبل الخصم والضريبة", F(DAny(invoice, "subtotal", "subTotal")) },
                new List<string> { "الخصم", F(MoneyMath.D(invoice, "discount")) },
                new List<string> { "الضريبة", F(MoneyMath.D(invoice, "tax")) },
                new List<string> { "الإجمالي", F(MoneyMath.D(invoice, "total")) },
                new List<string> { "المدفوع", F(MoneyMath.D(invoice, "paidAmount")) },
                new List<string> { "المتبقي", F(MoneyMath.D(invoice, "remainingAmount")) }
            };
            var items = invoice["items"] as JArray ?? invoice["lines"] as JArray;
            if (items != null) foreach (var item in items.OfType<JObject>()) rows.Add(new List<string> { First(item, "productName", "name", "title", "productId"), "الكمية " + First(item, "quantity", "qty") + " • السعر " + F(MoneyMath.D(item, "price")) + " • الإجمالي " + F(DAny(item, "total", "lineTotal")) });
            var subtitle = "فاتورة محفوظة للقراءة فقط • " + S(invoice, "date");
            var summary = "الإجمالي: " + F(MoneyMath.D(invoice, "total")) + " • المتبقي: " + F(MoneyMath.D(invoice, "remainingAmount"));
            PdfDocumentPreviewWindow.ShowPreview(Window.GetWindow(this), title, subtitle, summary, headers, rows, "فاتورة_أرشيف_" + First(invoice, "number", "id") + ".pdf", path =>
            {
                PdfExportService.ExportGridReport(path, First(_store, "name", "storeName"), S(_store, "address"), S(_store, "phone"), title, subtitle, summary, First(_store, "ownerName"), headers, rows, _store);
            }, _store);
        }

        private void AnnualGrid_DoubleClick(object sender, MouseButtonEventArgs e) { OpenSelectedAnnualRecord(); }
        private void AnnualGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) { }

        private void OpenSelectedAnnualRecord()
        {
            var row = _annualGrid.SelectedItem as AnnualRecordRow;
            if (row == null) return;
            var record = row.Raw;
            var window = NewDetailsWindow("تفاصيل الإغلاق السنوي", "السنة المالية " + S(record, "year") + "  •  " + S(record, "dateFrom") + " إلى " + S(record, "dateTo"));
            var body = new StackPanel { Margin = new Thickness(12) };
            var metrics = new[]
            {
                Tuple.Create("إجمالي المبيعات", MoneyMath.D(record, "grossSales")),
                Tuple.Create("مرتجعات المبيعات", MoneyMath.D(record, "salesReturns")),
                Tuple.Create("خصومات المبيعات", MoneyMath.D(record, "salesDiscounts")),
                Tuple.Create("صافي المبيعات", MoneyMath.D(record, "netSales")),
                Tuple.Create("تكلفة البضاعة المباعة", MoneyMath.D(record, "cogs")),
                Tuple.Create("أرباح المبيعات", MoneyMath.D(record, "salesProfit")),
                Tuple.Create("أرباح البرمجة والطباعة", MoneyMath.D(record, "programmingProfit")),
                Tuple.Create("أرباح الرصيد الإضافي", MoneyMath.D(record, "additionalBalanceProfit")),
                Tuple.Create("إجمالي الإيرادات", MoneyMath.D(record, "totalRevenue")),
                Tuple.Create("المصروفات التشغيلية", MoneyMath.D(record, "operatingExpenses")),
                Tuple.Create("المصروفات اليومية", MoneyMath.D(record, "dailyExpenses")),
                Tuple.Create("التسويات الجردية", MoneyMath.D(record, "inventoryAdjustments")),
                Tuple.Create("إجمالي المصروفات", MoneyMath.D(record, "totalExpenses")),
                Tuple.Create("صافي الربح / الخسارة", MoneyMath.D(record, "netProfitOrLoss")),
                Tuple.Create("قيمة المخزون", MoneyMath.D(record, "inventoryValue")),
                Tuple.Create("ديون العملاء لنا", MoneyMath.D(record, "customerReceivables")),
                Tuple.Create("مستحقات الموردين علينا", MoneyMath.D(record, "supplierPayables")),
                Tuple.Create("دفعات الموردين المقدمة", MoneyMath.D(record, "supplierAdvances")),
                Tuple.Create("الصناديق", MoneyMath.D(record, "cashboxBalance")),
                Tuple.Create("البنوك", MoneyMath.D(record, "bankBalance")),
                Tuple.Create("المحافظ", MoneyMath.D(record, "walletBalance")),
                Tuple.Create("إجمالي السيولة", MoneyMath.D(record, "totalLiquidity")),
                Tuple.Create("صافي رأس المال للسنة الجديدة", MoneyMath.D(record, "netCapital"))
            };
            var grid = CreateGrid();
            grid.Height = 360;
            grid.Columns.Add(TextColumn("البند", "Label", new DataGridLength(2, DataGridLengthUnitType.Star)));
            grid.Columns.Add(TextColumn("القيمة", "Value", 180));
            grid.ItemsSource = metrics.Select(x => new { Label = x.Item1, Value = F(x.Item2) }).ToList();
            body.Children.Add(grid);
            var carry = record["carryForwardRows"] as JArray;
            if (carry != null && carry.Count > 0)
            {
                body.Children.Add(new TextBlock { Text = "ترحيل الأرصدة الافتتاحية", FontWeight = FontWeights.Bold, FontSize = 15, Margin = new Thickness(0, 12, 0, 6) });
                var carryGrid = CreateGrid(); carryGrid.Height = 230;
                carryGrid.Columns.Add(TextColumn("الحساب", "Name", new DataGridLength(2, DataGridLengthUnitType.Star)));
                carryGrid.Columns.Add(TextColumn("رصيد البداية", "Opening", 110));
                carryGrid.Columns.Add(TextColumn("صافي الحركة", "Movement", 110));
                carryGrid.Columns.Add(TextColumn("رصيد النهاية", "Closing", 110));
                carryGrid.ItemsSource = carry.OfType<JObject>().Select(x => new { Name = S(x, "accountName"), Opening = F(MoneyMath.D(x, "openingBalance")), Movement = F(MoneyMath.D(x, "netMovement")), Closing = F(MoneyMath.D(x, "closingBalance")) }).ToList();
                body.Children.Add(carryGrid);
            }
            var export = CreateButton("تصدير تقرير الإغلاق PDF", Brushes.White, new SolidColorBrush(Navy));
            export.Margin = new Thickness(0, 10, 0, 0);
            export.IsEnabled = _canExport;
            export.Click += delegate { ExportAnnualRecord(record); };
            body.Children.Add(export);
            SetDetailsBody(window, new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            window.ShowDialog();
        }

        private void ExportAnnualRecord(JObject record)
        {
            if (!_canExport) { MessageBox.Show("لا تملك صلاحية تصدير التقرير السنوي.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            var rows = new List<IList<string>>();
            foreach (var key in new[] { "grossSales", "salesReturns", "salesDiscounts", "netSales", "cogs", "salesProfit", "programmingProfit", "additionalBalanceProfit", "totalRevenue", "operatingExpenses", "dailyExpenses", "inventoryAdjustments", "totalExpenses", "inventoryValue", "customerReceivables", "supplierPayables", "supplierAdvances", "cashboxBalance", "bankBalance", "walletBalance", "totalLiquidity", "netCapital", "netProfitOrLoss" })
                rows.Add(new List<string> { key, F(MoneyMath.D(record, key)) });
            var carry = record["carryForwardRows"] as JArray;
            if (carry != null)
                foreach (var item in carry.OfType<JObject>()) rows.Add(new List<string> { "ترحيل " + S(item, "accountName"), "افتتاحي " + F(MoneyMath.D(item, "openingBalance")) + " | حركة " + F(MoneyMath.D(item, "netMovement")) + " | ختامي " + F(MoneyMath.D(item, "closingBalance")) });
            var headers = new List<string> { "البند / الحساب", "القيمة" };
            var title = "تقرير الإغلاق السنوي " + S(record, "year");
            var subtitle = S(record, "dateFrom") + " إلى " + S(record, "dateTo") + " • أُغلق بواسطة " + First(record, "closedBy", "archivedBy");
            var summary = "صافي الربح / الخسارة: " + F(MoneyMath.D(record, "netProfitOrLoss")) + " • إجمالي السيولة: " + F(MoneyMath.D(record, "totalLiquidity"));
            PdfDocumentPreviewWindow.ShowPreview(Window.GetWindow(this), title, subtitle, summary, headers, rows, "الإغلاق_السنوي_" + S(record, "year") + ".pdf", path =>
            {
                PdfExportService.ExportGridReport(path, First(_store, "name", "storeName"), S(_store, "address"), S(_store, "phone"), title, subtitle, summary, First(_store, "ownerName"), headers, rows, _store);
            }, _store);
        }

        private void ExportArchiveTab(ArchiveTabState state)
        {
            if (!_canExport) { MessageBox.Show("لا تملك صلاحية تصدير الأرشيف السنوي.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            var rows = (state.Grid.ItemsSource as IEnumerable<AnnualArchiveRow> ?? Enumerable.Empty<AnnualArchiveRow>()).ToList();
            if (rows.Count == 0) { MessageBox.Show("لا توجد سجلات لتصديرها في هذا القسم."); return; }
            var headers = new List<string> { "الرقم / البيان", "التاريخ", "الطرف / النوع", "التصنيف / الدفع", "الإجمالي / الرصيد", "المتبقي / السجلات" };
            var pdfRows = rows.Select(x => (IList<string>)new List<string> { x.Name, x.Date, x.PartyOrType, x.MethodOrCategory, x.AmountText, x.SecondaryText }).ToList();
            var title = "الأرشيف السنوي - " + state.Title;
            var subtitle = "السنة: " + (state.Year.SelectedItem ?? "الكل") + " • سجلات للقراءة فقط";
            var summary = state.Summary.Text;
            PdfDocumentPreviewWindow.ShowPreview(Window.GetWindow(this), title, subtitle, summary, headers, pdfRows, "الأرشيف_السنوي_" + state.Index.ToString(CultureInfo.InvariantCulture) + ".pdf", path =>
            {
                PdfExportService.ExportGridReport(path, First(_store, "name", "storeName"), S(_store, "address"), S(_store, "phone"), title, subtitle, summary, First(_store, "ownerName"), headers, pdfRows, _store);
            }, _store);
        }

        private static DataGrid CreateGrid()
        {
            return new DataGrid
            {
                AutoGenerateColumns = false, CanUserAddRows = false, IsReadOnly = true, CanUserSortColumns = true,
                SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
                HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                RowHeight = 31, ColumnHeaderHeight = 34, Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(220, 227, 236)), AlternatingRowBackground = new SolidColorBrush(Color.FromRgb(247, 249, 252)),
                EnableRowVirtualization = true, EnableColumnVirtualization = true
            };
        }

        private static DataGridTextColumn TextColumn(string header, string path, double width)
        { return TextColumn(header, path, new DataGridLength(width)); }
        private static DataGridTextColumn TextColumn(string header, string path, DataGridLength width)
        { return new DataGridTextColumn { Header = header, Binding = new System.Windows.Data.Binding(path), Width = width }; }

        private static Button CreateButton(string content, Brush foreground, Brush background)
        {
            return new Button { Content = content, Foreground = foreground, Background = background, BorderThickness = new Thickness(0), Padding = new Thickness(13, 7, 13, 7), Margin = new Thickness(3), FontWeight = FontWeights.Bold, Cursor = Cursors.Hand };
        }

        private static Window NewDetailsWindow(string title, string subtitle)
        {
            var window = new Window
            {
                Title = title, Width = 980, Height = 720, MinWidth = 760, MinHeight = 540,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = FlowDirection.RightToLeft,
                FontFamily = new FontFamily("Segoe UI"), Background = new SolidColorBrush(Color.FromRgb(244, 247, 251))
            };
            var dock = new DockPanel { Margin = new Thickness(14) };
            var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            heading.Children.Add(new TextBlock { Text = title, FontSize = 21, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Navy) });
            heading.Children.Add(new TextBlock { Text = subtitle ?? String.Empty, FontSize = 11, Foreground = new SolidColorBrush(Muted), Margin = new Thickness(0, 3, 0, 0) });
            DockPanel.SetDock(heading, Dock.Top); dock.Children.Add(heading);
            window.Content = dock;
            window.Tag = dock;
            window.Loaded += delegate { try { window.Owner = Application.Current.MainWindow; } catch { } };
            return window;
        }

        private static FrameworkElement DetailField(string label, string value)
        {
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = new SolidColorBrush(Muted) });
            text.Children.Add(new TextBlock { Text = String.IsNullOrWhiteSpace(value) ? "—" : value, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Navy), TextWrapping = TextWrapping.Wrap });
            return new Border { Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Padding = new Thickness(10), Margin = new Thickness(0, 3, 0, 3), Child = text };
        }

        private static void SetDetailsBody(Window window, FrameworkElement content)
        {
            var dock = window == null ? null : window.Tag as DockPanel;
            if (dock == null) return;
            dock.Children.Add(content);
        }

        private static double DAny(JObject obj, params string[] keys)
        {
            if (obj == null || keys == null) return 0d;
            foreach (var key in keys)
            {
                if (obj[key] == null || obj[key].Type == JTokenType.Null) continue;
                return MoneyMath.D(obj, key);
            }
            return 0d;
        }

        private string FindAccountName(string id)
        { var item = _accounts.FirstOrDefault(x => S(x, "id") == id); return item == null ? "نقدي / غير محدد" : S(item, "name"); }

        private static List<JObject> CloneList(IEnumerable<JObject> source)
        { return (source ?? Enumerable.Empty<JObject>()).Where(x => x != null).Select(x => (JObject)x.DeepClone()).ToList(); }

        private static List<JObject> ParseAnnualRecords(JObject store)
        {
            var token = store == null ? null : store["annualClosings"];
            if (token == null || token.Type == JTokenType.Null) return new List<JObject>();
            if (token is JArray) return ((JArray)token).OfType<JObject>().Where(x => !MoneyMath.B(x, "isDeleted")).Select(x => (JObject)x.DeepClone()).ToList();
            if (token.Type == JTokenType.String)
            {
                try { return JArray.Parse(token.ToString()).OfType<JObject>().Where(x => !MoneyMath.B(x, "isDeleted")).Select(x => (JObject)x.DeepClone()).ToList(); }
                catch (Exception ex) { throw new InvalidOperationException("بيانات الأرشيف السنوي تالفة ولا يمكن عرضها بأمان.", ex); }
            }
            return new List<JObject>();
        }

        private static int YearOf(JObject row)
        { int year; return Int32.TryParse(S(row, "year"), NumberStyles.Integer, CultureInfo.InvariantCulture, out year) ? year : 0; }
        private static bool IsDeletedOrArchived(JObject row) { return MoneyMath.B(row, "isDeleted") || MoneyMath.B(row, "isArchived"); }
        private static bool Contains(string value, string query) { return (value ?? String.Empty).IndexOf(query ?? String.Empty, StringComparison.CurrentCultureIgnoreCase) >= 0; }
        private static string NormalizeDate(string value)
        {
            var raw = (value ?? String.Empty).Trim();
            if (raw.Length >= 10 && raw[4] == '-' && raw[7] == '-') return raw.Substring(0, 10);
            DateTime parsed;
            return DateTime.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.None, out parsed) ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : String.Empty;
        }
        private static string PaymentLabel(string value) { return value == "cash" ? "نقدي" : value == "credit" ? "آجل" : "مختلط"; }
        private static string InvoiceKindLabel(string value) { return value == "sale" ? "بيع" : value == "sale_return" ? "مرتجع بيع" : value == "purchase" ? "شراء" : value == "purchase_return" ? "مرتجع شراء" : value; }
        private static string CategoryLabel(string value) { return value == "supplier" ? "مورد" : value == "customer" ? "عميل" : value == "bank" ? "بنك" : value == "wallet" ? "محفظة" : value; }
        private static string F(double value) { return value.ToString("N2", CultureInfo.InvariantCulture); }
        private static string FormatTimestamp(double value)
        {
            if (value <= 0) return "تاريخ غير متاح";
            try { return DateTimeOffset.FromUnixTimeMilliseconds((long)value).LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); }
            catch { return "تاريخ غير متاح"; }
        }
        private static string S(JObject obj, string key)
        { return obj == null || obj[key] == null || obj[key].Type == JTokenType.Null ? String.Empty : obj[key].ToString(); }
        private static string First(JObject obj, params string[] keys)
        { foreach (var key in keys) { var value = S(obj, key); if (!String.IsNullOrWhiteSpace(value)) return value; } return String.Empty; }

        private sealed class ArchiveTabState
        {
            public int Index;
            public string Title;
            public DockPanel Root;
            public TabItem Tab;
            public TextBlock AccessNotice;
            public ComboBox Year;
            public ComboBox ExpenseFilter;
            public bool SuppressFilterEvents;
            public DatePicker From;
            public DatePicker To;
            public TextBox Search;
            public Button Export;
            public TextBlock Summary;
            public DataGrid Grid;
            public Expander Log;
            public StackPanel LogList;
        }

        private sealed class AnnualRecordRow
        {
            public JObject Raw { get; private set; }
            public string Year { get { return S(Raw, "year"); } }
            public string Period { get { return S(Raw, "dateFrom") + " إلى " + S(Raw, "dateTo"); } }
            public string ClosedBy { get { return First(Raw, "closedBy", "archivedBy"); } }
            public string NetResult { get { return F(MoneyMath.D(Raw, "netProfitOrLoss")); } }
            public string Liquidity { get { return F(MoneyMath.D(Raw, "totalLiquidity")); } }
            public string ArchivedCount { get { return (MoneyMath.D(Raw, "archivedSalesCount") + MoneyMath.D(Raw, "archivedPurchasesCount") + MoneyMath.D(Raw, "archivedCreditCount") + MoneyMath.D(Raw, "archivedExpensesCount")).ToString("N0", CultureInfo.InvariantCulture); } }
            public AnnualRecordRow(JObject raw) { Raw = raw; }
        }

        private sealed class AnnualLedgerSnapshot
        {
            public List<ArchivedLedgerRow> Rows = new List<ArchivedLedgerRow>();
            public double PeriodOpening;
            public double TotalLahu;
            public double TotalAlayh;
            public double ClosingBalance;
            public int TransactionCount;
        }

        private sealed class ArchivedLedgerRow
        {
            public string Number { get; set; }
            public string Date { get; set; }
            public string Type { get; set; }
            public string Description { get; set; }
            public string Reference { get; set; }
            public string Lahu { get; set; }
            public string Alayh { get; set; }
            public string Balance { get; set; }
            public string Status { get; set; }
            public double Debit { get; set; }
            public double Credit { get; set; }
            public double Delta { get; set; }
            public double RunningBalance { get; set; }
            public string TransactionId { get; set; }
            public string InvoiceId { get; set; }
        }

        private sealed class ArchivedInvoiceRow
        {
            public JObject Raw { get; set; }
            public string Number { get; set; }
            public string Date { get; set; }
            public string Type { get; set; }
            public string Payment { get; set; }
            public string Amount { get; set; }
            public string Remaining { get; set; }
        }

        private sealed class AnnualCombinedArchiveRow
        {
            public JObject Raw { get; set; }
            public string Date { get; set; }
            public string Type { get; set; }
            public string Description { get; set; }
            public string Lahu { get; set; }
            public string Alayh { get; set; }
            public string Balance { get; set; }
            public string Status { get; set; }
            public string Amount { get; set; }
        }

        private sealed class AnnualArchiveRow
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string Date { get; set; }
            public string Time { get; set; }
            public string PartyOrType { get; set; }
            public string MethodOrCategory { get; set; }
            public double Amount { get; set; }
            public double Remaining { get; set; }
            public string AmountText { get; set; }
            public string SecondaryText { get; set; }
            public string Kind { get; set; }
            public double OpeningBalance { get; set; }
            public double Movement { get; set; }
            public double ClosingBalance { get; set; }
            public int InvoiceCount { get; set; }
            public int TransactionCount { get; set; }
            public JObject Raw { get; set; }
        }
    }
}
