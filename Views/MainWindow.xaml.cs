using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Data;
using System.Media;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Infrastructure;
using Rashidi.Accountant.Windows.Models;
using Rashidi.Accountant.Windows.Services;
using Rashidi.Accountant.Windows.Views.Pages;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class MainWindow : Window
    {
        private readonly FirebaseSession _session;
        private readonly SessionService _sessions;
        private readonly CloudSyncService _sync;
        private readonly LocalStore _local;
        private readonly FirebaseRestClient _db;
        private readonly AccountingWorkspaceService _workspace;
        private readonly DispatcherTimer _timer;
        private string _section = "dashboard";
        private string _collection = "";
        private bool _syncing;
        private bool _syncHadWarning;
        private bool _closing;
        private bool _darkTheme;
        private bool _drawerOpen;
        private ObservableCollection<CloudRow> _rows = new ObservableCollection<CloudRow>();
        private string _activeReportKey = "sales_rep";
        private DataGrid dataGrid
        {
            get
            {
                var page = PageHost == null ? null : PageHost.Content as IWorkspaceRecordsPage;
                return page == null ? null : page.RecordsGrid;
            }
        }

        public MainWindow(FirebaseSession session, SessionService sessions, CloudSyncService sync, LocalStore local, FirebaseRestClient db)
        {
            InitializeComponent();
            _session = session; _sessions = sessions; _sync = sync; _local = local; _db = db;
            _workspace = new AccountingWorkspaceService(sync);
            txtUser.Text = (session.Name ?? session.Email) + " • " + session.RoleLabel;
            _darkTheme = String.Equals(_local.GetMeta("ui.darkTheme"), "1", StringComparison.Ordinal);
            _sync.SyncCompleted += Sync_SyncCompleted;
            _sync.SyncError += Sync_SyncError;
            _sync.SyncWarning += Sync_SyncWarning;
            if (_session.IsLocal) { txtCloudStatus.Text = "● وضع محلي"; txtCloudStatus.Foreground = Brushes.DarkGoldenrod; btnSyncNow.Visibility = Visibility.Collapsed; }
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _timer.Tick += async (s, e) => await TrySyncAsync(false);
            PreviewKeyDown += MainWindow_PreviewKeyDown;
            Navigate("dashboard");
            ApplyCurrentTheme();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (_session.IsLocal)
            {
                try { _workspace.EnsureDefaultStructures(); }
                catch (Exception ex) { ShowSyncError("تعذر تهيئة البيانات الافتراضية المحلية: " + ex.Message); }
                txtPending.Text = "قاعدة تجربة SQLite مستقلة • لا اتصال سحابي • لا جهاز مسجل";
                txtStoreName.Text = "محاسب الراشدي • وضع التجربة المحلي";
                await LoadDashboardAsync();
                return;
            }
            await LoadDashboardAsync();
            await TrySyncAsync(true);
            _timer.Start();
        }
        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _closing = true; _timer.Stop();
        }
        private async Task TrySyncAsync(bool showErrors)
        {
            if (_syncing || _closing || _session.IsLocal) return;
            _syncing = true;
            try
            {
                _syncHadWarning = false;
                txtCloudStatus.Text = "● جارٍ المزامنة"; txtCloudStatus.Foreground = Brushes.DarkGoldenrod;
                await _sync.SyncNowAsync(_session);
                if (_session.IsOwner && !_session.IsSubUser)
                {
                    // Seed only when both structural collections are genuinely empty (a new room).
                    _workspace.EnsureDefaultStructures();
                }
                if (_syncHadWarning)
                {
                    txtCloudStatus.Text = "● متصل جزئياً"; txtCloudStatus.Foreground = Brushes.Crimson;
                    syncErrorBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    txtCloudStatus.Text = "● متصل"; txtCloudStatus.Foreground = new SolidColorBrush(Color.FromRgb(5, 150, 105));
                    syncErrorBanner.Visibility = Visibility.Collapsed;
                }
                txtPending.Text = _sync.PendingCount > 0 ? "تغييرات معلقة: " + _sync.PendingCount : "آخر تحديث: " + DateTime.Now.ToString("HH:mm");
                if (_section == "dashboard") await LoadDashboardAsync();
                else if (_section == "statistics") await LoadStatisticsAsync();
                else LoadRows();
            }
            catch (Exception ex)
            {
                txtCloudStatus.Text = "● غير متصل"; txtCloudStatus.Foreground = new SolidColorBrush(Color.FromRgb(225, 29, 72));
                txtPending.Text = "محلي • معلّق " + _sync.PendingCount;
                ShowSyncError(ex.GetBaseException() == null ? ex.Message : ex.GetBaseException().Message);
                if (showErrors) txtSectionSubtitle.Text = "تعذر الاتصال بالسحابة: " + ex.Message;
            }
            finally { _syncing = false; }
        }
        private void Sync_SyncCompleted(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_syncHadWarning)
                {
                    txtCloudStatus.Text = "● متصل جزئياً"; txtCloudStatus.Foreground = Brushes.Crimson;
                    syncErrorBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    txtCloudStatus.Text = "● متصل"; txtCloudStatus.Foreground = new SolidColorBrush(Color.FromRgb(5, 150, 105));
                    syncErrorBanner.Visibility = Visibility.Collapsed;
                }
                txtPending.Text = _sync.PendingCount > 0 ? "تغييرات معلقة: " + _sync.PendingCount : "مزامن";
            }));
        }
        private void Sync_SyncError(string message)
        {
            Dispatcher.BeginInvoke(new Action(() => ShowSyncError(message)));
        }
        private void Sync_SyncWarning(string message)
        {
            _syncHadWarning = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                txtCloudStatus.Text = "● متصل جزئياً"; txtCloudStatus.Foreground = Brushes.Crimson;
                txtSyncError.Text = message;
                syncErrorBanner.Visibility = Visibility.Visible;
                txtPending.Text = "تم تجاوز مجموعة اختيارية؛ بقية المزامنة مستمرة.";
            }));
        }
        private void ShowSyncError(string message)
        {
            txtCloudStatus.Text = "● خطأ مزامنة";
            txtCloudStatus.Foreground = Brushes.Crimson;
            txtSyncError.Text = String.IsNullOrWhiteSpace(message) ? "سبب الخطأ غير محدد." : message;
            syncErrorBanner.Visibility = Visibility.Visible;
        }

        private void TopTab_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var key = button == null ? "dashboard" : button.Tag == null ? "dashboard" : button.Tag.ToString();
            string section;
            switch (key)
            {
                case "accounts": section = "accounts"; break;
                case "invoices": section = "sales"; break;
                case "statistics": section = "statistics"; break;
                case "stockAdjustment": section = "stockAdjustment"; break;
                case "services": section = "serviceOrders"; break;
                case "printing": section = "printingCopyRecordsV31"; break;
                default: section = "dashboard"; break;
            }
            Navigate(section);
            CloseDrawer();
        }

        private void UpdateTopNavigation(string section)
        {
            var key = "dashboard";
            if (section == "accounts" || section == "warehouses") key = "accounts";
            else if (section == "sales" || section == "wholesale" || section == "purchases" || section == "returns" || section == "quotations") key = "invoices";
            else if (section == "reports" || section == "statistics" || section == "annualClosings") key = "statistics";
            else if (section == "stockAdjustment" || section == "products") key = "stockAdjustment";
            else if (section == "serviceOrders") key = "services";
            else if (section == "printingCopyRecordsV31") key = "printing";
            else if (section == "transactions" || section == "dailyJournalEntries" || section == "dailyClosings") key = "dashboard";
            SetTabButton(btnTabDashboard, key == "dashboard");
            SetTabButton(btnTabAccounts, key == "accounts");
            SetTabButton(btnTabInvoices, key == "invoices");
            SetTabButton(btnTabStatistics, key == "statistics");
            SetTabButton(btnTabStockAdjustment, key == "stockAdjustment");
            SetTabButton(btnTabServices, key == "services");
            SetTabButton(btnTabPrinting, key == "printing");
        }

        private static void SetTabButton(Button button, bool active)
        {
            if (button == null) return;
            button.Background = active ? new SolidColorBrush(Color.FromRgb(15, 23, 42)) : Brushes.Transparent;
            button.Foreground = active ? new SolidColorBrush(Color.FromRgb(251, 191, 36)) : new SolidColorBrush(Color.FromRgb(71, 85, 105));
            button.FontWeight = active ? FontWeights.Bold : FontWeights.SemiBold;
        }

        private void ToggleDrawer_Click(object sender, RoutedEventArgs e)
        {
            if (_drawerOpen) { CloseDrawer(); return; }
            _drawerOpen = true;
            drawerLayer.Visibility = Visibility.Visible;
            var translate = new TranslateTransform(310, 0);
            drawerPanel.RenderTransform = translate;
            translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(310, 0, TimeSpan.FromMilliseconds(170)));
        }

        private void CloseDrawer_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            CloseDrawer();
        }

        private void CloseDrawer()
        {
            if (!_drawerOpen || drawerLayer == null) { if (drawerLayer != null) drawerLayer.Visibility = Visibility.Collapsed; return; }
            _drawerOpen = false;
            var translate = drawerPanel == null ? null : drawerPanel.RenderTransform as TranslateTransform;
            if (translate == null) { drawerLayer.Visibility = Visibility.Collapsed; return; }
            var animation = new DoubleAnimation(translate.X, 310, TimeSpan.FromMilliseconds(150));
            animation.Completed += (s, e) => drawerLayer.Visibility = Visibility.Collapsed;
            translate.BeginAnimation(TranslateTransform.XProperty, animation);
        }

        private async void SyncRetry_Click(object sender, RoutedEventArgs e)
        {
            await TrySyncAsync(true);
        }

        private void ThemeToggle_Click(object sender, RoutedEventArgs e)
        {
            _darkTheme = !_darkTheme;
            _local.SetMeta("ui.darkTheme", _darkTheme ? "1" : "0");
            ApplyCurrentTheme();
        }

        private void ApplyCurrentTheme()
        {
            if (rootGrid == null) return;
            rootGrid.Background = _darkTheme ? new SolidColorBrush(Color.FromRgb(11, 18, 32)) : new SolidColorBrush(Color.FromRgb(241, 245, 249));
            ApplyThemeRecursive(rootGrid);
            if (btnTheme != null) btnTheme.Content = _darkTheme ? "☀ الوضع النهاري" : "◐ الوضع الليلي";
            if (_darkTheme && PageHost != null) ApplyThemeRecursive(PageHost);
        }

        private void ApplyThemeRecursive(DependencyObject parent, bool insideDrawer = false)
        {
            if (parent == null) return;
            // The drawer uses a permanent navy surface, so preserve its white/gray text in both themes.
            insideDrawer = insideDrawer || Object.ReferenceEquals(parent, drawerPanel);
            var border = parent as Border;
            if (border != null && !insideDrawer && (IsBrush(border.Background, "#FFFFFFFF") || IsBrush(border.Background, "#FF1E293B")))
            {
                border.Background = _darkTheme ? new SolidColorBrush(Color.FromRgb(30, 41, 59)) : Brushes.White;
                border.BorderBrush = _darkTheme ? new SolidColorBrush(Color.FromRgb(51, 65, 85)) : new SolidColorBrush(Color.FromRgb(226, 232, 240));
            }
            var text = parent as TextBlock;
            if (text != null && !insideDrawer)
            {
                if (IsBrush(text.Foreground, "#FF0F172A") || IsBrush(text.Foreground, "#FFFFFFFF")) text.Foreground = _darkTheme ? Brushes.White : new SolidColorBrush(Color.FromRgb(15, 23, 42));
                else if (IsBrush(text.Foreground, "#FF475569") || IsBrush(text.Foreground, "#FF64748B") || IsBrush(text.Foreground, "#FFCBD5E1")) text.Foreground = _darkTheme ? new SolidColorBrush(Color.FromRgb(203, 213, 225)) : new SolidColorBrush(Color.FromRgb(71, 85, 105));
            }
            var grid = parent as DataGrid;
            if (grid != null)
            {
                grid.Background = _darkTheme ? new SolidColorBrush(Color.FromRgb(30, 41, 59)) : Brushes.White;
                grid.Foreground = _darkTheme ? Brushes.White : new SolidColorBrush(Color.FromRgb(15, 23, 42));
                grid.RowBackground = _darkTheme ? new SolidColorBrush(Color.FromRgb(30, 41, 59)) : Brushes.White;
                grid.AlternatingRowBackground = _darkTheme ? new SolidColorBrush(Color.FromRgb(15, 23, 42)) : new SolidColorBrush(Color.FromRgb(248, 250, 252));
            }
            int count;
            try { count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); }
            catch { return; }
            for (var i = 0; i < count; i++) ApplyThemeRecursive(System.Windows.Media.VisualTreeHelper.GetChild(parent, i), insideDrawer);
        }

        private static bool IsBrush(Brush brush, string color)
        {
            var solid = brush as SolidColorBrush;
            return solid != null && String.Equals(solid.Color.ToString(), color, StringComparison.OrdinalIgnoreCase);
        }


        private void Navigate_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            Navigate(button?.Tag?.ToString() ?? "dashboard");
            CloseDrawer();
        }
        private void QuickNavigate_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button; Navigate(button?.Tag?.ToString() ?? "dashboard");
        }
        private void QuickNew_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var target = button == null || button.Tag == null ? "dashboard" : button.Tag.ToString();
            Navigate(target);
            if (btnNew.IsEnabled) New_Click(this, new RoutedEventArgs());
        }
        private void Navigate(string section)
        {
            _section = section ?? "dashboard";
            txtSearch.Text = ""; txtDateFrom.Text = ""; txtDateTo.Text = "";
            if (cmbTypeFilter != null) cmbTypeFilter.SelectedIndex = 0;
            UpdateTopNavigation(_section);
            invoiceSubTabs.Visibility = Visibility.Collapsed; // Invoice tabs are owned by InvoicesView.
            DashboardPanel.Visibility = Visibility.Collapsed;
            StatisticsPanel.Visibility = Visibility.Collapsed;
            DataPanel.Visibility = Visibility.Visible;
            var specializedPage = _section == "dashboard" || _section == "statistics" || _section == "aiAssistant" || _section == "systemStatus" || _section == "settings" || _section == "reports" || _section == "serviceOrders" || _section == "printingCopyRecordsV31";
            WorkspaceToolbar.Visibility = specializedPage ? Visibility.Collapsed : Visibility.Visible;
            WorkspaceFilters.Visibility = specializedPage ? Visibility.Collapsed : Visibility.Visible;

            switch (_section)
            {
                case "dashboard": _collection = ""; _sectionTitle("الرئيسية", "الوصول السريع إلى الأقسام"); break;
                case "statistics": _collection = ""; _sectionTitle("الإحصائيات اليومية", "المؤشرات اليومية والفترة"); break;
                case "sales": _collection = "invoices"; _sectionTitle("فواتير البيع", "فواتير البيع بالتجزئة"); break;
                case "wholesale": _collection = "invoices"; _sectionTitle("فواتير الجملة", "فواتير البيع بالجملة"); break;
                case "purchases": _collection = "invoices"; _sectionTitle("فواتير الشراء", "فواتير الشراء والتوريد"); break;
                case "returns": _collection = "invoices"; _sectionTitle("المرتجعات", "مرتجعات البيع والشراء المتاحة في المحرك"); break;
                case "quotations": _collection = "quotations"; _sectionTitle("عروض الأسعار", "عروض الأسعار لا ترحّل مخزوناً قبل التحويل"); break;
                case "invoices": _collection = "invoices"; _sectionTitle("الفواتير", "البيع والجملة والشراء والمرتجعات والعروض"); break;
                case "accounts": _collection = "accounts"; _sectionTitle("الحسابات المالية", "الفئات المالية والأرصدة من القيود"); break;
                case "products": _collection = "products"; _sectionTitle("المنتجات والمخزون", "الأصناف والباركود والكميات والأسعار"); break;
                case "stockAdjustment": _collection = "products"; _sectionTitle("التسوية الجردية", "التسويات المخزنية السابقة والجديدة"); break;
                case "warehouses": _collection = "warehouses"; _sectionTitle("المخازن", "المخازن المعرّفة في غرفة المحل"); break;
                case "transactions": _collection = "transactions"; _sectionTitle("القيود والحركات المزدوجة", "حركات دفتر الأستاذ"); break;
                case "dailyJournalEntries": _collection = "dailyJournalEntries"; _sectionTitle("دفتر اليومية", "تذكيرات والتزامات يومية"); break;
                case "dailyClosings": _collection = "dailyClosings"; _sectionTitle("الإقفالات اليومية", "سجلات الإقفال اليومية"); break;
                case "serviceOrders": _collection = "serviceOrders"; _sectionTitle("طلبات البرمجة والصيانة", "سجلات طلبات الخدمة"); break;
                case "printingCopyRecordsV31": _collection = "printingCopyRecordsV31"; _sectionTitle("الطباعة والتصوير", "سجلات عمليات الطباعة والتصوير"); break;
                case "users": _collection = "users"; _sectionTitle("المستخدمون والصلاحيات", "مستخدمو الغرفة السحابية"); break;
                case "devices": _collection = "devices"; _sectionTitle("الأجهزة المتصلة", "الأجهزة المسجلة في الغرفة السحابية"); break;
                case "auditLogs": _collection = "auditLogs"; _sectionTitle("سجل التدقيق", "العمليات الإدارية المسجلة"); break;
                case "annualClosings": _collection = "annualClosings"; _sectionTitle("الأرشيف السنوي", "سجلات الإقفال السنوي"); break;
                case "settings": _collection = "store"; _sectionTitle("الإعدادات", "إعدادات المحل والحساب المحلي"); break;
                case "reports": _collection = "transactions"; _sectionTitle("التقارير", "18 تقريراً مالياً ومخزنياً — يحتاج المحرك التحليلي المطابق إلى استكمال"); break;
                case "aiAssistant": _collection = ""; _sectionTitle("المساعد الذكي", "واجهة المحادثة؛ موصلات المزود غير مفعّلة بعد"); break;
                case "systemStatus": _collection = ""; _sectionTitle("الحالة والمعلومات", "حالة SQLite والمزامنة والجهاز"); break;
                default: _collection = "products"; _sectionTitle("البيانات", _collection); break;
            }

            var page = CreateWorkspacePage(_section);
            PageHost.Content = page;
            if (_darkTheme) ApplyThemeRecursive(PageHost);
            var pageWithGrid = page as IWorkspaceRecordsPage;
            if (pageWithGrid != null && pageWithGrid.RecordsGrid != null)
            {
                pageWithGrid.RecordsGrid.ItemsSource = _rows;
                pageWithGrid.RecordsGrid.SelectionChanged += DataGrid_SelectionChanged;
                pageWithGrid.RecordsGrid.MouseDoubleClick += DataGrid_DoubleClick;
            }
            WirePageEvents(page);
            if (_collection.Length > 0) LoadRows();
            if (page is DashboardView) LoadDashboardAsync();
            else if (page is StatisticsView) LoadStatisticsAsync();
            else if (page is StatusView) UpdateStatusPage((StatusView)page);

            var invoiceCreate = _section == "sales" ? HasPermission("create_sales") || HasPermission("edit_delete_sales") :
                _section == "wholesale" ? HasPermission("manage_wholesale_sales") || HasPermission("create_sales") :
                _section == "purchases" ? HasPermission("create_purchases") || HasPermission("edit_delete_purchases") :
                _section == "returns" ? HasPermission("manage_returns") : false;
            var canCreateQuotation = _section == "quotations" && (HasPermission("create_sales") || HasPermission("edit_delete_sales"));
            var canCreateAccount = _section == "accounts" && HasPermission("manage_accounts");
            var canManageJournal = _section == "dailyJournalEntries" && HasPermission("manage_daily_journal");
            btnNew.IsEnabled = (_collection == "products" && _section == "products" && HasPermission("manage_products")) || (_collection == "invoices" && invoiceCreate) || canCreateQuotation || canCreateAccount || canManageJournal;
            btnNew.Content = _section == "wholesale" ? "فاتورة جملة جديدة" : _collection == "invoices" ? "فاتورة جديدة" : _collection == "quotations" ? "عرض سعر جديد" : _collection == "accounts" ? "حساب جديد" : _collection == "dailyJournalEntries" ? "قيد يومية جديد" : "إضافة صنف جديد";
            btnVoucher.Visibility = _section == "accounts" ? Visibility.Visible : Visibility.Collapsed;
            btnStockAdjust.Visibility = (_section == "products" || _section == "stockAdjustment") && HasPermission("stock_adjustment") ? Visibility.Visible : Visibility.Collapsed;
            btnSettleJournal.Visibility = _section == "dailyJournalEntries" && HasPermission("manage_daily_journal") ? Visibility.Visible : Visibility.Collapsed;
            btnArchiveJournal.Visibility = _section == "dailyJournalEntries" && HasPermission("manage_daily_journal") ? Visibility.Visible : Visibility.Collapsed;
            btnKickDevice.Visibility = !_session.IsLocal && _section == "devices" && _session.IsOwner && !_session.IsSubUser ? Visibility.Visible : Visibility.Collapsed;
            btnArchiveClosing.Visibility = _section == "dailyClosings" && HasPermission("manage_daily_closing") ? Visibility.Visible : Visibility.Collapsed;
            btnDeleteClosing.Visibility = _section == "dailyClosings" && HasPermission("manage_daily_closing") ? Visibility.Visible : Visibility.Collapsed;
            btnVoucher.IsEnabled = _section == "accounts" && HasPermission("add_payments");
            var ownerSecurityVisible = !_session.IsLocal && _section == "settings" && _session.IsOwner && !_session.IsSubUser;
            btnWipe.Visibility = ownerSecurityVisible ? Visibility.Visible : Visibility.Collapsed;
            btnDeleteOwner.Visibility = ownerSecurityVisible ? Visibility.Visible : Visibility.Collapsed;
            btnEdit.IsEnabled = dataGrid != null && dataGrid.Items.Count > 0;
            btnDelete.IsEnabled = false;
            if (_collection == "dailyJournalEntries") txtSectionSubtitle.Text = "دفتر ملاحظات وتذكيرات مستقل؛ لا ينشئ التسديد قيداً مالياً حسب نموذج Android.";
            if (_collection == "quotations") txtSectionSubtitle.Text = "عروض الأسعار لا تؤثر على المخزون أو الحسابات قبل التحويل.";
            if (_collection == "invoices") txtSectionSubtitle.Text = "ترحيل الفاتورة عبر محرك الفوترة والمخزون والقيود المتاحة.";
        }

        private UserControl CreateWorkspacePage(string section)
        {
            switch (section)
            {
                case "dashboard": return new DashboardView();
                case "statistics": return new StatisticsView();
                case "accounts": return new AccountsView();
                case "sales": case "wholesale": case "purchases": case "returns": case "quotations": case "invoices": return new InvoicesView();
                case "products": case "warehouses": return new ProductsView();
                case "stockAdjustment": return new StockAdjustmentView();
                case "transactions": case "dailyJournalEntries": case "dailyClosings": return new JournalView();
                case "serviceOrders": return new ServiceOrdersView();
                case "printingCopyRecordsV31": return new PrintingCopyingView();
                case "reports": return new ReportsView();
                case "settings": return new SettingsView();
                case "aiAssistant": return new AIHubView();
                case "systemStatus": case "users": case "devices": case "auditLogs": case "annualClosings": return new StatusView();
                default: return new StatusView();
            }
        }

        private void WirePageEvents(UserControl page)
        {
            var accounts = page as AccountsView;
            if (accounts != null)
            {
                accounts.CategorySelected += tag =>
                {
                    foreach (var item in cmbTypeFilter.Items.OfType<ComboBoxItem>())
                        if (String.Equals(item.Tag == null ? "all" : item.Tag.ToString(), tag, StringComparison.OrdinalIgnoreCase)) { cmbTypeFilter.SelectedItem = item; break; }
                    if (String.Equals(tag, "all", StringComparison.OrdinalIgnoreCase)) cmbTypeFilter.SelectedIndex = 0;
                    LoadRows();
                };
                accounts.CreateAccountRequested += (s, e) => { if (btnNew.IsEnabled) New_Click(this, new RoutedEventArgs()); };
            }
            var invoices = page as InvoicesView;
            if (invoices != null) invoices.SectionSelected += Navigate;
            var products = page as ProductsView;
            if (products != null)
            {
                products.CreateProductRequested += (s, e) => { if (btnNew.IsEnabled) New_Click(this, new RoutedEventArgs()); };
                products.ManageWarehousesRequested += (s, e) => Navigate("warehouses");
                products.MovementRequested += (s, e) => MessageBox.Show("سجل حركة الصنف التفصيلي لم ينقل بالكامل بعد. يمكن فتح بيانات الصنف الحالية بالنقر المزدوج.", "حركة الصنف", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            var adjustment = page as StockAdjustmentView;
            if (adjustment != null) adjustment.NewAdjustmentRequested += (s, e) => StockAdjust_Click(this, new RoutedEventArgs());
            var journal = page as JournalView;
            if (journal != null) journal.SectionSelected += Navigate;
            var report = page as ReportsView;
            if (report != null) report.ReportSelected += key => { _activeReportKey = key; txtSectionSubtitle.Text = "التقرير المحدد: " + key + ". محرك الحساب التفصيلي لم يكتمل نقله من Android."; };
            var settings = page as SettingsView;
            if (settings != null)
            {
                var store = ReadStore();
                settings.SetStoreValues(store["name"]?.ToString(), store["ownerName"]?.ToString(), store["currency"]?.ToString(), MoneyMath.B(store, "taxEnabled"), store["taxRate"]?.ToString() ?? "0", MoneyMath.B(store, "isTaxInclusive"));
                settings.SetDarkTheme(_darkTheme);
                settings.SectionSelected += section => settings.ShowSectionNotice(section);
                settings.SaveRequested += (s, e) => SaveSettings(settings);
                settings.PinRequested += (s, e) => ChangePin_Click();
                settings.LockRequested += (s, e) => LockApp_Click(this, new RoutedEventArgs());
            }
            var ai = page as AIHubView;
            if (ai != null) ai.PromptSubmitted += prompt => MessageBox.Show("واجهة المساعد جاهزة، لكن موصلات Gemini / OpenRouter / Groq وسياق البيانات الآمن غير مفعلة في مشروع Windows الحالي. لم يتم إرسال سؤالك إلى أي جهة خارجية.", "المساعد الذكي غير متصل", MessageBoxButton.OK, MessageBoxImage.Information);
            var status = page as StatusView;
            if (status != null)
            {
                status.NavigateSettings = () => Navigate("settings");
                status.SyncRequested += (s, e) => TrySyncAsync(true);
                status.PinRequested += (s, e) => ChangePin_Click();
                status.LockRequested += (s, e) => LockApp_Click(this, new RoutedEventArgs());
            }
            var dashboard = page as DashboardView;
            if (dashboard != null)
            {
                dashboard.NavigateRequested += Navigate;
                dashboard.NewRequested += target => { Navigate(target); if (btnNew.IsEnabled) New_Click(this, new RoutedEventArgs()); };
            }
        }

        private void UpdateStatusPage(StatusView view)
        {
            if (view == null) return;
            var cloud = _session.IsLocal ? "محلي • لا اتصال سحابي" : "سحابي • " + (_sync.IsOnline ? "متصل" : "غير متصل");
            var device = _sessions == null ? "غير مسجل في السحابة" : _sessions.CurrentDeviceId;
            var total = new[] { "accounts", "products", "invoices", "transactions", "warehouses", "quotations", "dailyJournalEntries", "dailyClosings" }.Sum(c => _sync.GetCollection(c).Count);
            view.SetStatus(cloud + " • الغرفة: " + (_session.OwnerRoomKey ?? "local_trial"), device, total + " سجل • " + _sync.PendingCount + " معلق");
        }

        private void SaveSettings(SettingsView view)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(view.StoreName)) throw new InvalidOperationException("اسم المحل إلزامي.");
                double taxRate;
                if (!Double.TryParse(view.TaxRate, NumberStyles.Any, CultureInfo.InvariantCulture, out taxRate) || taxRate < 0 || taxRate > 100) throw new InvalidOperationException("نسبة الضريبة يجب أن تكون بين 0 و100.");
                var patch = new JObject { ["name"] = view.StoreName.Trim(), ["ownerName"] = (view.OwnerName ?? "").Trim(), ["currency"] = String.IsNullOrWhiteSpace(view.Currency) ? "YER" : view.Currency.Trim(), ["taxEnabled"] = view.TaxEnabled, ["taxRate"] = taxRate, ["isTaxInclusive"] = view.TaxInclusive, ["storeUpdatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                _sync.QueueStorePatch(patch);
                if (view.DarkTheme != _darkTheme)
                {
                    _darkTheme = view.DarkTheme;
                    _local.SetMeta("ui.darkTheme", _darkTheme ? "1" : "0");
                    ApplyCurrentTheme();
                }
                view.SetStatus("تم حفظ الإعدادات محلياً وإضافتها إلى طابور المزامنة.");
            }
            catch (Exception ex) { view.SetStatus("تعذر حفظ الإعدادات: " + ex.Message); }
        }

        public void NavigateFromHostedView(string section) { Navigate(section); }

        private bool HasPermission(string key)
        {
            if (_session.IsOwner && !_session.IsSubUser) return true;
            return _session.Permissions != null && _session.Permissions.ContainsKey(key) && _session.Permissions[key];
        }
        private void _sectionTitle(string title, string subtitle) { txtSectionTitle.Text = title; txtSectionSubtitle.Text = subtitle; }

        private Task LoadDashboardAsync()
        {
            DashboardPanel.Visibility = Visibility.Collapsed; StatisticsPanel.Visibility = Visibility.Collapsed; DataPanel.Visibility = Visibility.Visible;
            WorkspaceToolbar.Visibility = Visibility.Collapsed; WorkspaceFilters.Visibility = Visibility.Collapsed;
            try
            {
                var store = ReadStore();
                txtStoreName.Text = String.IsNullOrWhiteSpace(store["name"]?.ToString()) ? "محاسب الراشدي" : store["name"].ToString();
                if (txtUser != null) txtUser.Text = String.IsNullOrWhiteSpace(_session.Name) ? "المستخدم" : _session.Name + " • " + _session.RoleLabel;
                var accounts = ReadObjects("accounts").Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")).ToList();
                var activeAccounts = accounts.Count(a => a["active"] == null || MoneyMath.B(a, "active"));
                var transactions = ReadObjects("transactions").ToList();
                var balances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, transactions);
                Func<string, double> sumCategory = category => accounts.Where(a => a["category"]?.ToString() == category).Sum(a => { double value; return balances.TryGetValue(a["id"]?.ToString() ?? "", out value) ? value : 0d; });
                var today = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var invoices = ReadObjects("invoices").Where(i => i["date"]?.ToString() == today && !MoneyMath.B(i, "isDeleted") && !MoneyMath.B(i, "isArchived")).ToList();
                var saleInvoices = invoices.Where(i => i["kind"]?.ToString() == "sale" && !MoneyMath.B(i, "isWholesaleSaleV31")).ToList();
                var purchaseInvoices = invoices.Where(i => i["kind"]?.ToString() == "purchase").ToList();
                var products = ReadObjects("products").Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived")).ToList();
                var availableProducts = products.Count(p => MoneyMath.D(p, "currentQty") > 0);
                var lowStock = products.Count(p => MoneyMath.D(p, "currentQty") <= (p["minimumStock"] != null ? MoneyMath.D(p, "minimumStock") : MoneyMath.D(p, "minStock")));
                var pendingJournal = ReadObjects("dailyJournalEntries").Count(j => !MoneyMath.B(j, "isPaid") && !MoneyMath.B(j, "isArchived") && !MoneyMath.B(j, "isDeleted"));
                var closingToday = ReadObjects("dailyClosings").Any(c => c["date"]?.ToString() == today && !MoneyMath.B(c, "isDeleted"));
                var liquidity = sumCategory("cashbox") + sumCategory("bank") + sumCategory("wallet");
                var dashboard = PageHost.Content as DashboardView;
                if (dashboard != null)
                    dashboard.SetMetrics("الحسابات النشطة: " + activeAccounts + " • السيولة: " + F(liquidity),
                        "فواتير اليوم: " + saleInvoices.Count + " • الإجمالي: " + F(saleInvoices.Sum(i => MoneyMath.D(i, "total"))),
                        "فواتير اليوم: " + purchaseInvoices.Count + " • الإجمالي: " + F(purchaseInvoices.Sum(i => MoneyMath.D(i, "total"))),
                        "الأصناف المتوفرة: " + availableProducts + " • الناقصة: " + lowStock,
                        "قيود معلقة: " + pendingJournal + " • الإغلاق اليومي: " + (closingToday ? "مغلق" : "غير مغلق"));
            }
            catch (Exception ex) { txtPending.Text = "تعذر قراءة مؤشرات الرئيسية: " + ex.Message; }
            return Task.FromResult(0);
        }

        private Task LoadStatisticsAsync()
        {
            StatisticsPanel.Visibility = Visibility.Collapsed;
            DashboardPanel.Visibility = Visibility.Collapsed;
            DataPanel.Visibility = Visibility.Visible;
            WorkspaceToolbar.Visibility = Visibility.Collapsed; WorkspaceFilters.Visibility = Visibility.Collapsed;
            try
            {
                var accounts = ReadObjects("accounts").ToList();
                var invoices = ReadObjects("invoices").ToList();
                var products = ReadObjects("products").ToList();
                var transactions = ReadObjects("transactions").ToList();
                var balances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, transactions);
                Func<string, double> sumCategory = cat => accounts.Where(a => a["category"]?.ToString() == cat && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")).Sum(a => { double v; return balances.TryGetValue(a["id"]?.ToString() ?? "", out v) ? v : 0d; });
                var today = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var dayInv = invoices.Where(i => i["date"]?.ToString() == today && !MoneyMath.B(i, "isDeleted") && !MoneyMath.B(i, "isArchived")).ToList();
                var sales = dayInv.Where(i => i["kind"]?.ToString() == "sale").Sum(i => MoneyMath.D(i, "total"));
                var purchases = dayInv.Where(i => i["kind"]?.ToString() == "purchase").Sum(i => MoneyMath.D(i, "total"));
                var expenses = transactions.Where(t => t["date"]?.ToString() == today && (t["type"]?.ToString() == "expense" || t["type"]?.ToString() == "daily_expense") && !MoneyMath.B(t, "isDeleted")).Sum(t => MoneyMath.D(t, "amount"));
                var customerDebt = accounts.Where(a => a["category"]?.ToString() == "customer").Sum(a => { double v; balances.TryGetValue(a["id"]?.ToString() ?? "", out v); return Math.Max(0d, -v); });
                var supplierDue = accounts.Where(a => a["category"]?.ToString() == "supplier").Sum(a => { double v; balances.TryGetValue(a["id"]?.ToString() ?? "", out v); return Math.Max(0d, v); });
                var store = ReadStore();
                var inventoryValue = products.Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") && !MoneyMath.B(p, "isComposite"))
                    .Sum(p => MoneyMath.D(p, "currentQty") * DoubleEntryAndBalanceEngine.ResolveProductUnitCost(p, store));
                var todayProfit = dayInv.Where(i => i["kind"]?.ToString() == "sale").Sum(i => MoneyMath.D(i, "grossProfit"));
                var liquidity = sumCategory("cashbox") + sumCategory("bank") + sumCategory("wallet");
                metricsList.ItemsSource = new List<MetricItem> {
                    new MetricItem("النقدية والبنوك والمحافظ", F(liquidity), "الأرصدة الحالية للصناديق والبنوك والمحافظ"),
                    new MetricItem("مبيعات اليوم", F(sales), today),
                    new MetricItem("مشتريات اليوم", F(purchases), today),
                    new MetricItem("مصروفات اليوم", F(expenses), "من المعاملات المسجلة بتاريخ اليوم"),
                    new MetricItem("ربح فواتير البيع اليوم", F(todayProfit), "حقل grossProfit في الفواتير المحفوظة"),
                    new MetricItem("ديون العملاء", F(customerDebt), "من أرصدة قيود الحسابات"),
                    new MetricItem("مستحقات الموردين", F(supplierDue), "من أرصدة قيود الحسابات"),
                    new MetricItem("قيمة المخزون بالتكلفة", F(inventoryValue), "الكمية الحالية × تكلفة الوحدة"),
                    new MetricItem("رأس المال", F(sumCategory("capital")), "أرصدة فئة رأس المال")
                };
                var recap = SmartRecapEngine.Build(new JArray(invoices), true, DateTime.Today);
                txtSmartRecap.Text = "الفترة: " + recap.From.ToString("yyyy-MM-dd") + " إلى " + recap.To.ToString("yyyy-MM-dd") + " • المبيعات " + F(recap.Sales) + " • المشتريات " + F(recap.Purchases) + " • هامش المبيعات قبل المصاريف " + F(recap.GrossMargin) + " • عدد الفواتير " + recap.InvoiceCount + ". ملخص مبسط وليس بديلاً عن الملخص الذكي الأسبوعي/الشهري المرجعي.";
                var statsView = PageHost.Content as StatisticsView;
                if (statsView != null)
                {
                    statsView.SetMetrics(F(sales), F(todayProfit), F(purchases), F(expenses), "العملاء المدينون " + F(customerDebt) + " • مستحقات الموردين " + F(supplierDue) + " • سيولة " + F(liquidity) + " • تكلفة المخزون " + F(inventoryValue) + " • " + txtSmartRecap.Text);
                    statsView.RecordsGrid.ItemsSource = new List<CloudRow> {
                        new CloudRow { Name = "النقدية والبنوك والمحافظ", Total = F(liquidity), Status = "أرصدة حالية" },
                        new CloudRow { Name = "ديون العملاء", Total = F(customerDebt), Status = "أرصدة مدينة" },
                        new CloudRow { Name = "مستحقات الموردين", Total = F(supplierDue), Status = "أرصدة دائنة" },
                        new CloudRow { Name = "قيمة المخزون بالتكلفة", Total = F(inventoryValue), Status = "قيمة دفترية" },
                        new CloudRow { Name = "رأس المال", Total = F(sumCategory("capital")), Status = "رصيد حسابات رأس المال" }
                    };
                }
            }
            catch (Exception ex)
            {
                metricsList.ItemsSource = new List<MetricItem>();
                txtSmartRecap.Text = "تعذر حساب مؤشرات اليوم من البيانات الحالية: " + ex.Message;
                var statsView = PageHost.Content as StatisticsView;
                if (statsView != null) statsView.SetMetrics("—", "—", "—", "—", txtSmartRecap.Text);
            }
            return Task.FromResult(0);
        }

        private JObject ReadStore()
        {
            var raw = _sync.GetNode("store", "__root__");
            if (String.IsNullOrWhiteSpace(raw)) return new JObject();
            try { return JObject.Parse(raw); } catch { return new JObject(); }
        }
        private IEnumerable<JObject> ReadObjects(string collection)
        {
            return _sync.GetCollection(collection).Values.Select(raw => { try { return JObject.Parse(raw); } catch { return null; } }).Where(x => x != null);
        }
        private static string F(double value) { return value.ToString("N2", CultureInfo.InvariantCulture); }

        private void LoadRows()
        {
            if (dataGrid == null) return;
            _rows.Clear();
            IEnumerable<KeyValuePair<string, string>> records;
            if (_collection == "annualClosings")
            {
                var store = ReadStore(); JToken token = store["annualClosings"];
                if (token != null && token.Type == JTokenType.String) { try { token = JToken.Parse(token.ToString()); } catch { token = null; } }
                records = (token as JArray ?? new JArray()).OfType<JObject>().Select((o, i) => new KeyValuePair<string, string>(o["id"]?.ToString() ?? "ANNUAL-" + i, o.ToString(Formatting.None))).ToList();
            }
            else if (_collection == "store") records = new[] { new KeyValuePair<string, string>("__root__", _sync.GetNode("store", "__root__") ?? "{}") };
            else records = _sync.GetCollection(_collection);
            var query = (txtSearch.Text ?? "").Trim();
            var fromDate = (txtDateFrom.Text ?? "").Trim();
            var toDate = (txtDateTo.Text ?? "").Trim();
            var typeItem = cmbTypeFilter == null ? null : cmbTypeFilter.SelectedItem as ComboBoxItem;
            var typeTag = typeItem == null ? "all" : typeItem.Tag == null ? "all" : typeItem.Tag.ToString();
            var accountList = _collection == "accounts" ? ReadObjects("accounts").ToList() : null;
            Dictionary<string, double> balances = null;
            if (accountList != null) balances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accountList, ReadObjects("transactions"));
            foreach (var kv in records)
            {
                JObject o; try { o = JObject.Parse(kv.Value); } catch { continue; }
                if (MoneyMath.B(o, "isDeleted") || MoneyMath.B(o, "isArchived")) continue;
                if (_section == "sales" && (o["kind"]?.ToString() != "sale" || MoneyMath.B(o, "isWholesaleSaleV31"))) continue;
                if (_section == "wholesale" && (o["kind"]?.ToString() != "sale" || !MoneyMath.B(o, "isWholesaleSaleV31"))) continue;
                if (_section == "purchases" && o["kind"]?.ToString() != "purchase") continue;
                if (_section == "returns" && o["kind"]?.ToString() != "sale_return") continue;
                var row = new CloudRow { Id = kv.Key, Reference = First(o, "number", "invoiceNumber", "docRef", "code"), Name = First(o, "partyName", "customerName", "supplierName", "name", "title", "description", "custName", "storeName", "email"), Date = First(o, "date", "createdAt"), Type = First(o, "kind", "type", "category", "roleLabel"), Quantity = First(o, "currentQty", "qty", "quantity", "paperCount"), Total = First(o, "total", "amount", "price", "salePrice"), Status = First(o, "status", "active", "conditionStatus"), Barcode = First(o, "barcode", "barCode"), Phone = First(o, "phone", "whatsapp", "custPhone"), RawJson = kv.Value };
                if (balances != null && accountList != null) { double bal; if (balances.TryGetValue(kv.Key, out bal)) row.Total = F(bal) + " • " + DoubleEntryAndBalanceEngine.BalanceStatus(bal); }
                if (typeTag == "wholesale" && !MoneyMath.B(o, "isWholesaleSaleV31")) continue;
                if (typeTag != "all" && typeTag != "wholesale")
                {
                    var actualType = _collection == "accounts" ? (o["category"]?.ToString() ?? "") : row.Type;
                    if (_collection == "accounts" && typeTag == "capital_drawings")
                    {
                        if (actualType != "capital" && actualType != "drawings") continue;
                    }
                    else if (actualType.IndexOf(typeTag, StringComparison.OrdinalIgnoreCase) < 0) continue;
                }
                if (!PassDateRange(row.Date, fromDate, toDate)) continue;
                if (query.Length > 0 && String.Join(" ", new[] { row.Id, row.Name, row.Date, row.Type, row.Quantity, row.Total, row.Status, kv.Value }).IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                _rows.Add(row);
            }
            var displayTotal = _rows.Sum(r => ParseFirstNumber(r.Total));
            if (txtSectionTotals != null) txtSectionTotals.Text = "عدد السجلات: " + _rows.Count + "   •   مجموع القيم الرقمية المعروضة: " + F(displayTotal);
            if (_section == "reports")
            {
                txtSectionSubtitle.Text = "فواتير محلية: " + _rows.Count + " • إجمالي الفواتير المعروضة: " + F(_rows.Sum(r => { double v; return Double.TryParse(r.Total, NumberStyles.Any, CultureInfo.InvariantCulture, out v) ? v : 0; }));
            }
            txtPending.Text = "سجلات: " + _rows.Count + " • في انتظار المزامنة: " + _sync.PendingCount;
            btnEdit.IsEnabled = dataGrid != null && dataGrid.SelectedItem != null;
            btnDelete.IsEnabled = dataGrid != null && dataGrid.SelectedItem != null && (_collection == "invoices" || _collection == "quotations" || (_collection == "accounts" && HasPermission("manage_accounts")));
        }
        private static string First(JObject o, params string[] names)
        {
            foreach (var n in names) if (o[n] != null && o[n].Type != JTokenType.Null) { var v = o[n].ToString(); if (v.Length > 0) return v; }
            return "—";
        }
        private void Filter_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_collection.Length > 0 && DataPanel.Visibility == Visibility.Visible) LoadRows();
        }

        private void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_collection != null && _collection.Length > 0 && DataPanel.Visibility == Visibility.Visible) LoadRows();
        }

        private static bool PassDateRange(string dateText, string fromText, string toText)
        {
            DateTime date;
            if (!TryReadDate(dateText, out date)) return String.IsNullOrWhiteSpace(fromText) && String.IsNullOrWhiteSpace(toText);
            DateTime from, to;
            if (DateTime.TryParse(fromText, CultureInfo.InvariantCulture, DateTimeStyles.None, out from) && date.Date < from.Date) return false;
            if (DateTime.TryParse(toText, CultureInfo.InvariantCulture, DateTimeStyles.None, out to) && date.Date > to.Date) return false;
            return true;
        }

        private static bool TryReadDate(string value, out DateTime result)
        {
            if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out result)) return true;
            long stamp;
            if (Int64.TryParse(value, out stamp))
            {
                try { result = DateTimeOffset.FromUnixTimeMilliseconds(stamp).LocalDateTime; return true; }
                catch { }
            }
            result = DateTime.MinValue; return false;
        }

        private static double ParseFirstNumber(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return 0d;
            var first = value.Split('•')[0].Trim();
            double amount;
            return Double.TryParse(first, NumberStyles.Any, CultureInfo.InvariantCulture, out amount) ? amount : 0d;
        }

        private void Search_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_collection.Length > 0 && DataPanel.Visibility == Visibility.Visible)
            {
                LoadRows();
                if (_collection == "products" && !String.IsNullOrWhiteSpace(txtSearch.Text))
                {
                    var match = _rows.FirstOrDefault(r => (r.RawJson ?? "").IndexOf("\"barcode\":\"" + txtSearch.Text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);
                    if (match != null) { dataGrid.SelectedItem = match; try { Console.Beep(2600, 70); } catch { SystemSounds.Beep.Play(); } }
                }
            }
        }
        private void SaveProductCategory(string category)
        {
            var store = ReadStore(); var cats = store["productCategories"] as JArray ?? new JArray();
            if (!cats.Any(x => String.Equals(x.ToString(), category, StringComparison.OrdinalIgnoreCase)))
            {
                cats.Add(category);
                _sync.QueueStorePatch(new JObject { ["productCategories"] = cats, ["storeUpdatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            }
        }
        private void Refresh_Click(object sender, RoutedEventArgs e) { TrySyncAsync(true); }

        private void New_Click(object sender, RoutedEventArgs e)
        {
            if (!btnNew.IsEnabled) return;
            if (_collection == "invoices")
            {
                var kind = _section == "purchases" ? "purchase" : _section == "returns" ? "sale_return" : "sale";
                var editor = new InvoiceEditorWindow(_workspace, kind, null, _session.Name, _section == "wholesale") { Owner = this };
                if (editor.ShowDialog() == true) { LoadRows(); TrySyncAsync(false); }
                return;
            }
            if (_collection == "accounts")
            {
                var accountEditor = new AccountEditorWindow(_workspace) { Owner = this };
                if (accountEditor.ShowDialog() == true) { LoadRows(); TrySyncAsync(false); }
                return;
            }
            if (_collection == "dailyJournalEntries")
            {
                var journalEditor = new DailyJournalEditorWindow(_workspace, null) { Owner = this };
                if (journalEditor.ShowDialog() == true) { LoadRows(); TrySyncAsync(false); }
                return;
            }
            if (_collection == "quotations")
            {
                var quotationEditor = new QuotationEditorWindow(_workspace, null, _session.Name) { Owner = this };
                if (quotationEditor.ShowDialog() == true) { LoadRows(); TrySyncAsync(false); }
                return;
            }
            if (_collection == "products")
            {
                var productEditor = new ProductEditorWindow(ReadStore()) { Owner = this };
                if (productEditor.ShowDialog() == true)
                {
                    try
                    {
                        var mutations = new List<LocalMutation> { LocalMutation.Upsert("products", productEditor.Product["id"].ToString(), productEditor.Product) };
                        if (!String.IsNullOrWhiteSpace(productEditor.NewCategory))
                        {
                            var cats = ReadStore()["productCategories"] as JArray ?? new JArray();
                            if (!cats.Any(x => String.Equals(x.ToString(), productEditor.NewCategory, StringComparison.OrdinalIgnoreCase))) { cats.Add(productEditor.NewCategory); mutations.Add(LocalMutation.Patch("store", "__root__", new JObject { ["productCategories"] = cats })); }
                        }
                        _sync.CommitBatch(mutations); LoadRows(); TrySyncAsync(false);
                    }
                    catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حفظ الصنف", MessageBoxButton.OK, MessageBoxImage.Warning); }
                }
            }
        }
        private void Edit_Click(object sender, RoutedEventArgs e) { EditSelected(); }
        private void DataGrid_DoubleClick(object sender, MouseButtonEventArgs e) { EditSelected(); }
        private void EditSelected()
        {
            var selected = dataGrid.SelectedItem as CloudRow; if (selected == null) return;
            if (_collection == "invoices")
            {
                var kind = _section == "purchases" ? "purchase" : _section == "returns" ? "sale_return" : "sale";
                if ((_section == "sales" || _section == "wholesale") && !HasPermission("edit_delete_sales") && !HasPermission("manage_wholesale_sales") || _section == "purchases" && !HasPermission("edit_delete_purchases") || _section == "returns" && !HasPermission("manage_returns")) { MessageBox.Show("لا تملك صلاحية تعديل هذه الفاتورة."); return; }
                try
                {
                    var editor = new InvoiceEditorWindow(_workspace, kind, JObject.Parse(selected.RawJson), _session.Name) { Owner = this };
                    if (editor.ShowDialog() == true) { LoadRows(); TrySyncAsync(false); }
                }
                catch (Exception ex) { MessageBox.Show(ex.Message); }
                return;
            }
            if (_collection == "dailyJournalEntries" && HasPermission("manage_daily_journal"))
            {
                var journalEditor = new DailyJournalEditorWindow(_workspace, JObject.Parse(selected.RawJson)) { Owner = this };
                if (journalEditor.ShowDialog() == true) { LoadRows(); TrySyncAsync(false); }
                return;
            }
            if (_collection == "quotations" && (HasPermission("create_sales") || HasPermission("edit_delete_sales")))
            {
                var quoteEditor = new QuotationEditorWindow(_workspace, JObject.Parse(selected.RawJson), _session.Name) { Owner = this };
                if (quoteEditor.ShowDialog() == true) { LoadRows(); TrySyncAsync(false); }
                return;
            }
            if (_collection == "products" && HasPermission("manage_products"))
            {
                var editProduct = new JsonEditorWindow("تعديل بيانات الصنف", selected.RawJson, false) { Owner = this };
                if (editProduct.ShowDialog() == true)
                {
                    try { var o = JObject.Parse(editProduct.JsonText); if ((string)o["id"] != selected.Id) throw new InvalidOperationException("لا يمكن تغيير معرف الصنف."); _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Upsert("products", selected.Id, o) }); LoadRows(); TrySyncAsync(false); }
                    catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حفظ الصنف"); }
                }
                return;
            }
            if (_collection == "accounts")
            {
                try
                {
                    var detail = new AccountDetailWindow(_workspace, JObject.Parse(selected.RawJson), _session, () => { LoadRows(); TrySyncAsync(false); }) { Owner = this };
                    detail.ShowDialog();
                    LoadRows();
                }
                catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر فتح كشف الحساب", MessageBoxButton.OK, MessageBoxImage.Warning); }
                return;
            }
            var viewOnly = new JsonEditorWindow("عرض السجل (قراءة فقط)", selected.RawJson, true) { Owner = this }; viewOnly.ShowDialog();
        }
        private void DataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var selected = dataGrid.SelectedItem as CloudRow;
            JObject node = null;
            if (selected != null)
            {
                try { node = JObject.Parse(selected.RawJson ?? "{}"); }
                catch { node = null; }
            }
            var hasNode = selected != null && node != null;
            bool invoiceEdit = _collection == "invoices" &&
                ((_section == "sales" && HasPermission("edit_delete_sales")) ||
                 (_section == "purchases" && HasPermission("edit_delete_purchases")) ||
                 (_section == "returns" && HasPermission("manage_returns")));
            bool otherEdit = (_collection == "products" && _section != "stockAdjustment" && HasPermission("manage_products")) ||
                (_collection == "quotations" && (HasPermission("create_sales") || HasPermission("edit_delete_sales"))) ||
                (_collection == "dailyJournalEntries" && HasPermission("manage_daily_journal")) ||
                (_collection == "accounts" && HasPermission("manage_accounts"));
            btnEdit.IsEnabled = hasNode && (invoiceEdit || otherEdit);
            btnVoucher.IsEnabled = _collection == "accounts" && hasNode && HasPermission("add_payments");
            var journalPaid = node != null && (MoneyMath.B(node, "isPaid") || String.Equals(node["status"]?.ToString(), "paid", StringComparison.OrdinalIgnoreCase));
            btnSettleJournal.IsEnabled = _collection == "dailyJournalEntries" && hasNode && HasPermission("manage_daily_journal") && !journalPaid;
            btnArchiveJournal.IsEnabled = _collection == "dailyJournalEntries" && hasNode && HasPermission("manage_daily_journal") && !MoneyMath.B(node, "isArchived");
            var selectedDeviceId = node == null ? "" : (node["deviceId"]?.ToString() ?? node["id"]?.ToString() ?? selected.Id);
            btnKickDevice.IsEnabled = _collection == "devices" && hasNode && _session.IsOwner && !_session.IsSubUser && _sessions != null &&
                !String.Equals(selectedDeviceId, _sessions.CurrentDeviceId, StringComparison.Ordinal);
            btnArchiveClosing.IsEnabled = _collection == "dailyClosings" && hasNode && HasPermission("manage_daily_closing") && !MoneyMath.B(node, "isArchived");
            btnDeleteClosing.IsEnabled = _collection == "dailyClosings" && hasNode && HasPermission("manage_daily_closing");
            btnDelete.IsEnabled = hasNode &&
                ((_collection == "dailyJournalEntries" && HasPermission("manage_daily_journal")) ||
                 (_collection == "invoices" && (_section == "sales" ? HasPermission("edit_delete_sales") : _section == "purchases" ? HasPermission("edit_delete_purchases") : HasPermission("manage_returns"))) ||
                 (_collection == "quotations" && (HasPermission("create_sales") || HasPermission("edit_delete_sales"))) ||
                 (_collection == "accounts" && HasPermission("manage_accounts")));
        }
        private void StockAdjust_Click(object sender, RoutedEventArgs e)
        {
            if (!HasPermission("stock_adjustment")) { MessageBox.Show("لا تملك صلاحية الجرد والتسوية المخزنية."); return; }
            var editor = new StockAdjustmentWindow(_workspace, HasPermission("manage_accounts") || HasPermission("manage_cashboxes"), _session.Name) { Owner = this };
            if (editor.ShowDialog() == true) { LoadRows(); TrySyncAsync(false); }
        }
        private void SettleJournal_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "dailyJournalEntries") return;
            if (!HasPermission("manage_daily_journal")) { MessageBox.Show("لا تملك صلاحية تسديد قيود اليومية."); return; }
            if (MessageBox.Show("سيتم وضع القيد كمُسدد دون إنشاء سند قبض أو تغيير الصندوق أو الأرصدة. هل تريد المتابعة؟", "تسديد تذكير اليومية", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try { _workspace.SettleDailyJournalEntry(row.Id); LoadRows(); TrySyncAsync(false); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر التسديد"); }
        }
        private void ArchiveJournal_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "dailyJournalEntries") return;
            if (!HasPermission("manage_daily_journal")) return;
            if (MessageBox.Show("سيُنقل القيد إلى الأرشيف دون حذف سجل التدقيق. هل تريد المتابعة؟", "أرشفة قيد اليومية", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try { _workspace.ArchiveDailyJournalEntry(row.Id); LoadRows(); TrySyncAsync(false); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذرت الأرشفة"); }
        }

        private void ArchiveClosing_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "dailyClosings") return;
            if (!HasPermission("manage_daily_closing")) return;
            if (MessageBox.Show("سيُنقل الإقفال إلى الأرشيف مع أرشفة قيود التسوية والتحويل المرتبطة به. هل تريد المتابعة؟", "أرشفة الإقفال اليومي", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try { _workspace.ArchiveDailyClosing(row.Id); LoadRows(); TrySyncAsync(false); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذرت أرشفة الإقفال"); }
        }
        private void DeleteClosing_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "dailyClosings") return;
            if (!HasPermission("manage_daily_closing")) return;
            var close = JObject.Parse(row.RawJson); var allowOld = MoneyMath.B(ReadStore(), "allowDeleteDailyClosingAfter24Hours");
            if (!DailyClosingDeletionPolicy.CanHardDelete((string)close["date"], (string)close["time"], allowOld))
            { MessageBox.Show("انتهت مهلة 24 ساعة. لا يسمح المصدر بحذف الإقفال نهائياً إلا بتفعيل خيار السماح بحذف الإغلاقات القديمة من إعدادات المحل.", "حماية الإقفال اليومي", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (MessageBox.Show("سيتم حذف الإقفال وحذف قيدي التسوية والتحويل المرتبطين به، وتسجيل deleted_items وdeletedClosingIdsV37. هذا الإجراء لا يمكن التراجع عنه. هل تريد المتابعة؟", "حذف نهائي للإقفال", MessageBoxButton.YesNo, MessageBoxImage.Stop) != MessageBoxResult.Yes) return;
            try { _workspace.DeleteDailyClosing(row.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); LoadRows(); TrySyncAsync(false); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حذف الإقفال"); }
        }

        private async void KickDevice_Click(object sender, RoutedEventArgs e)
        {
            if (_session.IsLocal || _sessions == null) { MessageBox.Show("إدارة الأجهزة السحابية غير متاحة في الوضع المحلي."); return; }
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "devices") return;
            if (!_session.IsOwner || _session.IsSubUser) { MessageBox.Show("طرد الأجهزة متاح لمالك الغرفة فقط."); return; }
            var node = JObject.Parse(row.RawJson); var deviceId = node["deviceId"]?.ToString() ?? row.Id;
            if (deviceId == _sessions.CurrentDeviceId) { MessageBox.Show("لا يمكنك طرد هذا الكمبيوتر من جلسته الحالية عبر هذه الشاشة."); return; }
            if (MessageBox.Show("سيتم تسجيل الجهاز في kicked_devices ثم إزالته من devices ووضع علامة حذف في deleted_items. هل تريد المتابعة؟", "طرد جهاز عن بُعد", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try { await _sessions.KickDeviceAsync(_session, deviceId); LoadRows(); MessageBox.Show("تم طرد الجهاز. سيُمنع من المزامنة عند فحص الجلسة التالي.", "تم الطرد", MessageBoxButton.OK, MessageBoxImage.Information); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر طرد الجهاز", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private void RecordVoucher_Click(object sender, RoutedEventArgs e)
        {
            var selected = dataGrid.SelectedItem as CloudRow;
            if (selected == null || _collection != "accounts") { MessageBox.Show("حدد حساباً أولاً."); return; }
            if (!HasPermission("add_payments")) { MessageBox.Show("لا تملك صلاحية إضافة السندات."); return; }
            try
            {
                var target = JObject.Parse(selected.RawJson);
                var editor = new PartyVoucherWindow(_workspace, target, _session.Name, _session.Uid) { Owner = this };
                if (editor.ShowDialog() == true) { LoadRows(); Navigate("accounts"); TrySyncAsync(false); }
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر فتح السند"); }
        }

        private void Delete_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null) return;
            if (_collection == "accounts")
            {
                var used = ReadObjects("transactions").Any(t => (t["lines"] as JArray ?? new JArray()).OfType<JObject>().Any(l => (string)l["accountId"] == row.Id));
                var accountNode = JObject.Parse(row.RawJson);
                if (used || Math.Abs(MoneyMath.D(accountNode, "openingBalance")) > 0.000001) { MessageBox.Show("لا يمكن حذف حساب مستخدم في قيود أو يحمل رصيداً افتتاحياً. استخدم الأرشفة من إدارة الحسابات بعد تصفيره وفق سياسة Android."); return; }
                if (MessageBox.Show("سيتم حذف الحساب غير المستخدم من Firebase. هل تريد المتابعة؟", "حذف حساب", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try { _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Delete("accounts", row.Id) }); LoadRows(); TrySyncAsync(false); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حذف الحساب"); }
                return;
            }
            if (_collection == "dailyJournalEntries")
            {
                if (!HasPermission("manage_daily_journal")) { MessageBox.Show("لا تملك صلاحية حذف قيود اليومية."); return; }
                if (MessageBox.Show("سيُحذف قيد اليومية فقط؛ لا توجد حركة مالية مرتبطة به في نمط الملاحظة اليدوية. هل تريد المتابعة؟", "حذف قيد اليومية", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try { _workspace.DeleteDailyJournalEntry(row.Id); LoadRows(); TrySyncAsync(false); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حذف قيد اليومية"); }
                return;
            }
            if (_collection == "quotations")
            {
                if (MessageBox.Show("سيتم حذف عرض السعر المحدد من السحابة عبر deleted_items. هل تريد المتابعة؟", "حذف عرض سعر", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try { _sync.CommitBatch(new List<LocalMutation> { LocalMutation.Delete("quotations", row.Id) }); LoadRows(); TrySyncAsync(false); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حذف عرض السعر", MessageBoxButton.OK, MessageBoxImage.Error); }
                return;
            }
            if (_collection != "invoices") { MessageBox.Show("الحذف غير متاح لهذا السجل من هذه الشاشة."); return; }
            if (MessageBox.Show("سيتم عكس أثر الفاتورة على المخزون وحذف قيدها عبر deleted_items. إذا وجدت حركة لاحقة على الأصناف فسيُرفض الحذف للحفاظ على متوسط التكلفة. هل تريد المتابعة؟", "حذف فاتورة مع عكس الترحيل", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try { _workspace.DeleteInvoice(row.Id); LoadRows(); TrySyncAsync(false); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حذف الفاتورة", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
        private void Export_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = _collection + "-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".json" };
            if (dlg.ShowDialog() != true) return;
            try { File.WriteAllText(dlg.FileName, new JArray(_rows.Select(r => { try { return JToken.Parse(r.RawJson); } catch { return JValue.CreateString(r.RawJson); } })).ToString(Formatting.Indented), new UTF8Encoding(false)); }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
        }
        private async void Backup_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog { Filter = "Rashidi JSON backup (*.json)|*.json", FileName = "Rashidi-Backup-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".json" };
            if (dlg.ShowDialog() != true) return;
            try { await _sync.ExportBackupAsync(_session, dlg.FileName); MessageBox.Show("تم تصدير نسخة من السجلات المحلية المسموح بها. تحقق من اكتمال المزامنة قبل اعتبارها نسخة سحابية كاملة.", "النسخ الاحتياطي", MessageBoxButton.OK, MessageBoxImage.Information); }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
        }
        private async void Wipe_Click(object sender, RoutedEventArgs e)
        {
            if (_session.IsLocal || !_session.IsOwner || _session.IsSubUser) { MessageBox.Show("مسح الغرفة السحابية مقتصر على مالك حساب سحابي."); return; }
            var security = new OwnerSecurityWindow(false) { Owner = this };
            if (security.ShowDialog() != true) return;
            try
            {
                var epoch = await _sessions.WipeRoomAsync(_session, security.Password, security.Confirmation);
                MessageBox.Show("تم تأكيد مسح الغرفة السحابية. wipeEpoch=" + epoch + "، وتم تنظيف الكاش المحلي وطابور التعديلات القديمة.", "اكتمل المسح", MessageBoxButton.OK, MessageBoxImage.Information);
                await TrySyncAsync(true); Navigate("dashboard");
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "فشل مسح الغرفة", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private async void DeleteOwner_Click(object sender, RoutedEventArgs e)
        {
            if (_session.IsLocal || !_session.IsOwner || _session.IsSubUser) { MessageBox.Show("حذف حساب المالك متاح لمالك حساب سحابي فقط."); return; }
            var security = new OwnerSecurityWindow(true) { Owner = this };
            if (security.ShowDialog() != true) return;
            if (MessageBox.Show("هذا الإجراء نهائي ويزيل حساب Auth بعد حذف دليل المستخدم والغرفة والتحقق من اختفائها. هل أنت متأكد؟", "تأكيد أخير", MessageBoxButton.YesNo, MessageBoxImage.Stop) != MessageBoxResult.Yes) return;
            try
            {
                _timer.Stop();
                await _sessions.DeleteOwnerAccountCompletelyAsync(_session, security.Password, security.Confirmation);
                MessageBox.Show("تم حذف حساب المالك والغرفة السحابية وحساب Firebase Authentication.", "تم الحذف النهائي", MessageBoxButton.OK, MessageBoxImage.Information);
                var login = new AuthWindow(); login.Show(); _closing = true; Close();
            }
            catch (Exception ex) { _timer.Start(); MessageBox.Show(ex.Message, "تعذر حذف حساب المالك", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private void Restore_Click(object sender, RoutedEventArgs e)
        {
            if (!_session.IsOwner || _session.IsSubUser) { MessageBox.Show("استعادة النسخة الاحتياطية متاحة لمالك الغرفة فقط."); return; }
            var dlg = new OpenFileDialog { Filter = "Rashidi JSON backup (*.json)|*.json|JSON (*.json)|*.json", CheckFileExists = true };
            if (dlg.ShowDialog() != true) return;
            if (MessageBox.Show("سيتم دمج السجلات من النسخة داخل الغرفة نفسها. العناصر غير الموجودة في النسخة لن تُحذف، وعناصر deleted_items الحالية لن تُسترجع. يُنصح بإنشاء نسخة احتياطية أولاً. هل تريد المتابعة؟", "استعادة نسخة احتياطية", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try
            {
                var count = _sync.ImportBackup(_session, dlg.FileName);
                MessageBox.Show("تم وضع " + count + " سجلاً في قاعدة SQLite وطابور المزامنة. ستُرفع التغييرات بعد التحقق من صلاحية الجهاز والغرفة.", "تم الاستيراد", MessageBoxButton.OK, MessageBoxImage.Information);
                TrySyncAsync(false);
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذرت استعادة النسخة", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private void Print_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null) { MessageBox.Show("حدد سجلاً للطباعة."); return; }
            try
            {
                var o = JObject.Parse(row.RawJson); var doc = new FlowDocument { FlowDirection = FlowDirection.RightToLeft, FontFamily = new FontFamily("Segoe UI"), PagePadding = new Thickness(35), ColumnWidth = 680 };
                doc.Blocks.Add(new Paragraph(new Run(ReadStore()["name"]?.ToString() ?? "محاسب الراشدي")) { FontSize = 22, FontWeight = FontWeights.Bold, TextAlignment = TextAlignment.Center });
                doc.Blocks.Add(new Paragraph(new Run(txtSectionTitle.Text + " • " + row.Id)) { FontSize = 15, TextAlignment = TextAlignment.Center });
                var table = new Table(); doc.Blocks.Add(table); table.Columns.Add(new TableColumn { Width = new GridLength(180) }); table.Columns.Add(new TableColumn { Width = new GridLength(440) });
                var group = new TableRowGroup(); table.RowGroups.Add(group);
                foreach (var p in o.Properties()) { var r = new TableRow(); group.Rows.Add(r); r.Cells.Add(new TableCell(new Paragraph(new Run(p.Name)))); r.Cells.Add(new TableCell(new Paragraph(new Run(p.Value.ToString(Formatting.None))))); }
                var pd = new PrintDialog(); if (pd.ShowDialog() == true) { IDocumentPaginatorSource source = doc; pd.PrintDocument(source.DocumentPaginator, "Rashidi Accountant"); }
            }
            catch (Exception ex) { MessageBox.Show("تعذرت الطباعة: " + ex.Message); }
        }
        private void WhatsApp_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null) { MessageBox.Show("حدد حساباً أو فاتورة أولاً."); return; }
            try
            {
                var o = JObject.Parse(row.RawJson); var phone = o["whatsapp"]?.ToString() ?? o["phone"]?.ToString() ?? o["custPhone"]?.ToString();
                if (String.IsNullOrWhiteSpace(phone)) { MessageBox.Show("لا يوجد رقم هاتف أو واتساب في السجل المحدد."); return; }
                var digits = new string(phone.Where(Char.IsDigit).ToArray()); var text = Uri.EscapeDataString("مرحباً، بخصوص " + txtSectionTitle.Text + " رقم " + row.Id + " — " + row.Total);
                Process.Start(new ProcessStartInfo("https://wa.me/" + digits + "?text=" + text) { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
        }
        private void SwitchAccount_Click(object sender, RoutedEventArgs e) { SignOut_Click(sender, e); }
        private void ChangePin_Click()
        {
            try
            {
                var pinWindow = new PinLockWindow(_local, true) { Owner = this };
                if (pinWindow.ShowDialog() == true) MessageBox.Show("تم حفظ رمز PIN محلياً.", "الأمان", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { MessageBox.Show("تعذر تغيير رمز PIN: " + ex.Message, "الأمان", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private void LockApp_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var lockWindow = new PinLockWindow(_local) { Owner = this };
                _timer.Stop();
                if (lockWindow.ShowDialog() != true)
                {
                    var login = new AuthWindow(); login.Show(); Close();
                }
                else _timer.Start();
            }
            catch (Exception ex) { MessageBox.Show("تعذر فتح قفل التطبيق: " + ex.Message, "قفل التطبيق", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private async void SignOut_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("هل تريد تسجيل الخروج من هذا الكمبيوتر؟", "تسجيل الخروج", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _timer.Stop();
            if (!_session.IsLocal && _sessions != null) { try { await _sessions.SignOutAsync(_session); } catch { } }
            var login = new AuthWindow(); login.Show(); Close();
        }
        private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && dataGrid != null && dataGrid.IsKeyboardFocusWithin) { dataGrid.UnselectAll(); e.Handled = true; }
            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.None)
            {
                if (e.Key == Key.F1) { Navigate("dashboard"); e.Handled = true; }
                else if (e.Key == Key.F2) { Navigate("sales"); e.Handled = true; }
                else if (e.Key == Key.F3) { Navigate("purchases"); e.Handled = true; }
                else if (e.Key == Key.F4) { Navigate("products"); e.Handled = true; }
                else if (e.Key == Key.F5) { Navigate("accounts"); e.Handled = true; }
            }
            if (e.Key == Key.Enter && txtSearch.IsKeyboardFocusWithin)
            {
                LoadRows();
                if (_collection == "products" && dataGrid != null) { var hit = _rows.FirstOrDefault(r => (r.RawJson ?? "").IndexOf(txtSearch.Text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0); if (hit != null) { dataGrid.SelectedItem = hit; try { Console.Beep(2600, 90); } catch { SystemSounds.Beep.Play(); } } }
                e.Handled = true;
            }
            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
            {
                if (e.Key == Key.S) { Navigate("sales"); New_Click(this, new RoutedEventArgs()); e.Handled = true; }
                if (e.Key == Key.P) { Navigate("purchases"); New_Click(this, new RoutedEventArgs()); e.Handled = true; }
            }
        }
    }
    public sealed class MetricItem
    {
        public string Label { get; private set; } public string Value { get; private set; } public string Note { get; private set; }
        public MetricItem(string label, string value, string note) { Label = label; Value = value; Note = note; }
    }
}
