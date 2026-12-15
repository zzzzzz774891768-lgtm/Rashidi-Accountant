using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
        private readonly DispatcherTimer _idleLockTimer;
        private string _section = "dashboard";
        private string _collection = "";
        // "chat" أو "info": يحدد وضع مركز المساعد/الدردشة لعرض المؤشر الصحيح في القائمة الجانبية.
        private string _aiHubMode = "chat";
        // مكدّس الرجوع: كل انتقال يُسجَّل كي يعيد زر «رجوع» المستخدم خطوة واحدة للشاشة السابقة.
        private readonly List<string> _navigationHistory = new List<string>();
        private bool _navigatingBack;
        private bool _syncing;
        private bool _syncHadWarning;
        private bool _closing;
        private bool _workspaceFocusMode;
        private bool _showingPinDialog;
        private DateTime _lastUserInputUtc = DateTime.UtcNow;
        private DateTime _lastManualSyncClickUtc = DateTime.MinValue;
        private bool _darkTheme;
        private string _themeColor = "amber";
        private string _fontSizePreference = "medium";
        private string _uiDensityPreference = "comfortable";
        private bool _smallScreenMode;
        private bool _drawerOpen;
        private ObservableCollection<CloudRow> _rows = new ObservableCollection<CloudRow>();
        private string _activeReportKey = "sales_rep";
        private string _accountCategoryFilter = "all";
        private string _accountBalanceFilter = "all";
        private string _accountSortFilter = "default";
        private string _invoicePaymentFilter = "all";
        private string _invoiceStatusFilter = "all";
        private string _serviceStatusFilter = "all";
        private string _dailyJournalStatusFilter = "all";
        private bool _productsArchivedMode;
        private ReportResult _lastReportResult;
        private int _reportRunToken;
        private string _lastReportFromDate = String.Empty;
        private string _lastReportToDate = String.Empty;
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
            if (txtDrawerAccountName != null) txtDrawerAccountName.Text = session.Name ?? "الحساب الحالي";
            if (txtDrawerAccountEmail != null) txtDrawerAccountEmail.Text = session.Email ?? (session.IsLocal ? "وضع محلي" : "");
            if (txtDrawerAccountRole != null) txtDrawerAccountRole.Text = (session.RoleLabel ?? "") + (session.IsLocal ? " • محلي" : " • " + (session.OwnerRoomKey ?? "سحابي"));
            _darkTheme = String.Equals(_local.GetMeta("ui.darkTheme"), "1", StringComparison.Ordinal);
            _themeColor = _local.GetMeta("settings.themeColor") ?? "amber";
            _fontSizePreference = _local.GetMeta("settings.fontSize") ?? "medium";
            _uiDensityPreference = _local.GetMeta("settings.uiDensity") ?? "comfortable";
            _smallScreenMode = String.Equals(_local.GetMeta("settings.smallScreenMode"), "1", StringComparison.Ordinal);
            ApplyDrawerNavigation();
            _sync.SyncCompleted += Sync_SyncCompleted;
            _sync.SyncError += Sync_SyncError;
            _sync.SyncWarning += Sync_SyncWarning;
            if (_session.IsLocal) { txtCloudStatus.Text = "● وضع محلي"; txtCloudStatus.Foreground = Brushes.DarkGoldenrod; btnSyncNow.Visibility = Visibility.Collapsed; }
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _timer.Tick += async (s, e) => await TrySyncAsync(false);
            _idleLockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _idleLockTimer.Tick += IdleLockTimer_Tick;
            InputManager.Current.PreProcessInput += InputManager_PreProcessInput;
            PreviewKeyDown += MainWindow_PreviewKeyDown;
            Navigate("dashboard");
            ApplyCurrentTheme();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (String.Equals(_local.GetMeta("settings.autoLockOnStart"), "1", StringComparison.Ordinal) && PinLockWindow.IsPinEnabled(_local))
            {
                if (!ShowMandatoryPinLock()) return;
            }
            _idleLockTimer.Start();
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
            if (!_closing && (_syncing || (_sync != null && _sync.PendingCount > 0)))
            {
                var pending = _sync == null ? 0 : _sync.PendingCount;
                var message = _syncing
                    ? "المزامنة جارية الآن. إذا خرجت فقد تتوقف قبل اكتمال رفع أو تنزيل البيانات. هل تريد الخروج رغم ذلك؟"
                    : "توجد " + pending.ToString(CultureInfo.InvariantCulture) + " عملية محلية لم تكتمل مزامنتها. ستبقى محفوظة محلياً، لكنها لن تظهر على الأجهزة الأخرى حتى المزامنة. هل تريد الخروج؟";
                if (MessageBox.Show(message, "تأكيد إغلاق محاسب الراشدي", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }
            _closing = true;
            _timer.Stop();
            _idleLockTimer.Stop();
            InputManager.Current.PreProcessInput -= InputManager_PreProcessInput;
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
        private void SafeFireAndForget(Task task, string operation)
        {
            if (task == null) return;
            task.ContinueWith(t =>
            {
                if (t.IsFaulted && t.Exception != null)
                {
                    var error = t.Exception.GetBaseException();
                    try
                    {
                        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RashidiAccountant", "logs");
                        Directory.CreateDirectory(folder);
                        File.AppendAllText(Path.Combine(folder, "crash_log.txt"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " | " + operation + Environment.NewLine + error + Environment.NewLine + "----------------------------------------" + Environment.NewLine, new UTF8Encoding(false));
                    }
                    catch { }
                    try { Dispatcher.BeginInvoke(new Action(() => ShowSyncError("تعذر " + operation + ": " + error.Message))); }
                    catch { }
                }
            }, TaskScheduler.Default);
        }

        private void ShowSyncError(string message)
        {
            txtCloudStatus.Text = "● خطأ مزامنة";
            txtCloudStatus.Foreground = Brushes.Crimson;
            txtSyncError.Text = String.IsNullOrWhiteSpace(message) ? "سبب الخطأ غير محدد." : message;
            syncErrorBanner.Visibility = Visibility.Visible;
        }

        /// <summary>زر الرئيسية العلوي: انتقال مباشر للوحة الرئيسية بلا أي منسدلة وسيطة.</summary>
        private void HomeNav_Click(object sender, RoutedEventArgs e)
        {
            Navigate("dashboard");
            CloseDrawer();
        }

        /// <summary>قائمة الحساب من الشريط العلوي: الخروج أو تسجيل الدخول بحساب آخر.</summary>
        private void OpenAccountMenu_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu { FlowDirection = FlowDirection.RightToLeft };
            menu.PlacementTarget = sender as UIElement;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            var accountItem = new MenuItem { Header = "👤  الحساب والملف الشخصي" };
            // نفس مسار القائمة الجانبية: الإعدادات ثم قسم الملف الشخصي، لأن "account_profile"
            // ليس قسماً مستقلاً في موجّه الصفحات.
            accountItem.Click += (s, args) => OpenAccountProfileSection();
            var switchItem = new MenuItem { Header = "🔑  تسجيل الدخول بحساب آخر" };
            switchItem.Click += (s, args) => SignInAgain_Click(this, new RoutedEventArgs());
            var signOutItem = new MenuItem { Header = "↪  تسجيل الخروج" };
            signOutItem.Click += (s, args) => SignOut_Click(this, new RoutedEventArgs());
            menu.Items.Add(accountItem);
            menu.Items.Add(switchItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(signOutItem);
            menu.IsOpen = true;
        }

        /// <summary>فتح «الحساب والملف الشخصي» من أي نقطة في الواجهة بنفس مسار القائمة الجانبية.</summary>
        private void OpenAccountProfileSection()
        {
            Navigate("settings");
            var settings = PageHost == null ? null : PageHost.Content as SettingsView;
            if (settings != null) settings.ShowSectionNotice("account_profile");
            CloseDrawer();
        }

        /// <summary>
        /// الخروج من الحساب الحالي ثم فتح شاشة تسجيل الدخول بالحساب الآخر.
        /// في الوضع المحلي لا توجد جلسة سحابية، فالمطلوب هو تحرير الجلسة المحلية فقط.
        /// </summary>
        private async void SignInAgain_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("سيتم تسجيل الخروج من الحساب الحالي وفتح شاشة تسجيل الدخول من جديد. هل تريد المتابعة؟",
                    "تسجيل الدخول بحساب آخر", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            CloseDrawer();
            _timer.Stop();
            if (!_session.IsLocal && _sessions != null) { try { await _sessions.SignOutAsync(_session); } catch { } }
            var login = new AuthWindow(); login.Show(); _closing = true; Close();
        }

        private void TopTab_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var key = button == null ? "dashboard" : button.Tag == null ? "dashboard" : button.Tag.ToString();
            string section;
            switch (key)
            {
                case "dashboard": section = "dashboard"; break;
                case "accounts": section = "accounts"; break;
                case "sales": section = "invoices"; break;
                case "statistics": section = "statistics"; break;
                case "operations": section = "dailyTransactions"; break;
                case "serviceOrders": section = "serviceOrders"; break;
                case "printingCopyRecordsV31": section = "printingCopyRecordsV31"; break;
                default: section = "dashboard"; break;
            }
            Navigate(section);
            CloseDrawer();
        }

        private void UpdateTopNavigation(string section)
        {
            // المؤشر الذهبي يتبع الشاشة المعروضة فعلياً: كل شاشة فرعية تُضيء تبويبها الأب
            // بدل أن يبقى التبويب النشط على «الرئيسية» عند فتح الأصناف أو التقارير.
            var key = "dashboard";
            if (section == "accounts" || section == "warehouses") key = "accounts";
            else if (section == "sales" || section == "wholesale" || section == "purchases" || section == "returns" || section == "quotations" || section == "invoices") key = "invoices";
            else if (section == "statistics" || section == "reports" || section == "annualClosings") key = "statistics";
            else if (section == "transactions" || section == "dailyTransactions" || section == "dailyJournalEntries" || section == "dailyClosings" || section == "stockAdjustment" || section == "products" || section == "dailyClosingsAll") key = "operations";
            else if (section == "serviceOrders") key = "programming";
            else if (section == "printingCopyRecordsV31") key = "printing";
            var isOwner = _session == null || !_session.IsSubUser || _session.IsOwner;
            btnTabDashboard.Visibility = Visibility.Visible;
            btnTabAccounts.Visibility = isOwner || HasAnyPermission("view_accounts", "manage_accounts", "manage_cashboxes") ? Visibility.Visible : Visibility.Collapsed;
            btnTabInvoices.Visibility = isOwner || HasAnyPermission("view_sales", "create_sales", "edit_delete_sales", "view_purchases", "create_purchases", "edit_delete_purchases") ? Visibility.Visible : Visibility.Collapsed;
            btnTabStatistics.Visibility = isOwner || HasAnyPermission("view_statistics", "view_reports") ? Visibility.Visible : Visibility.Collapsed;
            btnTabOperations.Visibility = isOwner || HasAnyPermission("view_daily_journal", "manage_daily_journal", "manage_expenses", "manage_cashboxes", "view_products", "manage_products") ? Visibility.Visible : Visibility.Collapsed;
            btnTabProgramming.Visibility = isOwner || HasPermission("manage_service_orders") ? Visibility.Visible : Visibility.Collapsed;
            btnTabPrinting.Visibility = isOwner || HasPermission("manage_service_orders") ? Visibility.Visible : Visibility.Collapsed;
            SetTabButton(btnTabDashboard, key == "dashboard");
            SetTabButton(btnTabAccounts, key == "accounts");
            SetTabButton(btnTabInvoices, key == "invoices");
            SetTabButton(btnTabStatistics, key == "statistics");
            SetTabButton(btnTabOperations, key == "operations");
            SetTabButton(btnTabProgramming, key == "programming");
            SetTabButton(btnTabPrinting, key == "printing");
        }

        private static void SetTabButton(Button button, bool active)
        {
            if (button == null) return;
            button.Background = active ? new SolidColorBrush(Color.FromRgb(0xD6, 0xA2, 0x2A)) : Brushes.Transparent;
            button.Foreground = active ? new SolidColorBrush(Color.FromRgb(0x1C, 0x14, 0x08)) : new SolidColorBrush(Color.FromRgb(0x1C, 0x24, 0x30));
            button.FontWeight = active ? FontWeights.Bold : FontWeights.SemiBold;
            // خط ذهبي رفيع أسفل التبويب النشط فقط: علامة واضحة وبلا ضجيج
            button.BorderThickness = new Thickness(0, 0, 0, active ? 3 : 0);
            button.BorderBrush = active ? new SolidColorBrush(Color.FromRgb(0x9C, 0x6F, 0x06)) : Brushes.Transparent;
        }

        private void ToggleDrawer_Click(object sender, RoutedEventArgs e)
        {
            if (_drawerOpen) { CloseDrawer(); return; }
            RefreshDrawerNavigation();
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
            rootGrid.Background = _darkTheme ? new SolidColorBrush(Color.FromRgb(0x14, 0x1C, 0x26)) : new SolidColorBrush(Color.FromRgb(0xFB, 0xF7, 0xEF));
            ApplyThemeRecursive(rootGrid);
            var accent = ThemeAccent(_themeColor);
            var accentInk = String.Equals(_themeColor, "amber", StringComparison.OrdinalIgnoreCase) || String.IsNullOrWhiteSpace(_themeColor) ? BrushFromHex("#20170A") : Brushes.White;
            if (btnNew != null) { btnNew.Background = accent; btnNew.Foreground = accentInk; }
            if (btnSyncNow != null) { btnSyncNow.Background = accent; btnSyncNow.Foreground = accentInk; }
            if (btnTabDashboard != null) { btnTabDashboard.Background = accent; btnTabDashboard.Foreground = accentInk; }
            FontSize = _fontSizePreference == "small" ? 12d : _fontSizePreference == "large" ? 15d : 13d;
            if (!_workspaceFocusMode && rootGrid.RowDefinitions.Count >= 2)
            {
                rootGrid.RowDefinitions[0].Height = new GridLength(_smallScreenMode ? 58 : 68);
                rootGrid.RowDefinitions[1].Height = new GridLength(_smallScreenMode ? 48 : 60);
                if (workspaceContentGrid != null) workspaceContentGrid.Margin = _smallScreenMode ? new Thickness(8, 5, 8, 8) : new Thickness(18, 11, 18, 16);
            }
            if (txtSearch != null) txtSearch.Width = _smallScreenMode ? 190 : 300;
            if (drawerPanel != null) drawerPanel.Width = _smallScreenMode ? 286 : 326;
            ApplyDensityRecursive(rootGrid);
            if (_darkTheme && PageHost != null) ApplyThemeRecursive(PageHost);
        }

        private void ApplyDensityRecursive(DependencyObject parent)
        {
            if (parent == null) return;
            var compact = String.Equals(_uiDensityPreference, "compact", StringComparison.OrdinalIgnoreCase);
            var grid = parent as DataGrid;
            if (grid != null)
            {
                // الافتراضي كثيف أصلاً (27) كي تظهر أكبر عدد من الفواتير في الشاشة.
                grid.RowHeight = compact ? 23 : 27;
                grid.ColumnHeaderHeight = compact ? 27 : 31;
            }
            var button = parent as Button;
            if (button != null && !Object.ReferenceEquals(button.Parent, drawerNavigation))
                button.MinHeight = compact ? 27 : 30;
            int count;
            try { count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); }
            catch { return; }
            for (var i = 0; i < count; i++) ApplyDensityRecursive(System.Windows.Media.VisualTreeHelper.GetChild(parent, i));
        }

        private static Brush BrushFromHex(string value)
        {
            return (Brush)new System.Windows.Media.BrushConverter().ConvertFromString(value);
        }

        private void ApplyThemeRecursive(DependencyObject parent, bool insideDrawer = false)
        {
            if (parent == null) return;
            // The drawer uses a permanent navy surface, so preserve its white/gray text in both themes.
            insideDrawer = insideDrawer || Object.ReferenceEquals(parent, drawerPanel);
            var border = parent as Border;
            if (border != null && !insideDrawer && (IsBrush(border.Background, "#FFFFFFFF") || IsBrush(border.Background, "#FF1E293B")))
            {
                border.Background = _darkTheme ? new SolidColorBrush(Color.FromRgb(0x1F, 0x29, 0x36)) : Brushes.White;
                border.BorderBrush = _darkTheme ? new SolidColorBrush(Color.FromRgb(0x35, 0x40, 0x4E)) : new SolidColorBrush(Color.FromRgb(0xE9, 0xDF, 0xCC));
            }
            var text = parent as TextBlock;
            if (text != null && !insideDrawer)
            {
                if (IsBrush(text.Foreground, "#FF0F172A") || IsBrush(text.Foreground, "#FFFFFFFF")) text.Foreground = _darkTheme ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x1C, 0x27, 0x33));
                else if (IsBrush(text.Foreground, "#FF475569") || IsBrush(text.Foreground, "#FF64748B") || IsBrush(text.Foreground, "#FFCBD5E1")) text.Foreground = _darkTheme ? new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)) : new SolidColorBrush(Color.FromRgb(0x6E, 0x7B, 0x89));
            }
            var grid = parent as DataGrid;
            if (grid != null)
            {
                grid.Background = _darkTheme ? new SolidColorBrush(Color.FromRgb(0x1F, 0x29, 0x36)) : Brushes.White;
                grid.Foreground = _darkTheme ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x1C, 0x27, 0x33));
                grid.RowBackground = _darkTheme ? new SolidColorBrush(Color.FromRgb(0x1F, 0x29, 0x36)) : Brushes.White;
                grid.AlternatingRowBackground = _darkTheme ? new SolidColorBrush(Color.FromRgb(0x14, 0x1C, 0x26)) : new SolidColorBrush(Color.FromRgb(0xFC, 0xF8, 0xF0));
            }
            int count;
            try { count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); }
            catch { return; }
            for (var i = 0; i < count; i++) ApplyThemeRecursive(System.Windows.Media.VisualTreeHelper.GetChild(parent, i), insideDrawer);
        }

        /// <summary>لكل لون في الإعدادات درجة «ذهبية-متوافقة» تحافظ على وضوح النص الغامق فوقها.</summary>
        private static Brush ThemeAccent(string name)
        {
            switch ((name ?? "amber").ToLowerInvariant())
            {
                case "blue": return new SolidColorBrush(Color.FromRgb(0x3D, 0x6E, 0xA8));
                case "teal": return new SolidColorBrush(Color.FromRgb(0x1D, 0x9A, 0x8A));
                case "green": return new SolidColorBrush(Color.FromRgb(0x3E, 0x9E, 0x5C));
                case "purple": return new SolidColorBrush(Color.FromRgb(0x7B, 0x5C, 0xC4));
                default: return new SolidColorBrush(Color.FromRgb(0xD9, 0xA4, 0x20));
            }
        }

        private static bool IsBrush(Brush brush, string color)
        {
            var solid = brush as SolidColorBrush;
            return solid != null && String.Equals(solid.Color.ToString(), color, StringComparison.OrdinalIgnoreCase);
        }


        private bool CanOpenSection(string section)
        {
            switch (section ?? "")
            {
                case "dashboard": return true;
                case "accounts": return HasAnyPermission("view_accounts", "manage_accounts", "view_statements", "manage_cashboxes");
                case "invoices": return HasAnyPermission("view_sales", "create_sales", "edit_delete_sales", "view_purchases", "create_purchases", "edit_delete_purchases");
                case "sales": return HasAnyPermission("view_sales", "create_sales", "edit_delete_sales");
                case "wholesale": return HasAnyPermission("view_sales", "manage_wholesale_sales");
                case "purchases": return HasAnyPermission("view_purchases", "create_purchases", "edit_delete_purchases");
                case "returns": return HasAnyPermission("manage_returns", "view_sales", "view_purchases");
                case "quotations": return HasAnyPermission("view_sales", "create_sales");
                case "products": return HasAnyPermission("view_products", "manage_products", "stock_adjustment");
                case "stockAdjustment": return HasAnyPermission("stock_adjustment", "manage_products");
                case "transactions": return HasAnyPermission("view_transactions", "view_reports", "manage_daily_journal", "view_daily_journal", "manage_accounts", "view_accounts", "add_payments", "manage_expenses", "manage_cashboxes", "view_daily_closing", "manage_daily_closing", "view_sales", "view_purchases", "view_capital_report");
                case "dailyTransactions": return HasAnyPermission("view_transactions", "view_reports", "view_sales", "view_purchases", "view_accounts", "view_statements", "add_payments", "manage_expenses", "manage_cashboxes", "manage_daily_journal", "view_daily_journal", "manage_daily_closing", "view_daily_closing", "manage_service_orders", "stock_adjustment", "view_capital_report");
                case "dailyJournalEntries": return HasAnyPermission("view_daily_journal", "manage_daily_journal");
                case "dailyClosings": return HasAnyPermission("view_daily_closing", "manage_daily_closing");
                case "annualClosings": return HasAnyPermission("view_annual_archive", "view_annual_closing", "perform_annual_closing");
                case "serviceOrders": case "printingCopyRecordsV31": return HasPermission("manage_service_orders");
                case "reports": return HasAnyPermission("view_reports", "view_capital_report", "view_statistics");
                case "statistics": return HasAnyPermission("view_statistics", "view_reports");
                case "account_profile": return true;
                case "syncNow": return !_session.IsLocal;
                case "settings": return _session.IsOwner || !_session.IsSubUser || HasAnyPermission("access_settings", "manage_trash_archive", "manage_backups");
                case "aiAssistant": return HasPermission("use_ai_assistant");
                case "users": return _session.IsOwner && !_session.IsSubUser && HasPermission("manage_users");
                case "devices": case "auditLogs": return _session.IsOwner && !_session.IsSubUser;
                case "systemStatus": return true;
                default: return true;
            }
        }

        private void ApplyDrawerNavigation()
        {
            if (drawerNavigation == null) return;
            foreach (var button in drawerNavigation.Children.OfType<Button>())
            {
                var tag = button.Tag == null ? "" : button.Tag.ToString();
                button.Visibility = CanOpenSection(tag) ? Visibility.Visible : Visibility.Collapsed;
            }
            RefreshDrawerNavigation();
        }

        private void RefreshDrawerNavigation()
        {
            if (drawerNavigation == null) return;
            var query = txtDrawerSearch == null ? "" : (txtDrawerSearch.Text ?? "").Trim();
            // «تسجيل الدخول» هدف خاص: يظهر فقط عندما لا يوجد حساب مسجل على الجهاز.
            var noAccount = _session == null || _session.IsLocal;
            var children = drawerNavigation.Children;
            var anyVisible = false;
            for (var index = 0; index < children.Count; index++)
            {
                var button = children[index] as Button;
                if (button != null)
                {
                    var tag = button.Tag == null ? "" : button.Tag.ToString();
                    var allowed = String.Equals(tag, "signIn", StringComparison.Ordinal)
                        ? noAccount
                        : String.Equals(tag, "chat", StringComparison.Ordinal) || String.Equals(tag, "infoCenter", StringComparison.Ordinal)
                            ? true
                            : CanOpenSection(tag);
                    var label = Convert.ToString(button.Content, CultureInfo.InvariantCulture) ?? "";
                    var matches = String.IsNullOrWhiteSpace(query) || label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || tag.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    button.Visibility = allowed && matches ? Visibility.Visible : Visibility.Collapsed;
                    if (button.Visibility == Visibility.Visible) anyVisible = true;
                    var active = String.Equals(tag, _section, StringComparison.Ordinal) ||
                        (String.Equals(tag, "chat", StringComparison.Ordinal) && _section == "aiAssistant" && _aiHubMode == "chat") ||
                        (String.Equals(tag, "infoCenter", StringComparison.Ordinal) && _section == "aiAssistant" && _aiHubMode == "info");
                    // التبويب النشط: شريط ذهبي رفيع على الحافة اليمنى + خلفية دافئة هادئة.
                    button.Background = active ? BrushFromHex("#2F2A1F") : Brushes.Transparent;
                    button.Foreground = active ? BrushFromHex("#F2C557") : BrushFromHex("#EFE7D6");
                    button.BorderBrush = active ? BrushFromHex("#D6A22A") : Brushes.Transparent;
                    button.BorderThickness = active ? new Thickness(0, 0, 3, 0) : new Thickness(0);
                    button.FontWeight = active ? FontWeights.Bold : FontWeights.SemiBold;
                }
                else
                {
                    var heading = children[index] as TextBlock;
                    if (heading == null) continue;
                    var hasVisibleItem = false;
                    for (var next = index + 1; next < children.Count && !(children[next] is TextBlock); next++)
                    {
                        var nextButton = children[next] as Button;
                        if (nextButton != null && nextButton.Visibility == Visibility.Visible) { hasVisibleItem = true; break; }
                    }
                    heading.Visibility = hasVisibleItem ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            if (txtDrawerEmpty != null)
                txtDrawerEmpty.Visibility = !anyVisible && !String.IsNullOrWhiteSpace(query) ? Visibility.Visible : Visibility.Collapsed;
        }

        private void DrawerSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            RefreshDrawerNavigation();
        }

        private void Navigate_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var target = button?.Tag?.ToString() ?? "dashboard";
            if (target == "syncNow")
            {
                CloseDrawer();
                Refresh_Click(sender, e);
                return;
            }
            if (target == "account_profile")
            {
                OpenAccountProfileSection();
                return;
            }
            if (target == "aiAssistant")
            {
                _aiHubMode = "assistant";
            }
            if (target == "signIn")
            {
                // يظهر هذا العنصر فقط عندما لا يوجد حساب مسجل على الجهاز.
                CloseDrawer();
                SignInAgain_Click(sender, e);
                return;
            }
            if (target == "chat" || target == "infoCenter")
            {
                _aiHubMode = target == "chat" ? "chat" : "info";
                Navigate("aiAssistant");
                var aiPage = PageHost == null ? null : PageHost.Content as AIHubView;
                if (aiPage != null) aiPage.SetMode(_aiHubMode);
                RefreshDrawerNavigation();
                CloseDrawer();
                return;
            }
            Navigate(target);
            CloseDrawer();
        }
        public void SetWorkspaceFocusMode(bool enabled)
        {
            _workspaceFocusMode = enabled;
            if (rootGrid == null || rootGrid.RowDefinitions.Count < 4) return;
            rootGrid.RowDefinitions[0].Height = enabled ? new GridLength(0) : new GridLength(50);
            rootGrid.RowDefinitions[1].Height = enabled ? new GridLength(0) : new GridLength(44);
            rootGrid.RowDefinitions[2].Height = enabled ? new GridLength(0) : GridLength.Auto;
            if (workspaceContentGrid != null)
                workspaceContentGrid.Margin = enabled ? new Thickness(3) : new Thickness(10, 6, 10, 9);
        }

        private System.Windows.Controls.ContentControl _accountStatementPage;

        /// <summary>يُرجع صفحة كشف الحساب ويستعيد قائمة الحسابات كما كانت.</summary>
        private void ReturnFromAccountStatement()
        {
            _accountStatementPage = null;
            _navigatingBack = true;
            try { Navigate("accounts"); }
            finally { _navigatingBack = false; }
            LoadRows();
        }

        /// <summary>
        /// دخول ناعم للشاشة: ظهور سريع مع انزلاق خفيف جداً من الأعلى.
        /// قصير جداً (150 مللي) حتى لا يُحسّ كتأخير؛ يقلّل «القفزة» عند تبديل الشاشات.
        /// </summary>
        private static void AnimateWorkspaceEntry(UIElement target)
        {
            if (target == null) return;
            try
            {
                var slide = new TranslateTransform(0, 10);
                target.RenderTransform = slide;
                target.BeginAnimation(UIElement.OpacityProperty,
                    new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
                slide.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(170)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            }
            catch { /* الحركة تجميلية فقط؛ لا يجوز أن تمنع فتح الشاشة. */ }
        }

        private void ShowBackBar(string caption)
        {
            if (btnGoBack == null) return;
            btnGoBack.Visibility = Visibility.Visible;
            btnGoBack.ToolTip = String.IsNullOrWhiteSpace(caption) ? "العودة خطوة واحدة إلى الشاشة السابقة" : ("رجوع من " + caption);
        }

        /// <summary>يعرض شريط الرجوع فقط عندما توجد شاشة سابقة فعلية في المكدّس.</summary>
        private void UpdateBackBar()
        {
            if (btnGoBack == null) return;
            // أثناء عرض صفحة فرعية (كشف الحساب) يبقى الزر ظاهراً باسم الصفحة.
            if (_accountStatementPage != null)
            {
                btnGoBack.Visibility = Visibility.Visible;
                btnGoBack.ToolTip = "العودة إلى قائمة الحسابات";
                return;
            }
            var canGoBack = _navigationHistory.Count > 0;
            btnGoBack.Visibility = canGoBack ? Visibility.Visible : Visibility.Collapsed;
            btnGoBack.ToolTip = canGoBack
                ? "العودة من " + (String.IsNullOrWhiteSpace(_sectionTitleText) ? _section : _sectionTitleText)
                : "لا توجد شاشة سابقة";
        }

        /// <summary>عنوان الشاشة الحالي كما يراه المستخدم، لتسمية شريط الرجوع.</summary>
        private string _sectionTitleText = "الرئيسية";

        /// <summary>زر «رجوع»: يرجع خطوة واحدة بلا إعادة كتابة المكدّس.</summary>
        private void GoBack_Click(object sender, RoutedEventArgs e)
        {
            if (_accountStatementPage != null) { ReturnFromAccountStatement(); return; }
            if (_navigationHistory.Count == 0) return;
            var target = _navigationHistory[_navigationHistory.Count - 1];
            _navigationHistory.RemoveAt(_navigationHistory.Count - 1);
            _navigatingBack = true;
            try { Navigate(target); }
            finally { _navigatingBack = false; }
        }

        private void Navigate(string section)
        {
            var requestedSection = String.IsNullOrWhiteSpace(section) ? "dashboard" : section;
            if (String.Equals(requestedSection, "warehouses", StringComparison.OrdinalIgnoreCase)) requestedSection = "products";
            if (!CanOpenSection(requestedSection))
            {
                MessageBox.Show("لا تملك الصلاحية اللازمة لفتح هذا القسم.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning);
                requestedSection = "dashboard";
            }
            if (_workspaceFocusMode)
            {
                SetWorkspaceFocusMode(false);
                var focusedInvoices = PageHost == null ? null : PageHost.Content as InvoicesView;
                if (focusedInvoices != null) focusedInvoices.ResetFocusModeUi();
                var focusedProducts = PageHost == null ? null : PageHost.Content as ProductsView;
                if (focusedProducts != null) focusedProducts.ResetFocusModeUi();
            }
            // المخازن جزء من شاشة المنتجات وليست شاشة مستقلة بقائمة بيانات عامة.
            if (String.Equals(section, "warehouses", StringComparison.OrdinalIgnoreCase)) section = "products";
            if (!_navigatingBack && !String.Equals(_section, requestedSection, StringComparison.Ordinal))
            {
                _navigationHistory.Add(_section);
                if (_navigationHistory.Count > 40) _navigationHistory.RemoveAt(0);
            }
            _section = requestedSection;
            section = requestedSection;
            if (_section == "dailyJournalEntries" && !HasAnyPermission("view_daily_journal", "manage_daily_journal"))
            { MessageBox.Show("لا تملك صلاحية عرض دفتر اليومية.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); _section = "dashboard"; }
            if (_section == "dailyTransactions" && !HasAnyPermission("view_transactions", "view_reports", "view_sales", "view_purchases", "view_accounts", "view_statements", "add_payments", "manage_expenses", "manage_cashboxes", "manage_daily_journal", "view_daily_journal", "manage_daily_closing", "view_daily_closing", "manage_service_orders", "stock_adjustment", "view_capital_report"))
            { MessageBox.Show("لا تملك صلاحية عرض المعاملات اليومية.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); _section = "dashboard"; }
            if (_section == "transactions" && !HasAnyPermission("view_transactions", "view_reports", "manage_daily_journal", "view_daily_journal", "manage_accounts", "view_accounts", "add_payments", "manage_expenses", "manage_cashboxes", "manage_daily_closing", "view_daily_closing", "view_sales", "view_purchases", "view_capital_report"))
            { MessageBox.Show("لا تملك صلاحية عرض القيود والمعاملات.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); _section = "dashboard"; }
            if (_section == "dailyClosings" && !HasAnyPermission("view_daily_closing", "manage_daily_closing"))
            { MessageBox.Show("لا تملك صلاحية عرض سجلات الإغلاق اليومي.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); _section = "dashboard"; }
            if (_section == "annualClosings" && !HasAnyPermission("view_annual_archive", "view_annual_closing", "perform_annual_closing"))
            { MessageBox.Show("لا تملك صلاحية عرض الأرشيف السنوي أو الإغلاق السنوي.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); _section = "dashboard"; }
            txtSearch.Text = ""; SetWorkspaceDateRange("", "");
            if (_section == "dailyTransactions")
            {
                var todayFilter = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                SetWorkspaceDateRange(todayFilter, todayFilter);
            }
            if (_section == "dailyJournalEntries") _dailyJournalStatusFilter = "all";
            if (_section == "accounts") { _accountCategoryFilter = "all"; _accountBalanceFilter = "all"; _accountSortFilter = "default"; }
            UpdateTopNavigation(_section);
            RefreshDrawerNavigation();
            invoiceSubTabs.Visibility = Visibility.Collapsed; // Invoice tabs are owned by InvoicesView.
            DashboardPanel.Visibility = Visibility.Collapsed;
            StatisticsPanel.Visibility = Visibility.Collapsed;
            DataPanel.Visibility = Visibility.Visible;
            var specializedPage = _section == "dashboard" || _section == "statistics" || _section == "aiAssistant" || _section == "systemStatus" || _section == "settings" || _section == "reports" || _section == "serviceOrders" || _section == "printingCopyRecordsV31" || _section == "products";
            WorkspaceToolbar.Visibility = specializedPage ? Visibility.Collapsed : Visibility.Visible;
            WorkspaceFilters.Visibility = specializedPage ? Visibility.Collapsed : Visibility.Visible;
            if (_section == "accounts")
            {
                // شاشة الحسابات لا تعرض أزرار «حساب جديد / عرض-تعديل / سند قبض» في الأعلى؛
                // إجراءات الحساب تظهر داخل كشف الحساب نفسه، والإنشاء من قائمة الفأرة الأيمن وبطاقة الرئيسية.
                WorkspaceToolbar.Visibility = Visibility.Collapsed;
                WorkspaceFilters.Visibility = Visibility.Collapsed;
            }
            if (_section == "transactions" || _section == "dailyTransactions")
            {
                // شاشة المعاملات تملك منتقي التاريخ وشريط الملخّص داخل الصفحة نفسها.
                WorkspaceFilters.Visibility = Visibility.Collapsed;
            }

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
                case "products": _collection = "products"; _productsArchivedMode = false; _sectionTitle("المنتجات والمخزون", "الأصناف والفئات والمخازن والباركود والكميات والأسعار"); break;
                case "stockAdjustment": _collection = "products"; _sectionTitle("التسوية الجردية", "التسويات المخزنية السابقة والجديدة"); break;
                case "transactions": _collection = "transactions"; _sectionTitle("القيود المحاسبية", "القيود المزدوجة اليدوية والسندات القابلة للتحرير"); break;
                case "dailyTransactions": _collection = "transactions"; _sectionTitle("المعاملات اليومية", "سجل موحّد للعمليات المالية الفعلية خلال الفترة المحددة"); break;
                case "dailyJournalEntries": _collection = "dailyJournalEntries"; _sectionTitle("دفتر اليومية", "تذكيرات والتزامات يومية مستقلة عن القيود المالية"); break;
                case "dailyClosings": _collection = "dailyClosings"; _sectionTitle("الإقفالات اليومية", "سجلات الإقفال اليومية"); break;
                case "serviceOrders": _collection = "serviceOrders"; _sectionTitle("طلبات البرمجة والصيانة", "سجلات طلبات الخدمة"); break;
                case "printingCopyRecordsV31": _collection = "printingCopyRecordsV31"; _sectionTitle("الطباعة والتصوير", "سجلات عمليات الطباعة والتصوير"); break;
                case "users": _collection = "users"; _sectionTitle("المستخدمون والصلاحيات", "مستخدمو الغرفة السحابية"); break;
                case "devices": _collection = "devices"; _sectionTitle("الأجهزة المتصلة", "الأجهزة المسجلة في الغرفة السحابية"); break;
                case "auditLogs": _collection = "auditLogs"; _sectionTitle("سجل التدقيق", "العمليات الإدارية المسجلة"); break;
                case "annualClosings": _collection = "annualClosings"; _sectionTitle("الأرشيف السنوي", "سجلات الإقفال السنوي"); break;
                case "settings": _collection = "store"; _sectionTitle("الإعدادات", "إعدادات المحل والحساب المحلي"); break;
                case "reports": _collection = "transactions"; _sectionTitle("التقارير", "18 نوع تقرير محلي؛ دقة كل مؤشر تعتمد على اكتمال سجلات المصدر المستوردة"); break;
                case "aiAssistant": _collection = ""; _sectionTitle("المساعد الذكي", "تحليل محاسبي محلي من بيانات SQLite؛ موصل المزود الخارجي اختياري"); break;
                case "systemStatus": _collection = ""; _sectionTitle("الحالة والمعلومات", "حالة SQLite والمزامنة والجهاز"); break;
                default: _collection = "products"; _sectionTitle("البيانات", _collection); break;
            }

            if (_section == "serviceOrders") _serviceStatusFilter = "all";
            if (btnExport != null)
            {
                btnExport.Content = _section == "accounts" ? "تصدير الحسابات PDF" :
                    _section == "dailyClosings" ? "تقرير الإغلاق PDF" :
                    _section == "annualClosings" ? "تقرير الإغلاق السنوي PDF" : "تصدير PDF";
                btnExport.ToolTip = "تصدير السجلات والنتائج المعروضة إلى تقرير PDF عربي متعدد الصفحات بخطوط جدول واضحة";
                btnExport.IsEnabled = _session.Can("export_share_pdf");
            }
            UpdateBackBar();
            var page = CreateWorkspacePage(_section);
            var dailyTransactionsPage = page as DailyTransactionsView;
            if (dailyTransactionsPage != null)
            {
                dailyTransactionsPage.SetTitle(_section == "transactions" ? "القيود المحاسبية" : "المعاملات اليومية");
                dailyTransactionsPage.SetDateRange(WorkspaceDateText(dpDateFrom), WorkspaceDateText(dpDateTo));
            }
            PageHost.Content = page;
            AnimateWorkspaceEntry(PageHost);
            ApplyDensityRecursive(PageHost);
            if (_darkTheme) ApplyThemeRecursive(PageHost);
            var pageWithGrid = page as IWorkspaceRecordsPage;
            if (pageWithGrid != null && pageWithGrid.RecordsGrid != null)
            {
                // ReportsView owns a filtered ICollectionView; do not replace it with the
                // workspace's general _rows collection or its search/footer will appear empty.
                if (!(page is ReportsView) && !(page is ProductsView) && !(page is InvoicesView)) pageWithGrid.RecordsGrid.ItemsSource = _rows;
                pageWithGrid.RecordsGrid.SelectionChanged += DataGrid_SelectionChanged;
                if (!(page is AccountsView)) pageWithGrid.RecordsGrid.MouseDoubleClick += DataGrid_DoubleClick;
            }
            WirePageEvents(page);
            var accountsPage = page as AccountsView;
            if (accountsPage != null)
            {
                accountsPage.SetCustomCategories((ReadStore()["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>());
            }
            if (_collection.Length > 0) LoadRows();
            if (page is DashboardView) SafeFireAndForget(LoadDashboardAsync(), "تحديث الرئيسية");
            else if (page is StatisticsView) SafeFireAndForget(LoadStatisticsAsync(), "تحديث الإحصائيات");
            else if (page is ReportsView) RunActiveReport((ReportsView)page);
            else if (page is StatusView) UpdateStatusPage((StatusView)page);
            else if (page is AIHubView) FillAiHubInfo((AIHubView)page);

            var invoiceCreate = _section == "sales" ? HasPermission("create_sales") || HasPermission("edit_delete_sales") :
                _section == "wholesale" ? HasPermission("manage_wholesale_sales") || HasPermission("create_sales") :
                _section == "purchases" ? HasPermission("create_purchases") || HasPermission("edit_delete_purchases") :
                _section == "returns" ? HasPermission("manage_returns") : false;
            var canCreateQuotation = _section == "quotations" && (HasPermission("create_sales") || HasPermission("edit_delete_sales"));
            var canCreateAccount = _section == "accounts" && CanCreateAccountInSelectedCategory();
            var canManageJournal = _section == "dailyJournalEntries" && HasPermission("manage_daily_journal");
            var canCreateAccountingEntry = _section == "transactions" && HasPermission("manage_daily_journal");
            btnNew.IsEnabled = (_collection == "products" && _section == "products" && HasPermission("manage_products")) || (_collection == "invoices" && invoiceCreate) || canCreateQuotation || canCreateAccount || canManageJournal || canCreateAccountingEntry;
            btnNew.Content = _section == "returns" ? "إنشاء مرتجع للفاتورة المحددة" : _section == "wholesale" ? "فاتورة جملة جديدة" : _collection == "invoices" ? "فاتورة جديدة" : _collection == "quotations" ? "عرض سعر جديد" : _collection == "accounts" ? "حساب جديد" : _section == "transactions" ? "قيد محاسبي جديد" : _section == "dailyJournalEntries" ? "تذكير يومية جديد" : "إضافة صنف جديد";
            // المعاملات اليومية: يبقى زر «عرض / تعديل» فقط؛ لا زر إضافة عام.
            btnNew.Visibility = _section == "dailyTransactions" ? Visibility.Collapsed : Visibility.Visible;
            btnConvertQuotation.Visibility = _collection == "quotations" ? Visibility.Visible : Visibility.Collapsed;
            btnConvertQuotation.IsEnabled = false;
            btnVoucher.Visibility = _section == "accounts" ? Visibility.Visible : Visibility.Collapsed;
            // شاشات المعاملات والحسابات لها أدواتها الخاصة داخل الصفحة، فلا زر حذف مكرر في الشريط.
            btnDelete.Visibility = _section == "dailyTransactions" || _section == "accounts" ? Visibility.Collapsed : Visibility.Visible;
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
            if (_collection == "dailyJournalEntries") txtSectionSubtitle.Text = "دفتر ملاحظات وتذكيرات مستقل؛ تعليم السجل كمسدد لا ينشئ قيداً محاسبياً أو يغيّر الصندوق.";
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
                case "products": return new ProductsView();
                case "stockAdjustment": return new StockAdjustmentView();
                case "transactions": case "dailyTransactions": return new DailyTransactionsView();
                case "dailyJournalEntries": return new JournalView();
                case "dailyClosings": return new DailyClosingsView();
                case "serviceOrders": return new ServiceOrdersView();
                case "printingCopyRecordsV31": return new PrintingCopyingView();
                case "reports": return new ReportsView();
                case "settings": return new SettingsView();
                case "aiAssistant": return new AIHubView();
                case "systemStatus": case "users": case "devices": case "auditLogs": case "annualClosings": return new StatusView();
                default: return new StatusView();
            }
        }

        /// <summary>بطاقة معلومات الجهاز والحساب داخل مركز المعلومات.</summary>
        private void FillAiHubInfo(AIHubView hub)
        {
            if (hub == null) return;
            var device = _sessions == null ? "وضع محلي" : _sessions.CurrentDeviceId;
            var account = _session == null ? "—" : (_session.Name ?? _session.Email) + " • " + _session.RoleLabel;
            string store;
            try { store = (ReadStore()["settings"] ?? new JObject())["storeName"] + ""; } catch { store = ""; }
            string data;
            try
            {
                var files = System.IO.Directory.Exists(AppDomain.CurrentDomain.BaseDirectory + "Data")
                    ? System.IO.Directory.GetFiles(AppDomain.CurrentDomain.BaseDirectory + "Data", "*.db", System.IO.SearchOption.AllDirectories).Length : 0;
                data = _collection + " • " + _rows.Count.ToString("N0", CultureInfo.InvariantCulture) + " سجل معروض";
            }
            catch { data = "SQLite محلي"; }
            hub.SetInfoSnapshot(device, account, String.IsNullOrWhiteSpace(store) ? "محاسب الراشدي" : store, data);
        }

        private void WirePageEvents(UserControl page)
        {
            var hub = page as AIHubView;
            if (hub != null)
            {
                hub.ModeChanged += mode => { _aiHubMode = mode; RefreshDrawerNavigation(); };
                // إعادة فتح الشاشة تحافظ على الوضع الذي اختاره المستخدم من القائمة الجانبية.
                hub.SetMode(_aiHubMode);
            }
            var accounts = page as AccountsView;
            if (accounts != null)
            {
                accounts.CategorySelected += tag =>
                {
                    _accountCategoryFilter = String.IsNullOrWhiteSpace(tag) ? "all" : tag.Trim();
                    if (_accountCategoryFilter == "archived") _accountBalanceFilter = "all";
                    LoadRows();
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        var activeAccountsPage = PageHost.Content as AccountsView;
                        if (activeAccountsPage != null)
                        {
                            activeAccountsPage.SetSelectedCategory(_accountCategoryFilter, _accountCategoryFilter, _accountCategoryFilter == "archived", activeAccountsPage.IsListMode);
                            activeAccountsPage.FocusAccountList();
                        }
                    }), System.Windows.Threading.DispatcherPriority.Loaded);
                };
                accounts.BalanceFilterSelected += tag =>
                {
                    _accountBalanceFilter = String.IsNullOrWhiteSpace(tag) ? "all" : tag.Trim();
                    var view = PageHost == null ? null : PageHost.Content as AccountsView;
                    if (view != null) view.SetActiveBalanceFilter(_accountBalanceFilter);
                    LoadRows();
                };
                accounts.SortSelected += tag => { _accountSortFilter = String.IsNullOrWhiteSpace(tag) ? "default" : tag.Trim(); LoadRows(); };
                accounts.AccountActionRequested += HandleAccountAction;
                accounts.AccountOpenRequested += row =>
                {
                    if (row == null) return;
                    if (Dispatcher.CheckAccess()) OpenAccountRow(row);
                    else Dispatcher.BeginInvoke(new Action(() => OpenAccountRow(row)), System.Windows.Threading.DispatcherPriority.Normal);
                };
                accounts.AccountSearchRequested += query =>
                {
                    var value = query ?? String.Empty;
                    if (!String.Equals(txtSearch.Text ?? String.Empty, value, StringComparison.Ordinal)) txtSearch.Text = value;
                };
                accounts.CreateAccountRequested += (s, e) => CreateAccountFromAccountsView();
                accounts.QuickDailyExpenseRequested += note => OpenQuickDailyExpense(note);
                accounts.SetQuickExpenseAvailability(HasPermission("manage_expenses"));
                accounts.CreateCustomCategoryRequested += (s, e) =>
                {
                    if (!_session.IsOwner || _session.IsSubUser || !HasPermission("manage_accounts")) { MessageBox.Show("إنشاء التصنيفات المخصصة متاح لمالك المتجر المخوّل بإدارة الحسابات."); return; }
                    var editor = new CustomAccountCategoryEditorWindow() { Owner = this };
                    if (editor.ShowDialog() == true)
                    {
                        try { _workspace.SaveCustomAccountCategory(editor.Category); LoadRows(); var view = PageHost.Content as AccountsView; if (view != null) view.SetCustomCategories(ReadStore()["customAccountCategories"] as JArray == null ? new List<JObject>() : ((JArray)ReadStore()["customAccountCategories"]).OfType<JObject>()); }
                        catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ التصنيف", ex, "تعذر حفظ التصنيف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                    }
                };
                accounts.EditCustomCategoryRequested += categoryId =>
                {
                    if (!_session.IsOwner || _session.IsSubUser || !HasPermission("manage_accounts")) return;
                    var categories = ReadStore()["customAccountCategories"] as JArray ?? new JArray();
                    var current = categories.OfType<JObject>().FirstOrDefault(x => (string)x["id"] == categoryId);
                    if (current == null) return;
                    var editor = new CustomAccountCategoryEditorWindow(current) { Owner = this };
                    if (editor.ShowDialog() == true)
                    {
                        try { _workspace.SaveCustomAccountCategory(editor.Category); LoadRows(); }
                        catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر تعديل التصنيف", ex, "تعذر تعديل التصنيف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                    }
                };
                accounts.ArchiveCustomCategoryRequested += categoryId =>
                {
                    if (!_session.IsOwner || _session.IsSubUser || !HasPermission("manage_accounts")) return;
                    if (MessageBox.Show("سيتم إخفاء التصنيف من قائمة الإنشاء مع إبقاء الحسابات والسجلات التاريخية. هل تريد الأرشفة؟", "أرشفة تصنيف", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                    try { _workspace.SetCustomAccountCategoryArchived(categoryId, true); LoadRows(); var view = PageHost.Content as AccountsView; if (view != null) view.SetCustomCategories((ReadStore()["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>()); }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر أرشفة التصنيف", ex, "تعذر أرشفة التصنيف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                };
                accounts.RestoreCustomCategoryRequested += categoryId =>
                {
                    if (!_session.IsOwner || _session.IsSubUser || !HasPermission("manage_accounts")) { MessageBox.Show("لا تملك صلاحية استعادة التصنيفات المخصصة."); return; }
                    try
                    {
                        _workspace.SetCustomAccountCategoryArchived(categoryId, false);
                        LoadRows();
                        var view = PageHost.Content as AccountsView;
                        if (view != null) view.SetCustomCategories((ReadStore()["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>());
                    }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر استعادة التصنيف", ex, "تعذر استعادة التصنيف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                };
                accounts.DeleteCustomCategoryRequested += categoryId =>
                {
                    if (!_session.IsOwner || _session.IsSubUser || !HasPermission("manage_accounts")) return;
                    if (MessageBox.Show("سيتم نقل الحسابات المرتبطة إلى العملاء أو الموردين حسب طبيعة التصنيف ثم حذف التصنيف. هل تريد المتابعة؟", "حذف تصنيف مخصص", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                    try { _workspace.DeleteCustomAccountCategory(categoryId); _accountCategoryFilter = "all"; LoadRows(); var view = PageHost.Content as AccountsView; if (view != null) view.SetCustomCategories((ReadStore()["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>()); }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف التصنيف", ex, "تعذر حذف التصنيف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                };
            }
            var invoices = page as InvoicesView;
            if (invoices != null)
            {
                invoices.SectionSelected += Navigate;
                invoices.SetDateRange(WorkspaceDateText(dpDateFrom), WorkspaceDateText(dpDateTo));
                invoices.SetQuotationMode(_collection == "quotations");
                invoices.SetPaymentFilter(_invoicePaymentFilter);
                invoices.SetStatusFilter(_invoiceStatusFilter);
                invoices.PaymentFilterSelected += filter => { _invoicePaymentFilter = String.IsNullOrWhiteSpace(filter) ? "all" : filter; LoadRows(); };
                invoices.StatusFilterSelected += filter => { _invoiceStatusFilter = String.IsNullOrWhiteSpace(filter) ? "all" : filter; LoadRows(); };
                invoices.DateRangeChanged += (from, to) =>
                {
                    SetWorkspaceDateRange(from, to);
                    LoadRows();
                };
            }
            var products = page as ProductsView;
            if (products != null)
            {
                products.ExportRequested += (s, e) => ExportProductsPdf(products);
                products.AttachRows(_rows);
                products.SetProductContext(ReadObjects("products").ToList());
                var store = ReadStore();
                var deletedCategories = new HashSet<string>((store["deletedProductCategoriesV37"] as JArray ?? new JArray()).Select(x => x.ToString()), StringComparer.OrdinalIgnoreCase);
                var categories = (store["productCategories"] as JArray ?? new JArray("عام"))
                    .Select(x => x.ToString()).Where(x => !deletedCategories.Contains(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var warehouses = _workspace.ReadCollection("warehouses")
                    .Where(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived"))
                    .Select(w => new KeyValuePair<string, string>((string)w["id"] ?? String.Empty, (string)w["name"] ?? (string)w["id"] ?? String.Empty)).ToList();
                products.SetFilterOptions(categories, warehouses);
                products.SetPermissions(HasPermission("manage_products"), HasPermission("view_product_cost"), HasPermission("stock_adjustment"), HasPermission("export_share_pdf"));
                products.CreateProductRequested += (s, e) => { if (HasPermission("manage_products")) New_Click(this, new RoutedEventArgs()); };
                products.CreateCompositeRequested += (s, e) => OpenCompositeProductEditor(null);
                products.ManageWarehousesRequested += (s, e) => OpenWarehouseManager();
                products.ManageCategoriesRequested += (s, e) => OpenProductCategoryManager();
                products.MovementRequested += (s, e) =>
                {
                    var selectedProduct = products.SelectedProduct;
                    if (selectedProduct == null) { MessageBox.Show("حدد صنفاً أولاً لعرض حركته.", "حركة الصنف", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                    try
                    {
                        var product = JObject.Parse(selectedProduct.RawJson);
                        var movementWindow = new ProductMovementWindow(product, _workspace.ReadCollection("stockMovements"), _workspace.ReadCollection("warehouses"), ReadStore(), _session.Name, HasPermission("export_share_pdf")) { Owner = this };
                        movementWindow.ShowDialog();
                    }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر عرض حركة الصنف", ex, "تعذر عرض حركة الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                };
                products.StockAdjustmentRequested += (s, e) => OpenProductStockAdjustment(products);
                products.EditProductRequested += (s, e) => EditSelected();
                products.WarehouseTransferRequested += (s, e) => OpenWarehouseTransfer();
                products.BarcodeScanned += (s, code) => HandleProductBarcodeScan(code);
                products.ArchivedModeChanged += (s, e) => { _productsArchivedMode = products.ShowArchived; LoadRows(); };
                products.ArchiveProductRequested += (s, e) => { if (RequireSensitiveActionPin("أرشفة الصنف")) ArchiveSelectedProduct(); };
                products.DeleteProductRequested += (s, e) => { if (RequireSensitiveActionPin("حذف الصنف")) DeleteSelectedProduct(); };
                products.RestoreProductRequested += (s, e) => RestoreSelectedProduct();
            }
            var adjustment = page as StockAdjustmentView;
            if (adjustment != null) adjustment.NewAdjustmentRequested += (s, e) => StockAdjust_Click(this, new RoutedEventArgs());
            var report = page as ReportsView;
            if (report != null)
            {
                if (_lastReportFromDate.Length > 0 && _lastReportToDate.Length > 0)
                    report.SetDateRange(_lastReportFromDate, _lastReportToDate);
                report.ApplyReportPermissions(HasPermission("view_reports"), HasPermission("view_capital_report"), HasPermission("manage_cashboxes"));
                _activeReportKey = report.SelectedReportKey;
                report.ReportSelected += key => { _activeReportKey = key; RunActiveReport(report); };
                report.RunRequested += (s, e) => RunActiveReport(report);
                report.ExportRequested += (s, e) => ExportActiveReportPdf(report);
            }
            var dailyTransactions = page as DailyTransactionsView;
            if (dailyTransactions != null)
            {
                dailyTransactions.DateRangeChanged += (from, to) =>
                {
                    SetWorkspaceDateRange(from, to);
                    LoadRows();
                };
            }
            var stats = page as StatisticsView;
            if (stats != null)
            {
                stats.OpenReportsRequested += (s, e) => Navigate("reports");
                stats.DateRangeChanged += (from, to) => SafeFireAndForget(LoadStatisticsAsync(), "تحديث الإحصائيات");
            }
            var accountsView = page as AccountsView;
            if (accountsView != null)
            {
                var customCats = ReadStore()["customAccountCategories"] as JArray ?? new JArray();
                accountsView.SetCustomCategories(customCats.OfType<JObject>());
            }
            var serviceOrders = page as ServiceOrdersView;
            if (serviceOrders != null)
            {
                serviceOrders.NewRequested += async (s, e) =>
                {
                    if (!HasPermission("manage_service_orders")) { MessageBox.Show("لا تملك صلاحية إدارة طلبات البرمجة والصيانة."); return; }
                    var editor = new ServiceOrderEditorWindow() { Owner = this };
                    if (editor.ShowDialog() == true)
                    {
                        try { _workspace.SaveServiceOrder(editor.Order, _session.Name); LoadRows(); await TrySyncAsync(false); }
                        catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ طلب الخدمة", ex, "تعذر حفظ طلب الخدمة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                    }
                };
                serviceOrders.PhoneProgrammingRequested += async (s, e) =>
                {
                    if (!HasPermission("manage_service_orders")) { MessageBox.Show("لا تملك صلاحية إدارة طلبات البرمجة والصيانة."); return; }
                    var phoneWindow = new PhoneProgrammingWindow() { Owner = this };
                    phoneWindow.DeviceServiceOrderRequested += async (device, notes) => await CreateServiceOrderAsync(device, "طلب صيانة / برمجة جوال", notes);
                    phoneWindow.Show();
                    await Task.FromResult(0);
                };
                serviceOrders.EditRequested += (s, e) => EditSelected();
                serviceOrders.DeleteRequested += async (s, e) => await DeleteServiceOrderOrPrintingAsync();
                serviceOrders.DailyInvoiceRequested += (s, e) => OpenDailyServicesInvoice();
                serviceOrders.StatusRequested += async newStatus =>
                {
                    if (!HasPermission("manage_service_orders")) { MessageBox.Show("لا تملك صلاحية تغيير حالة الطلب."); return; }
                    var selected = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
                    if (selected == null) { MessageBox.Show("حدد طلباً أولاً."); return; }
                    try
                    {
                        var order = JObject.Parse(selected.RawJson);
                        order["status"] = newStatus;
                        if (newStatus == "delivered") order["deliveredDate"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        _workspace.SaveServiceOrder(order, _session.Name); LoadRows(); await TrySyncAsync(false);
                    }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر تغيير حالة الطلب", ex, "تعذر تغيير حالة الطلب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                };
                serviceOrders.FilterRequested += (filter, query) =>
                {
                    if (filter == "search") { if (!String.Equals(txtSearch.Text, query ?? String.Empty, StringComparison.Ordinal)) txtSearch.Text = query ?? String.Empty; return; }
                    _serviceStatusFilter = String.IsNullOrWhiteSpace(filter) ? "all" : filter;
                    LoadRows();
                };
            }
            var printing = page as PrintingCopyingView;
            if (printing != null)
            {
                printing.SaveRequested += async (s, e) =>
                {
                    if (!HasPermission("manage_service_orders")) { MessageBox.Show("لا تملك صلاحية تسجيل عمليات الطباعة والتصوير."); return; }
                    double price; int papers;
                    if (!MoneyMath.TryParseDoubleInput(printing.Price, out price) || price <= 0 ||
                        !MoneyMath.TryParseIntInput(printing.PaperCount, out papers) || papers < 1)
                    { MessageBox.Show("أدخل مبلغاً أكبر من صفر وعدد أوراق صحيحاً."); return; }
                    var record = new JObject { ["id"] = printing.RecordId ?? String.Empty, ["price"] = price, ["paperCount"] = papers,
                        ["notes"] = printing.Notes ?? String.Empty, ["date"] = printing.Date, ["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) };
                    try { _workspace.SavePrintingCopyRecord(record, _session.Name); printing.ClearEditor(); LoadRows(); await TrySyncAsync(false); }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ عملية الطباعة", ex, "تعذر حفظ عملية الطباعة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                };
                printing.EditRequested += (s, e) => EditSelected();
                printing.DeleteRequested += async (s, e) => await DeleteServiceOrderOrPrintingAsync();
                printing.DailyInvoiceRequested += (s, e) => OpenDailyServicesInvoice();
            }
            var journal = page as JournalView;
            if (journal != null)
            {
                journal.FilterSelected += filter =>
                {
                    if (filter == "today")
                    {
                        var today = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        SetWorkspaceDateRange(today, today);
                    }
                    else if (filter == "yesterday")
                    {
                        var yesterday = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        SetWorkspaceDateRange(yesterday, yesterday);
                    }
                    else if (filter == "week")
                    {
                        var weekStart = DateTime.Today.AddDays(-(((int)DateTime.Today.DayOfWeek + 6) % 7));
                        SetWorkspaceDateRange(weekStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    }
                    else if (filter == "month")
                    {
                        var monthStart = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
                        SetWorkspaceDateRange(monthStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    }
                    else if (filter == "all") SetWorkspaceDateRange("", "");
                    else if (filter == "all_status" || filter == "unpaid" || filter == "partially_paid" || filter == "paid")
                        _dailyJournalStatusFilter = filter == "all_status" ? "all" : filter;
                    LoadRows();
                };
            }
            var settings = page as SettingsView;
            if (settings != null)
            {
                settings.SetStoreSnapshot(ReadStore());
                settings.SetDarkTheme(_darkTheme);
                settings.SetLocalValue("darkMode", _darkTheme ? "1" : "0");
                settings.SetLocalValue("themeColor", _themeColor);
                settings.SetLocalValue("fontSize", _fontSizePreference);
                settings.SetLocalValue("uiDensity", _uiDensityPreference);
                settings.SetLocalValue("smallScreenMode", _smallScreenMode ? "1" : "0");
                var cashboxLookups = ReadObjects("accounts").Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")) && new[] { "cashbox", "bank", "wallet" }.Contains((string)a["category"] ?? ""))
                    .Select(a => new KeyValuePair<string, string>((string)a["id"] ?? "", (string)a["name"] ?? (string)a["id"] ?? "")).Where(x => !String.IsNullOrWhiteSpace(x.Key)).ToList();
                var warehouseLookups = ReadObjects("warehouses").Where(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived"))
                    .Select(w => new KeyValuePair<string, string>((string)w["id"] ?? "", (string)w["name"] ?? (string)w["id"] ?? "")).Where(x => !String.IsNullOrWhiteSpace(x.Key)).ToList();
                settings.SetLookupOptions(cashboxLookups, warehouseLookups);
                settings.SetSectionPermissions(_session == null || !_session.IsSubUser || _session.IsOwner,
                    HasPermission("manage_trash_archive"), HasPermission("manage_backups"));
                settings.SetLocalValue("deviceId", _sessions == null ? "غير متاح" : _sessions.CurrentDeviceId);
                settings.SetLocalValue("localDatabasePath", _local.DatabasePath);
                settings.SetLocalValue("accountName", _session == null ? "غير متاح" : (_session.Name ?? ""));
                settings.SetLocalValue("accountEmail", _session == null ? "غير متاح" : (_session.Email ?? "حساب محلي"));
                settings.SetLocalValue("accountRoom", _session == null || _session.IsLocal ? "حساب محلي دون غرفة سحابية" : (_session.OwnerRoomKey ?? "غير محدد"));
                settings.SetLocalValue("geminiApiKey", ReadProtectedSetting("settings.geminiApiKey"));
                settings.SetLocalValue("pinEnabled", PinLockWindow.IsPinEnabled(_local) ? "مفعل" : "غير مفعل");
                settings.SetLocalValue("autoLockOnStart", _local.GetMeta("settings.autoLockOnStart") ?? "0");
                settings.SetLocalValue("autoLockMinutes", _local.GetMeta("settings.autoLockMinutes") ?? "0");
                settings.SaveRequested += (s, e) => SaveSettings(settings);
                settings.PinRequested += (s, e) => ChangePin_Click();
                settings.LockRequested += (s, e) => LockApp_Click(this, new RoutedEventArgs());
                settings.BackupRequested += async (s, e) => await BackupCoreAsync();
                settings.RestoreRequested += async (s, e) => await RestoreBackupCoreAsync();
                settings.DiagnosticsRequested += (s, e) => RunLocalDiagnostics();
                settings.ShowSectionNotice(settings.SelectedSection);
                settings.UsersRequested += (s, e) => OpenUsersPermissions();
                settings.AccountProfileRequested += async (s, e) => await EditAccountProfileAsync(settings);
                settings.SystemToolsRequested += (s, e) => OpenWarehouseManager();
                settings.SystemDevicesRequested += (s, e) => Navigate("devices");
            }
            var ai = page as AIHubView;
            if (ai != null) ai.PromptSubmitted += prompt =>
            {
                try
                {
                    var answer = LocalAssistantEngine.Answer(prompt, _workspace.ReadCollection("accounts"), _workspace.ReadCollection("transactions"),
                        _workspace.ReadCollection("invoices"), _workspace.ReadCollection("products"), _workspace.ReadCollection("stockMovements"),
                        _workspace.ReadCollection("serviceOrders"), _workspace.ReadCollection("printingCopyRecordsV31"), _workspace.ReadStore(), _workspace.ReadCollection("dailyClosings"));
                    ai.AddAnswer(answer);
                }
                catch (Exception ex) { ai.AddAnswer("تعذر تحليل البيانات المحلية: " + ex.Message); }
            };
            var status = page as StatusView;
            if (status != null)
            {
                status.NavigateSettings = () => Navigate("settings");
                status.SyncRequested += async (s, e) => await TrySyncAsync(true);
                status.PinRequested += (s, e) => ChangePin_Click();
                status.LockRequested += (s, e) => LockApp_Click(this, new RoutedEventArgs());
                status.ShowAnnualClose(_section == "annualClosings" && _session.IsOwner && !_session.IsSubUser);
                status.AnnualCloseRequested += async (s, e) => await PerformAnnualClosingAsync();
            }
            var dashboard = page as DashboardView;
            if (dashboard != null)
            {
                dashboard.NavigateRequested += Navigate;
                dashboard.NewRequested += target => { Navigate(target); if (btnNew.IsEnabled) New_Click(this, new RoutedEventArgs()); };
                dashboard.DailyClosingRequested += () => DailyClosing_Click(this, new RoutedEventArgs());
                dashboard.SetSectionPermissions(
                    HasAnyPermission("view_daily_journal", "manage_daily_journal"),
                    HasAnyPermission("view_transactions", "view_reports", "view_sales", "view_purchases", "view_accounts", "view_statements", "add_payments", "manage_expenses", "manage_cashboxes", "manage_daily_journal", "view_daily_journal", "manage_daily_closing", "view_daily_closing", "manage_service_orders", "stock_adjustment", "view_capital_report"),
                    HasAnyPermission("view_daily_closing", "manage_daily_closing"));
            }
        }

        private async Task PerformAnnualClosingAsync()
        {
            if (!_session.IsOwner || _session.IsSubUser)
            {
                MessageBox.Show("تنفيذ الإغلاق السنوي متاح لمالك المتجر فقط.", "صلاحيات الإغلاق السنوي", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try
            {
                var store = ReadStore();
                var annual = store["annualClosings"] as JArray;
                if (annual == null && store["annualClosings"] != null && store["annualClosings"].Type == JTokenType.String)
                {
                    try { annual = JArray.Parse(store["annualClosings"].ToString()); } catch { annual = new JArray(); }
                }
                var invoices = new JArray(ReadObjects("invoices").Select(x => x.DeepClone()));
                var transactions = new JArray(ReadObjects("transactions").Select(x => x.DeepClone()));
                var dailyClosings = new JArray(ReadObjects("dailyClosings").Select(x => x.DeepClone()));
                var year = AnnualClosingEngine.NextEligibleYear(store, annual ?? new JArray(), invoices, transactions, dailyClosings, DateTime.Today);
                var estimate = _workspace.PreviewAnnualClosing(year, DateTime.Today);
                if (estimate == null || !estimate.CanClose)
                {
                    MessageBox.Show(estimate == null ? "تعذر إعداد معاينة الإغلاق السنوي." : estimate.BlockReason, "الإغلاق السنوي غير متاح", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var confirmation = new AnnualClosingConfirmWindow(estimate) { Owner = this };
                if (confirmation.ShowDialog() != true) return;
                var record = _workspace.PerformAnnualClosing(year, confirmation.TypedYear, _session.Name, _session.IsOwner && !_session.IsSubUser);
                LoadRows();
                MessageBox.Show("تم إغلاق السنة " + year.ToString(CultureInfo.InvariantCulture) + " وحفظ سجل الإقفال وترحيل الأرصدة وقفل حركات الفترة محلياً.", "تم الإغلاق السنوي", MessageBoxButton.OK, MessageBoxImage.Information);
                await TrySyncAsync(false);
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تنفيذ الإغلاق السنوي", ex, "تعذر تنفيذ الإغلاق السنوي. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى.");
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

        private async Task EditAccountProfileAsync(SettingsView settingsView)
        {
            if (_session == null || _session.IsLocal)
            {
                if (settingsView != null) settingsView.SetStatus("ملف حساب الدخول السحابي غير متاح في وضع العمل المحلي.");
                return;
            }
            var dialog = new AccountProfileWindow(_session.Name, _session.Email) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            try
            {
                if (_sessions == null) throw new InvalidOperationException("خدمة الحساب غير متاحة.");
                await _sessions.UpdateAccountProfileAsync(_session, dialog.DisplayName, dialog.CurrentPassword, dialog.NewPassword);
                txtUser.Text = (_session.Name ?? _session.Email) + " • " + _session.RoleLabel;
                if (txtDrawerAccountName != null) txtDrawerAccountName.Text = _session.Name ?? "الحساب الحالي";
                if (txtDrawerAccountEmail != null) txtDrawerAccountEmail.Text = _session.Email ?? "";
                if (settingsView != null)
                {
                    settingsView.SetLocalValue("accountName", _session.Name ?? "");
                    settingsView.SetLocalValue("accountEmail", _session.Email ?? "");
                    settingsView.SetStatus("تم تحديث اسم الحساب وبيانات تسجيل الدخول بنجاح.");
                }
            }
            catch (Exception ex)
            {
                if (settingsView != null) settingsView.SetStatus("تعذر تحديث الحساب: " + ex.Message);
                else Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("الحساب والملف الشخصي", ex, "تعذّر تحميل بيانات الحساب. جرّب مرة أخرى.");
            }
        }

        private void SaveSettings(SettingsView view)
        {
            try
            {
                if (view == null) return;
                if (!HasPermission("access_settings")) throw new InvalidOperationException("لا تملك صلاحية الدخول إلى إعدادات التطبيق.");
                var patch = view.BuildStorePatch();
                var requestedCategories = patch["productCategories"] as JArray;
                if (requestedCategories != null) patch.Remove("productCategories");
                if (view.SelectedSection == "personal" && String.IsNullOrWhiteSpace((string)patch["name"]))
                    throw new InvalidOperationException("اسم المحل إلزامي.");
                if (patch["taxRate"] != null && (double)patch["taxRate"] < 0d || patch["taxRate"] != null && (double)patch["taxRate"] > 100d)
                    throw new InvalidOperationException("نسبة الضريبة يجب أن تكون بين 0 و100.");
                var localSettings = view.BuildLocalSettings();
                if (requestedCategories != null) ApplySettingsProductCategoryChanges(requestedCategories);
                foreach (var setting in localSettings)
                {
                    view.SetLocalValue(setting.Key, setting.Value);
                    if (setting.Key == "geminiApiKey")
                    {
                        _local.SetMeta("settings.geminiApiKey", ProtectSetting(setting.Value));
                    }
                    else if (setting.Key == "darkMode")
                    {
                        _local.SetMeta("ui.darkTheme", setting.Value);
                        _darkTheme = setting.Value == "1";
                    }
                    else
                    {
                        _local.SetMeta("settings." + setting.Key, setting.Value);
                        if (setting.Key == "themeColor") _themeColor = setting.Value;
                        else if (setting.Key == "fontSize") _fontSizePreference = setting.Value;
                        else if (setting.Key == "uiDensity") _uiDensityPreference = setting.Value;
                        else if (setting.Key == "smallScreenMode") _smallScreenMode = setting.Value == "1";
                    }
                }
                if (patch["darkMode"] != null)
                {
                    _darkTheme = patch["darkMode"].Value<bool>();
                    _local.SetMeta("ui.darkTheme", _darkTheme ? "1" : "0");
                }
                if (patch["themeColor"] != null) { _themeColor = patch["themeColor"].ToString(); _local.SetMeta("settings.themeColor", _themeColor); }
                if (patch["fontSize"] != null) { _fontSizePreference = patch["fontSize"].ToString(); _local.SetMeta("settings.fontSize", _fontSizePreference); }
                if (patch["uiDensity"] != null) { _uiDensityPreference = patch["uiDensity"].ToString(); _local.SetMeta("settings.uiDensity", _uiDensityPreference); }
                if (patch["smallScreenMode"] != null) { _smallScreenMode = patch["smallScreenMode"].Value<bool>(); _local.SetMeta("settings.smallScreenMode", _smallScreenMode ? "1" : "0"); }
                if (patch["uiCardStyle"] != null) _local.SetMeta("settings.uiCardStyle", patch["uiCardStyle"].ToString());
                if (patch.HasValues) _sync.QueueStorePatch(patch);
                view.SetDarkTheme(_darkTheme);
                ApplyCurrentTheme();
                view.SetStatus(patch.HasValues
                    ? "تم حفظ إعدادات «" + view.SelectedSection + "» محلياً وإضافة بيانات المتجر إلى طابور المزامنة."
                    : "تم حفظ إعدادات «" + view.SelectedSection + "» على هذا الجهاز.");
            }
            catch (Exception ex) { view.SetStatus("تعذر حفظ إعدادات القسم: " + ex.Message); }
        }

        private void ApplySettingsProductCategoryChanges(JArray requested)
        {
            var currentStore = ReadStore() ?? new JObject();
            var oldItems = (currentStore["productCategories"] as JArray ?? new JArray("عام", "أخرى"))
                .Where(x => x != null).Select(x => x.ToString().Trim()).Where(x => x.Length > 0).ToList();
            var newItems = (requested ?? new JArray()).Where(x => x != null).Select(x => x.ToString().Trim())
                .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (newItems.Count == 0) throw new InvalidOperationException("يجب الإبقاء على فئة واحدة على الأقل.");
            var protectedNames = new HashSet<string>(new[] { "عام", "أخرى" }, StringComparer.OrdinalIgnoreCase);
            var removed = new HashSet<string>(oldItems.Where(x => !newItems.Contains(x, StringComparer.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);
            var added = new HashSet<string>(newItems.Where(x => !oldItems.Contains(x, StringComparer.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);

            // A changed row at the same index is treated as a rename, matching Android's edit-category behavior.
            var pairCount = Math.Min(oldItems.Count, newItems.Count);
            for (var i = 0; i < pairCount; i++)
            {
                var oldName = oldItems[i]; var newName = newItems[i];
                if (String.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase) || !removed.Contains(oldName) || !added.Contains(newName)) continue;
                if (protectedNames.Contains(oldName)) throw new InvalidOperationException("لا يمكن تغيير الفئتين الأساسيتين عام وأخرى.");
                _workspace.SaveProductCategory(oldName, newName);
                removed.Remove(oldName); added.Remove(newName);
            }
            foreach (var oldName in removed)
            {
                if (protectedNames.Contains(oldName)) throw new InvalidOperationException("لا يمكن حذف الفئتين الأساسيتين عام وأخرى.");
                _workspace.DeleteProductCategory(oldName);
            }
            foreach (var newName in added)
                _workspace.SaveProductCategory(String.Empty, newName);
        }

        private string ProtectSetting(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value ?? String.Empty);
            var entropy = Encoding.UTF8.GetBytes("Rashidi.Accountant.Windows.Settings.v1");
            return Convert.ToBase64String(ProtectedData.Protect(bytes, entropy, DataProtectionScope.CurrentUser));
        }

        private string ReadProtectedSetting(string key)
        {
            try
            {
                var stored = _local.GetMeta(key);
                if (String.IsNullOrWhiteSpace(stored)) return String.Empty;
                var entropy = Encoding.UTF8.GetBytes("Rashidi.Accountant.Windows.Settings.v1");
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), entropy, DataProtectionScope.CurrentUser));
            }
            catch { return String.Empty; }
        }

        private void OpenUsersPermissions()
        {
            try
            {
                if (_session == null || !_session.IsOwner || _session.IsSubUser || _session.IsLocal || !HasPermission("manage_users"))
                    throw new UnauthorizedAccessException("إدارة المستخدمين والصلاحيات متاحة لمالك الغرفة السحابية فقط.");
                Func<Task<IList<JObject>>> reload = async () =>
                {
                    await TrySyncAsync(true);
                    var values = _sync.GetCollection("users").Values.Select(raw => { try { return JObject.Parse(raw); } catch { return null; } }).Where(x => x != null).ToList();
                    return values;
                };
                Func<string, string, string, string, IDictionary<string, bool>, Task<JObject>> create = async (name, email, password, role, permissions) =>
                {
                    var user = await _sessions.CreateSubUserAsync(_session, name, email, password, role, permissions);
                    await TrySyncAsync(true);
                    return user;
                };
                Func<JObject, Task> update = async user =>
                {
                    await _sessions.UpdateSubUserAsync(_session, user);
                    await TrySyncAsync(true);
                };
                var initial = _sync.GetCollection("users").Values.Select(raw => { try { return JObject.Parse(raw); } catch { return null; } }).Where(x => x != null).ToList();
                var window = new UsersPermissionsWindow(initial, create, update, reload) { Owner = this };
                window.ShowDialog();
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("إدارة المستخدمين", ex, "تعذّرت العملية: إدارة المستخدمين. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void RunLocalDiagnostics()
        {
            try
            {
                var check = _local.IntegrityCheck();
                var text = "نتيجة فحص SQLite: " + check + Environment.NewLine +
                    "مسار القاعدة: " + _local.DatabasePath + Environment.NewLine +
                    "الحجم: " + (_local.DatabaseSizeBytes / 1048576d).ToString("N2", CultureInfo.InvariantCulture) + " MB" + Environment.NewLine +
                    "السجلات: " + new[] { "accounts", "transactions", "invoices", "products", "serviceOrders", "printingCopyRecordsV31" }.Sum(x => _sync.GetCollection(x).Count) +
                    Environment.NewLine + "العمليات المعلقة: " + _sync.PendingCount;
                MessageBox.Show(text, "تشخيص محلي", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر فحص قاعدة البيانات", ex, "تعذر فحص قاعدة البيانات. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        public void NavigateFromHostedView(string section) { Navigate(section); }

        private bool HasPermission(string key)
        {
            if (_session == null) return false;
            if (_session.IsOwner && !_session.IsSubUser) return true;
            return _session.Permissions != null && _session.Permissions.ContainsKey(key) && _session.Permissions[key];
        }

        private bool HasAnyPermission(params string[] keys)
        {
            if (keys == null) return false;
            return keys.Any(HasPermission);
        }

        private bool CanViewTransaction(JObject tx)
        {
            if (tx == null || MoneyMath.B(tx, "isDeleted") || MoneyMath.B(tx, "isArchived")) return false;
            var type = (string)tx["type"] ?? String.Empty;
            if (HasPermission("view_reports")) return true;
            if (type == "sale_invoice" || type == "sale" || type == "sale_return" || type == "add_debt")
                return HasPermission("view_sales");
            if (type == "purchase_invoice" || type == "purchase" || type == "purchase_return")
                return HasPermission("view_purchases");
            if (type == "customer_payment" || type == "customer_payout")
                return HasAnyPermission("view_sales", "view_accounts", "manage_accounts", "view_statements");
            if (type == "supplier_payment" || type == "supplier_credit_lahu")
                return HasAnyPermission("view_purchases", "view_accounts", "manage_accounts", "view_statements");
            if (type == "expense" || type == "daily_expense" || type == "expense_refund") return HasPermission("manage_expenses");
            if (type == "capital_add" || type == "capital_withdraw" || type == "owner_drawing" || type == "opening" || type == "opening_balance")
                return HasPermission("view_capital_report");
            if (type == "stock_adjustment") return HasAnyPermission("stock_adjustment", "manage_products", "view_products");
            if (type == "daily_closing" || type == "daily_closing_settlement" || type == "daily_closing_transfer") return HasAnyPermission("view_daily_closing", "manage_daily_closing");
            if (type == "transfer" || type == "cash_transfer" || type == "cash_in" || type == "cash_out") return HasPermission("manage_cashboxes");
            if (type == "manual_journal") return HasAnyPermission("view_transactions", "view_daily_journal", "manage_daily_journal", "manage_cashboxes");
            if (type == "voucher_receipt" || type == "voucher_payment") return HasAnyPermission("view_accounts", "manage_accounts", "view_statements", "manage_cashboxes");
            if (type.Contains("service") || type.Contains("printing") || type.Contains("programming")) return HasPermission("manage_service_orders");
            return HasAnyPermission("manage_cashboxes", "view_transactions");
        }

        private static string TransactionTypeLabel(JObject tx)
        {
            var explicitLabel = tx == null ? String.Empty : (string)tx["typeLabel"] ?? String.Empty;
            if (!String.IsNullOrWhiteSpace(explicitLabel)) return explicitLabel;
            var type = tx == null ? String.Empty : (string)tx["type"] ?? String.Empty;
            switch (type)
            {
                case "sale_invoice": case "sale": return "فاتورة مبيعات";
                case "purchase_invoice": case "purchase": return "فاتورة مشتريات";
                case "sale_return": return "مرتجع مبيعات";
                case "purchase_return": return "مرتجع مشتريات";
                case "customer_payment": return "سداد عميل";
                case "customer_payout": return "مبلغ للعميل";
                case "supplier_payment": return "سداد مورد";
                case "supplier_credit_lahu": return "مبلغ للمورد";
                case "voucher_receipt": return "سند قبض";
                case "voucher_payment": return "سند صرف";
                case "expense": return "مصروف تشغيلي";
                case "daily_expense": return "مصروف يومي";
                case "expense_refund": return "استرداد مصروف";
                case "capital_add": return "إضافة رأس مال";
                case "capital_withdraw": case "owner_drawing": return "مسحوبات شخصية";
                case "opening": case "opening_balance": return "رصيد افتتاحي";
                case "stock_adjustment": return "تسوية مخزنية";
                case "daily_closing": case "daily_closing_settlement": return "تسوية إغلاق اليومية";
                case "daily_closing_transfer": return "ترحيل إغلاق اليومية";
                case "cash_in": return "إيداع نقدي";
                case "cash_out": return "صرف نقدي";
                case "manual_journal": return "قيد مزدوج يدوي";
                case "transfer": case "cash_transfer": return "تحويل مالي";
                case "reversal": return "قيد عكسي";
                default: return String.IsNullOrWhiteSpace(type) ? "حركة مالية" : type;
            }
        }

        private static bool IsManualTransactionEditable(string type)
        {
            return type == "manual_journal" || new[] { "voucher_receipt", "voucher_payment", "customer_payout", "customer_payment", "supplier_credit_lahu", "supplier_payment", "capital_add", "capital_withdraw", "expense", "daily_expense", "expense_refund" }.Contains(type ?? String.Empty, StringComparer.OrdinalIgnoreCase);
        }

        private bool CanEditTransaction(JObject tx)
        {
            if (tx == null || !IsManualTransactionEditable((string)tx["type"])) return false;
            if (String.Equals((string)tx["type"], "manual_journal", StringComparison.OrdinalIgnoreCase)) return HasPermission("manage_daily_journal");
            var type = (string)tx["type"] ?? String.Empty;
            if (type == "expense" || type == "daily_expense" || type == "expense_refund") return HasPermission("manage_expenses");
            return HasAnyPermission("add_payments", "manage_accounts", "manage_cashboxes");
        }
        private void _sectionTitle(string title, string subtitle)
        {
            _sectionTitleText = title;
            // الشريط الداخلي مخفي في الشاشات المتخصصة، لكن العنوان يُحفظ لتسمية شريط الرجوع.
            if (txtSectionTitle != null) txtSectionTitle.Text = title;
            if (txtSectionSubtitle != null) txtSectionSubtitle.Text = subtitle;
        }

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
                var today = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var invoices = ReadObjects("invoices").Where(i => i["date"]?.ToString() == today && !MoneyMath.B(i, "isDeleted") && !MoneyMath.B(i, "isArchived")).ToList();
                var saleInvoices = invoices.Where(i => i["kind"]?.ToString() == "sale" && !MoneyMath.B(i, "isWholesaleSaleV31")).ToList();
                var purchaseInvoices = invoices.Where(i => i["kind"]?.ToString() == "purchase").ToList();
                var products = ReadObjects("products").Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived")).ToList();
                var todayTransactions = transactions.Count(t => t["date"]?.ToString() == today && !MoneyMath.B(t, "isDeleted") && !MoneyMath.B(t, "isArchived"));
                var dailyJournalCount = ReadObjects("dailyJournalEntries").Count(j => j["date"]?.ToString() == today && !MoneyMath.B(j, "isDeleted") && !MoneyMath.B(j, "isArchived"));
                var todayClosing = ReadObjects("dailyClosings").Any(c => c["date"]?.ToString() == today && !MoneyMath.B(c, "isDeleted") && !MoneyMath.B(c, "isArchived"));
                var dashboard = PageHost.Content as DashboardView;
                if (dashboard != null)
                {
                    dashboard.SetMetrics("عدد الحسابات النشطة: " + activeAccounts,
                        "عدد فواتير اليوم: " + saleInvoices.Count,
                        "عدد فواتير الشراء اليوم: " + purchaseInvoices.Count,
                        "إجمالي الأصناف: " + products.Count,
                        "تذكيرات اليومية اليوم: " + dailyJournalCount,
                        "الحركات المالية اليوم: " + todayTransactions,
                        todayClosing ? "تم إغلاق صندوق اليوم" : "لم يتم إغلاق صندوق اليوم بعد");
                    dashboard.SetClosingAvailable(!todayClosing, HasPermission("manage_daily_closing"));
                    var dailyProfitResult = ReportsEngine.Build("profit_loss", today, today, accounts, transactions, invoices,
                        products, ReadObjects("stockMovements"), ReadObjects("serviceOrders"), ReadObjects("printingCopyRecordsV31"),
                        store, ReadObjects("dailyClosings"), ReadObjects("dailyJournalEntries"));
                    var todayNetProfit = dailyProfitResult == null || dailyProfitResult.MetricValues == null || dailyProfitResult.MetricValues.Length == 0
                        ? "0.00" : dailyProfitResult.MetricValues[0];
                    dashboard.SetTodayProfit(todayNetProfit, (store["showTodayProfitOnDashboard"] == null || MoneyMath.B(store, "showTodayProfitOnDashboard")), HasPermission("view_dashboard_profit"));
                }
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
                var statsView = PageHost.Content as StatisticsView;
                var statsFrom = statsView != null && !String.IsNullOrWhiteSpace(statsView.FromDate) ? statsView.FromDate : today;
                var statsTo = statsView != null && !String.IsNullOrWhiteSpace(statsView.ToDate) ? statsView.ToDate : today;
                var periodLabel = statsFrom == statsTo ? statsFrom : statsFrom + " إلى " + statsTo;
                Func<string, bool> inStatsPeriod = date => PassDateRange(date, statsFrom, statsTo);
                var dayInv = invoices.Where(i => inStatsPeriod(i["date"]?.ToString()) && !MoneyMath.B(i, "isDeleted") && !MoneyMath.B(i, "isArchived")).ToList();
                var sales = dayInv.Where(i => i["kind"]?.ToString() == "sale").Sum(i => MoneyMath.D(i, "total"));
                var purchases = dayInv.Where(i => i["kind"]?.ToString() == "purchase").Sum(i => MoneyMath.D(i, "total"));
                var expenses = transactions.Where(t => inStatsPeriod(t["date"]?.ToString()) && (t["type"]?.ToString() == "expense" || t["type"]?.ToString() == "daily_expense") && !MoneyMath.B(t, "isDeleted")).Sum(t => MoneyMath.D(t, "amount"));
                var customerDebt = accounts.Where(a => a["category"]?.ToString() == "customer").Sum(a => { double v; balances.TryGetValue(a["id"]?.ToString() ?? "", out v); return Math.Max(0d, -v); });
                var supplierDue = accounts.Where(a => a["category"]?.ToString() == "supplier").Sum(a => { double v; balances.TryGetValue(a["id"]?.ToString() ?? "", out v); return Math.Max(0d, v); });
                var store = ReadStore();
                var inventoryValue = products.Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") && !MoneyMath.B(p, "isComposite"))
                    .Sum(p => MoneyMath.D(p, "currentQty") * DoubleEntryAndBalanceEngine.ResolveProductUnitCost(p, store));
                var todayProfit = dayInv.Where(i => i["kind"]?.ToString() == "sale").Sum(i => MoneyMath.D(i, "grossProfit"));
                var liquidity = sumCategory("cashbox") + sumCategory("bank") + sumCategory("wallet");
                metricsList.ItemsSource = new List<MetricItem> {
                    new MetricItem("النقدية والبنوك والمحافظ", F(liquidity), "الأرصدة الحالية للصناديق والبنوك والمحافظ"),
                    new MetricItem("مبيعات الفترة", F(sales), periodLabel),
                    new MetricItem("مشتريات الفترة", F(purchases), periodLabel),
                    new MetricItem("مصروفات الفترة", F(expenses), "من المعاملات المسجلة ضمن الفترة المحددة"),
                    new MetricItem("ربح فواتير البيع للفترة", F(todayProfit), "حقل grossProfit في الفواتير المحفوظة ضمن الفترة"),
                    new MetricItem("مبالغ لنا لدى العملاء", F(customerDebt), "مبالغ مستحقة لنا على حسابات العملاء"),
                    new MetricItem("مبالغ علينا للموردين", F(supplierDue), "مبالغ مستحقة للموردين"),
                    new MetricItem("قيمة المخزون بالتكلفة", F(inventoryValue), "الكمية الحالية × تكلفة الوحدة"),
                    new MetricItem("رأس المال", F(sumCategory("capital")), "أرصدة فئة رأس المال")
                };
                var recap = SmartRecapEngine.Build(new JArray(invoices), true, DateTime.Today);
                txtSmartRecap.Text = "الفترة: " + recap.From.ToString("yyyy-MM-dd") + " إلى " + recap.To.ToString("yyyy-MM-dd") + " • المبيعات " + F(recap.Sales) + " • المشتريات " + F(recap.Purchases) + " • هامش المبيعات قبل المصاريف " + F(recap.GrossMargin) + " • عدد الفواتير " + recap.InvoiceCount + ". ملخص مبسط وليس بديلاً عن الملخص الذكي الأسبوعي/الشهري المرجعي.";
                if (statsView != null)
                {
                    statsView.SetMetrics(F(sales), F(todayProfit), F(purchases), F(expenses), F(liquidity), F(inventoryValue), "مبالغ لنا لدى العملاء " + F(customerDebt) + " • مبالغ علينا للموردين " + F(supplierDue) + " • سيولة " + F(liquidity) + " • تكلفة المخزون " + F(inventoryValue) + " • " + txtSmartRecap.Text);
                    statsView.RecordsGrid.ItemsSource = new List<CloudRow> {
                        new CloudRow { Name = "النقدية والبنوك والمحافظ", Total = F(liquidity), Status = "أرصدة حالية" },
                        new CloudRow { Name = "مبالغ لنا لدى العملاء", Total = F(customerDebt), Status = "مستحق لنا" },
                        new CloudRow { Name = "مبالغ علينا للموردين", Total = F(supplierDue), Status = "مستحق لهم" },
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
                if (statsView != null) statsView.SetMetrics("—", "—", "—", "—", "—", "—", txtSmartRecap.Text);
            }
            return Task.FromResult(0);
        }

        private async void RunActiveReport(ReportsView view)
        {
            if (view == null) return;
            var reportKey = view.SelectedReportKey;
            if (String.IsNullOrWhiteSpace(reportKey))
            {
                view.SetRows(new List<CloudRow>());
                view.SetReportResult("لا توجد تقارير متاحة", "لا يملك المستخدم الحالي صلاحية عرض أي تقرير.", new[] { "الحالة" }, new[] { "لا توجد صلاحية" });
                _lastReportResult = null;
                return;
            }
            if (!view.IsReportAllowed(reportKey))
            {
                MessageBox.Show("لا تملك صلاحية عرض هذا التقرير.", "صلاحيات التقارير", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var from = view.FromDate;
            var to = view.ToDate;
            if (String.CompareOrdinal(from, to) > 0) { var swap = from; from = to; to = swap; }
            var runToken = ++_reportRunToken;
            _lastReportFromDate = from;
            _lastReportToDate = to;
            view.SetReportResult(view.SelectedReportTitle, "جارٍ احتساب التقرير من بيانات قاعدة البيانات المحلية...", new[] { "الحالة" }, new[] { "جارٍ الحساب" });
            try
            {
                // Capture local snapshots on the UI thread. The potentially expensive aggregation
                // itself runs off-thread so large invoice histories do not freeze WPF.
                var accountRows = _workspace.ReadCollection("accounts").ToList();
                var transactionRows = _workspace.ReadCollection("transactions").ToList();
                var invoiceRows = _workspace.ReadCollection("invoices").ToList();
                var productRows = _workspace.ReadCollection("products").ToList();
                var movementRows = _workspace.ReadCollection("stockMovements").ToList();
                var serviceRows = _workspace.ReadCollection("serviceOrders").ToList();
                var printingRows = _workspace.ReadCollection("printingCopyRecordsV31").ToList();
                var closingRows = _workspace.ReadCollection("dailyClosings").ToList();
                var dailyJournalRows = _workspace.ReadCollection("dailyJournalEntries").ToList();
                var store = _workspace.ReadStore();

                var result = await Task.Run(() => ReportsEngine.Build(reportKey, from, to,
                    accountRows, transactionRows, invoiceRows, productRows, movementRows,
                    serviceRows, printingRows, store, closingRows, dailyJournalRows));

                if (runToken != _reportRunToken || PageHost.Content != view || view.SelectedReportKey != reportKey) return;
                _activeReportKey = reportKey;
                _lastReportResult = result;
                view.SetRows(result.Rows);
                view.SetReportResult(view.SelectedReportTitle, result.Explanation, result.MetricLabels, result.MetricValues);
                txtSectionSubtitle.Text = "التقرير " + view.SelectedReportTitle + " • الفترة من " + from + " إلى " + to + " • " + result.Rows.Count + " سجل";
            }
            catch (Exception ex)
            {
                if (runToken != _reportRunToken || PageHost.Content != view) return;
                _lastReportResult = null;
                view.SetRows(new List<CloudRow>());
                view.SetReportResult("تعذر إنشاء التقرير", ex.Message, new[] { "الحالة" }, new[] { "فشل الحساب" });
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر إنشاء التقرير", ex, "تعذر إنشاء التقرير. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى.");
            }
        }

        private void ExportProductsPdf(ProductsView view)
        {
            if (!_session.Can("export_share_pdf")) { MessageBox.Show("لا تملك صلاحية تصدير دليل المنتجات إلى PDF.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (view == null) return;
            var visible = view.GetVisibleRows();
            var headers = new List<string> { "اسم الصنف", "الكود", "الباركود", "الفئة", "الوحدة", "الكمية", "سعر البيع", "سعر الجملة", "حد التنبيه", "المخزن", "الحالة" };
            if (view.CanSeeCost) headers.Insert(6, "متوسط التكلفة");
            var rows = visible.Select(row =>
            {
                var values = new List<string> { row.Name, row.Code, row.Barcode, row.Category, row.Unit, row.Quantity };
                if (view.CanSeeCost) values.Add(row.Cost);
                values.AddRange(new[] { row.SalePrice, row.WholesalePrice, row.MinStock, row.Warehouse, row.Status });
                return (IList<string>)values;
            }).ToList();
            var store = ReadStore() ?? new JObject();
            var summary = view.SummaryText + " • عدد الأصناف المطابقة: " + visible.Count.ToString("N0", CultureInfo.InvariantCulture);
            var subtitle = "المنتجات والمخازن • يعرض التقرير النتائج بعد تطبيق البحث والفئة والمخزن وحالة المخزون والترتيب";
            var fileName = "دليل_المنتجات_" + DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture) + ".pdf";
            PdfDocumentPreviewWindow.ShowPreview(this, "دليل المنتجات والمخازن", subtitle, summary, headers, rows, fileName, path =>
            {
                PdfExportService.ExportGridReport(path, First(store, "name", "storeName"), First(store, "address"), First(store, "phone"),
                    "دليل المنتجات والمخازن", subtitle, summary, _session.Name, headers, rows, store);
                VerifyPdfFile(path);
            }, store);
        }

        private void ExportActiveReportPdf(ReportsView view)
        {
            if (!_session.Can("export_share_pdf")) { MessageBox.Show("لا تملك صلاحية تصدير التقارير إلى PDF.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (_lastReportResult == null || view == null) { MessageBox.Show("اختر تقريراً واعرضه أولاً."); return; }
            var rowsToExport = view.GetVisibleRows();
            var headers = new List<string> { "المعرف", "المرجع", "التاريخ", "البيان / الاسم", "النوع", "طريقة الدفع", "الإجمالي", "المدفوع", "المتبقي", "الحالة" };
            var rows = rowsToExport.Select(row => (IList<string>)new List<string> { row.Id, row.Reference, row.Date, row.Name, row.Type, row.PaymentMethod, row.Total, row.PaidAmount, row.RemainingAmount, row.Status }).ToList();
            var metrics = new List<string>();
            if (_lastReportResult.MetricLabels != null)
                for (var i = 0; i < _lastReportResult.MetricLabels.Length; i++) metrics.Add(_lastReportResult.MetricLabels[i] + ": " + (_lastReportResult.MetricValues != null && i < _lastReportResult.MetricValues.Length ? _lastReportResult.MetricValues[i] : "—"));
            var summary = String.Join("    •    ", metrics);
            if (String.IsNullOrWhiteSpace(summary)) summary = "عدد السجلات: " + rowsToExport.Count.ToString("N0", CultureInfo.InvariantCulture);
            else summary += "    •    عدد السجلات: " + rowsToExport.Count.ToString("N0", CultureInfo.InvariantCulture);
            var key = String.IsNullOrWhiteSpace(view.SelectedReportKey) ? "report" : view.SelectedReportKey;
            var title = view.SelectedReportTitle;
            var subtitle = "الفترة من " + view.FromDate + " إلى " + view.ToDate + " • " + (_lastReportResult.Explanation ?? String.Empty);
            var store = ReadStore() ?? new JObject();
            PdfDocumentPreviewWindow.ShowPreview(this, title, subtitle, summary, headers, rows, key + "-" + view.FromDate + "-" + view.ToDate + ".pdf", path =>
            {
                PdfExportService.ExportGridReport(path, First(store, "name", "storeName"), First(store, "address"), First(store, "phone"), title, subtitle, summary, _session.Name, headers, rows, store);
                VerifyPdfFile(path);
            }, store);
        }

        private static void VerifyPdfFile(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 1024) throw new InvalidDataException("ملف PDF الناتج غير مكتمل أو فارغ.");
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var signature = new byte[8];
                if (stream.Read(signature, 0, signature.Length) != signature.Length || Encoding.ASCII.GetString(signature, 0, 8) != "%PDF-1.4")
                    throw new InvalidDataException("توقيع ملف PDF غير صحيح.");
            }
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

        private static string NormalizeInvoiceKind(JObject invoice)
        {
            var value = First(invoice, "kind", "type", "invoiceType").Trim().ToLowerInvariant();
            switch (value)
            {
                case "sale": case "sales": case "sale_invoice": case "sales_invoice": return "sale";
                case "purchase": case "purchases": case "purchase_invoice": return "purchase";
                case "sale_return": case "sales_return": case "return_sale": return "sale_return";
                case "purchase_return": case "purchases_return": case "return_purchase": return "purchase_return";
                case "quotation": case "quote": case "offer": return "quotation";
                default: return value;
            }
        }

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
            var fromDate = WorkspaceDateText(dpDateFrom);
            var toDate = WorkspaceDateText(dpDateTo);
            var typeTag = _collection == "accounts" ? _accountCategoryFilter : "all";
            var archivedAccountsMode = _collection == "accounts" && String.Equals(typeTag, "archived", StringComparison.OrdinalIgnoreCase);
            var accountList = _collection == "accounts" ? ReadObjects("accounts").ToList() : null;
            var transactionAccountNames = (_collection == "transactions")
                ? ReadObjects("accounts").Where(a => !MoneyMath.B(a, "isDeleted"))
                    .GroupBy(a => (string)a["id"] ?? String.Empty, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => (string)g.First()["name"] ?? g.Key, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            var transactionInvoices = (_collection == "transactions")
                ? ReadObjects("invoices").Where(i => !String.IsNullOrWhiteSpace((string)i["id"]))
                    .GroupBy(i => (string)i["id"], StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal)
                : new Dictionary<string, JObject>(StringComparer.Ordinal);
            var activeClosingIds = (_collection == "transactions")
                ? new HashSet<string>(ReadObjects("dailyClosings").Where(c => !MoneyMath.B(c, "isDeleted") && !MoneyMath.B(c, "isArchived")).Select(c => (string)c["id"] ?? String.Empty), StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            var invoicePartyNames = (_collection == "invoices" || _collection == "quotations") ? ReadObjects("accounts").Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"))
                .GroupBy(a => (string)a["id"] ?? String.Empty, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (string)g.First()["name"] ?? g.Key, StringComparer.Ordinal) : null;
            var accountInvoices = _collection == "accounts" ? ReadObjects("invoices")
                .Where(i => !String.IsNullOrWhiteSpace((string)i["id"]))
                .GroupBy(i => (string)i["id"], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal) : null;
            var allAccountTransactions = _collection == "accounts" ? ReadObjects("transactions")
                .Where(t => !MoneyMath.B(t, "isDeleted"))
                .Where(t =>
                {
                    var invoiceId = (string)t["invoiceId"] ?? String.Empty;
                    if (invoiceId.Length == 0) return true;
                    JObject invoice;
                    return accountInvoices == null || !accountInvoices.TryGetValue(invoiceId, out invoice) ||
                        (!MoneyMath.B(invoice, "isDeleted") && (archivedAccountsMode || !MoneyMath.B(invoice, "isArchived")));
                }).ToList() : null;
            var accountBalanceTransactions = allAccountTransactions == null ? null : allAccountTransactions.Where(t => archivedAccountsMode || !MoneyMath.B(t, "isArchived")).ToList();
            Dictionary<string, double> balances = null;
            if (accountList != null) balances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accountList, accountBalanceTransactions, archivedAccountsMode);
            var transactionCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var lastActivityByAccount = new Dictionary<string, long>(StringComparer.Ordinal);
            var customAccountCategoryNames = _collection == "accounts"
                ? (ReadStore()["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>()
                    .Where(x => !MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isDeleted"))
                    .GroupBy(x => (string)x["id"] ?? "", StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => (string)g.First()["name"] ?? g.Key, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            if (accountList != null)
            {
                foreach (var tx in allAccountTransactions.Where(t => archivedAccountsMode || !MoneyMath.B(t, "isArchived")))
                {
                    var idsInTransaction = new HashSet<string>((tx["lines"] as JArray ?? new JArray()).OfType<JObject>()
                        .Select(line => (string)line["accountId"] ?? String.Empty).Where(id => id.Length > 0), StringComparer.Ordinal);
                    var activityAt = TransactionActivityTimestamp(tx);
                    foreach (var accountId in idsInTransaction)
                    {
                        int count; transactionCounts.TryGetValue(accountId, out count); transactionCounts[accountId] = count + 1;
                        long previousActivity; lastActivityByAccount.TryGetValue(accountId, out previousActivity);
                        if (activityAt > previousActivity) lastActivityByAccount[accountId] = activityAt;
                    }
                }
            }
            foreach (var kv in records)
            {
                JObject o; try { o = JObject.Parse(kv.Value); } catch { continue; }
                if (MoneyMath.B(o, "isDeleted") && _collection != "products") continue;
                if (_collection == "transactions")
                {
                    if (!CanViewTransaction(o)) continue;
                    var linkedInvoiceId = (string)o["invoiceId"] ?? String.Empty;
                    JObject linkedInvoice;
                    if (linkedInvoiceId.Length > 0 && transactionInvoices.TryGetValue(linkedInvoiceId, out linkedInvoice) && (MoneyMath.B(linkedInvoice, "isDeleted") || MoneyMath.B(linkedInvoice, "isArchived"))) continue;
                    var linkedClosingId = (string)o["dailyClosingId"] ?? String.Empty;
                    if (linkedClosingId.Length > 0 && !activeClosingIds.Contains(linkedClosingId)) continue;
                }
                if (_collection == "accounts")
                {
                    var isArchivedAccount = MoneyMath.B(o, "isArchived");
                    if (archivedAccountsMode != isArchivedAccount) continue;
                    if (!archivedAccountsMode && o["active"] != null && !MoneyMath.B(o, "active")) continue;
                }
                else if (_collection == "products")
                {
                    var productInArchive = MoneyMath.B(o, "isDeleted") || MoneyMath.B(o, "isArchived");
                    if (productInArchive != (_section == "products" && _productsArchivedMode)) continue;
                }
                else if (MoneyMath.B(o, "isArchived") && !(_collection == "serviceOrders" && _serviceStatusFilter == "archived")) continue;
                if (_collection == "serviceOrders")
                {
                    var isArchivedOrder = MoneyMath.B(o, "isArchived");
                    if (_serviceStatusFilter == "archived" && !isArchivedOrder) continue;
                    if (_serviceStatusFilter != "archived" && isArchivedOrder) continue;
                    if (_serviceStatusFilter != "all" && _serviceStatusFilter != "search" && _serviceStatusFilter != "archived" && !String.Equals(o["status"]?.ToString(), _serviceStatusFilter, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (_section == "sales" && (NormalizeInvoiceKind(o) != "sale" || MoneyMath.B(o, "isWholesaleSaleV31"))) continue;
                if (_section == "wholesale" && (NormalizeInvoiceKind(o) != "sale" || !MoneyMath.B(o, "isWholesaleSaleV31"))) continue;
                if (_section == "purchases" && NormalizeInvoiceKind(o) != "purchase") continue;
                if (_section == "returns")
                {
                    var originalKind = NormalizeInvoiceKind(o);
                    if (originalKind != "sale" && originalKind != "purchase") continue;
                    if (String.Equals(o["status"]?.ToString(), "returned", StringComparison.OrdinalIgnoreCase)) continue;
                    if (MoneyMath.B(o, "isProgrammingAndPrintingDailyInvoiceV31")) continue;
                }
                if (_collection == "invoices" && _invoicePaymentFilter != "all" && !String.Equals((string)o["paymentMethod"] ?? "cash", _invoicePaymentFilter, StringComparison.OrdinalIgnoreCase)) continue;
                if (_collection == "invoices" && _invoiceStatusFilter == "unpaid" && MoneyMath.D(o, "remainingAmount") <= 0.005d) continue;
                if (_collection == "invoices" && _invoiceStatusFilter == "paid" && MoneyMath.D(o, "remainingAmount") > 0.005d) continue;
                var row = new CloudRow { Id = kv.Key, Reference = First(o, "number", "invoiceNumber", "docRef", "code"), Name = First(o, "partyName", "customerName", "supplierName", "name", "title", "description", "custName", "storeName", "email"), Date = First(o, "date", "createdAt"), Type = First(o, "kind", "type", "category", "roleLabel"), Quantity = First(o, "currentQty", "qty", "quantity", "paperCount"), Total = First(o, "total", "amount", "price", "salePrice"), Status = First(o, "status", "active", "conditionStatus"), Barcode = First(o, "barcode", "barCode"), Phone = First(o, "phone", "whatsapp", "custPhone"), RawJson = kv.Value };
                if (_collection == "annualClosings")
                {
                    var closedYear = First(o, "year");
                    row.Reference = "ANNUAL-" + closedYear;
                    row.Name = "إقفال السنة المالية " + closedYear;
                    row.Date = First(o, "dateTo", "dateFrom");
                    row.Type = "إغلاق سنوي";
                    row.Total = F(MoneyMath.D(o, "netProfitOrLoss"));
                    row.Status = "مغلقة • " + First(o, "closedBy", "archivedBy", "user");
                    row.Details = "صافي النتيجة: " + row.Total + " • سيولة: " + F(MoneyMath.D(o, "totalLiquidity"));
                }
                if (_collection == "products")
                {
                    row.Name = First(o, "name");
                    row.Code = First(o, "code");
                    row.Reference = row.Code;
                    row.Barcode = First(o, "barcode");
                    row.Category = String.IsNullOrWhiteSpace(First(o, "category")) ? "عام" : First(o, "category");
                    row.Unit = String.IsNullOrWhiteSpace(First(o, "unit")) ? "حبة" : First(o, "unit");
                    row.QuantityValue = MoneyMath.D(o, "currentQty");
                    row.Quantity = F(row.QuantityValue);
                    var costValue = MoneyMath.D(o, "avgCost");
                    if (costValue <= 0d) costValue = MoneyMath.D(o, "purchasePrice");
                    row.CostValue = HasPermission("view_product_cost") ? costValue : 0d;
                    row.Cost = HasPermission("view_product_cost") ? F(costValue) : String.Empty;
                    row.SalePriceValue = MoneyMath.D(o, "salePrice");
                    row.SalePrice = F(row.SalePriceValue);
                    row.WholesalePrice = F(MoneyMath.D(o, "wholesalePrice"));
                    row.MinStock = F(MoneyMath.D(o, "minStock"));
                    var storeForProducts = ReadStore();
                    var defaultWarehouseId = (string)storeForProducts["defaultWarehouseId"] ?? "WH-MAIN";
                    row.WarehouseId = defaultWarehouseId;
                    row.Warehouse = "عدة مخازن";
                    var warehouseMap = o["warehouseQty"] as JObject;
                    if (warehouseMap != null)
                    {
                        var activeWarehouseIds = warehouseMap.Properties().Where(x => Math.Abs(MoneyMath.Safe(x.Value)) > 0.000001d).Select(x => x.Name).ToList();
                        if (activeWarehouseIds.Count == 1)
                        {
                            row.WarehouseId = activeWarehouseIds[0];
                            var wh = _workspace.ReadCollection("warehouses").FirstOrDefault(w => String.Equals((string)w["id"], row.WarehouseId, StringComparison.Ordinal));
                            row.Warehouse = wh == null ? row.WarehouseId : (string)wh["name"] ?? row.WarehouseId;
                        }
                    }
                    if (MoneyMath.B(o, "isDeleted")) row.Status = "محذوف";
                    else if (MoneyMath.B(o, "isArchived")) row.Status = "مؤرشف";
                    else if (MoneyMath.B(o, "isComposite")) row.Status = "صنف مركب";
                    else if (row.QuantityValue <= 0.000001d) row.Status = "نفد المخزون";
                    else if (row.QuantityValue <= MoneyMath.D(o, "minStock")) row.Status = "منخفض المخزون";
                    else row.Status = "متوفر";
                    row.Total = row.SalePrice;
                }
                if (_collection == "invoices")
                {
                    var payment = (string)o["paymentMethod"] ?? "cash";
                    row.PaymentMethod = payment == "cash" ? "نقدي" : payment == "credit" ? "آجل" : payment == "mixed" ? "جزئي" : payment;
                    row.ItemCount = (o["items"] as JArray ?? new JArray()).Count.ToString("N0", CultureInfo.InvariantCulture);
                    row.Subtotal = F(MoneyMath.D(o, "subtotal"));
                    row.Discount = F(MoneyMath.D(o, "discount"));
                    row.Tax = F(MoneyMath.D(o, "tax"));
                    row.Total = F(MoneyMath.D(o, "total"));
                    row.Time = First(o, "time");
                    var invoiceKind = NormalizeInvoiceKind(o);
                    row.Type = invoiceKind == "sale" ? (MoneyMath.B(o, "isWholesaleSaleV31") ? "مبيعات جملة" : "مبيعات") :
                        invoiceKind == "purchase" ? "مشتريات" : invoiceKind == "sale_return" ? "مرتجع مبيعات" :
                        invoiceKind == "purchase_return" ? "مرتجع مشتريات" : invoiceKind == "quotation" ? "عرض سعر" : invoiceKind;
                    row.PaidAmount = F(MoneyMath.D(o, "paidAmount"));
                    row.RemainingAmount = F(MoneyMath.D(o, "remainingAmount"));
                    var invoiceStatus = (string)o["status"] ?? "active";
                    row.Status = invoiceStatus == "partially_returned" ? "مرتجع جزئياً" : invoiceStatus == "returned" ? "مرتجعة بالكامل" :
                        MoneyMath.D(o, "remainingAmount") <= 0.005d ? "مدفوعة بالكامل" :
                        MoneyMath.D(o, "paidAmount") <= 0.005d ? "آجلة غير مسددة" : "مدفوعة جزئياً";
                    var invoicePartyId = (string)o["partyId"] ?? String.Empty;
                    string invoicePartyName;
                    if (String.IsNullOrWhiteSpace(row.Name) && invoicePartyNames != null && invoicePartyNames.TryGetValue(invoicePartyId, out invoicePartyName)) row.Name = invoicePartyName;
                    if (String.IsNullOrWhiteSpace(row.Name)) row.Name = First(o, "partyName", "customerName", "supplierName");
                }
                if (_collection == "quotations")
                {
                    row.Type = "عرض سعر";
                    row.ItemCount = (o["items"] as JArray ?? new JArray()).Count.ToString("N0", CultureInfo.InvariantCulture);
                    row.Total = F(MoneyMath.D(o, "total"));
                    DateTime quoteExpiry;
                    var hasQuoteExpiry = DateTime.TryParseExact((string)o["validUntil"] ?? String.Empty, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out quoteExpiry);
                    row.Status = String.Equals((string)o["status"], "converted", StringComparison.OrdinalIgnoreCase)
                        ? "محوّل إلى فاتورة" : (hasQuoteExpiry && quoteExpiry.Date < DateTime.Today ? "منتهي الصلاحية" : "نشط");
                    row.PaymentMethod = "غير مرحل";
                    row.Name = First(o, "partyName", "customerName", "name");
                    if (String.IsNullOrWhiteSpace(row.Name) && invoicePartyNames != null)
                    {
                        var quotePartyId = (string)o["partyId"] ?? String.Empty;
                        string quotePartyName;
                        if (invoicePartyNames.TryGetValue(quotePartyId, out quotePartyName)) row.Name = quotePartyName;
                    }
                }
                if (_collection == "accounts")
                {
                    var accountCategory = (string)o["category"] ?? "";
                    if (!CanViewAccountCategory(accountCategory)) continue;
                    var accountBalance = balances != null && balances.ContainsKey(kv.Key) ? balances[kv.Key] : MoneyMath.D(o, "openingBalance");
                    var count = transactionCounts.ContainsKey(kv.Key) ? transactionCounts[kv.Key] : 0;
                    row.Reference = First(o, "accountNumber", "code");
                    row.LastActivityAt = lastActivityByAccount.ContainsKey(kv.Key) ? lastActivityByAccount[kv.Key] : AccountActivityTimestamp(kv.Value);
                    row.Type = AccountCategoryLabel(accountCategory, customAccountCategoryNames);
                    row.Quantity = count.ToString("N0", CultureInfo.InvariantCulture);
                    row.Total = F(accountBalance) + " • " + ((accountCategory == "bank" || accountCategory == "wallet") ? (Math.Abs(accountBalance) < 0.005d ? "متزن" : accountBalance > 0d ? "رصيد متاح" : "رصيد سالب") : DoubleEntryAndBalanceEngine.BalanceStatus(accountBalance));
                    row.Status = archivedAccountsMode ? "مؤرشف" : "نشط";
                    var searchAccount = String.Join(" ", new[] { row.Id, row.Name, row.Phone, row.Reference, row.Type, row.Status, First(o, "email"), First(o, "address"), First(o, "notes") });
                    if (query.Length > 0 && searchAccount.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (typeTag != "all" && !archivedAccountsMode && !AccountMatchesCategory(o, typeTag)) continue;
                    if (!archivedAccountsMode && _accountBalanceFilter != "all" && !AccountMatchesBalanceFilter(o, accountBalance, _accountBalanceFilter)) continue;
                    _rows.Add(row);
                    continue;
                }
                if (_collection == "serviceOrders")
                {
                    row.Reference = First(o, "number", "id"); row.Date = First(o, "deliveredDate", "date");
                    row.Name = First(o, "custName"); row.Phone = First(o, "custPhone");
                    row.Type = First(o, "category") + (String.IsNullOrWhiteSpace((string)o["title"]) ? String.Empty : " • " + (string)o["title"]);
                    row.Quantity = First(o, "qty"); row.Total = F(MoneyMath.D(o, "total")); row.Time = First(o, "time");
                    var lockType = (string)o["lockType"] ?? "none";
                    row.Barcode = lockType == "pin" ? "PIN: " + ((string)o["lockPin"] ?? "") : lockType == "pattern" ? "نمط: " + String.Join("-", (o["lockPattern"] as JArray ?? new JArray()).Select(x => x.ToString())) : "بدون";
                    var st = (string)o["status"] ?? "pending";
                    row.Status = st == "pending" ? "قيد الانتظار" : st == "ready" ? "جاهز" : st == "delivered" ? "تم التسليم" : st == "cancelled" ? "ملغي" : st;
                    row.InvoiceReference = (string)o["dailyInvoiceId"] ?? String.Empty;
                }
                else if (_collection == "printingCopyRecordsV31")
                {
                    row.Reference = First(o, "dailyInvoiceId"); row.Date = First(o, "date"); row.Time = First(o, "time");
                    row.Name = First(o, "notes"); row.Quantity = First(o, "paperCount"); row.Total = F(MoneyMath.D(o, "price"));
                    row.Status = "عملية طباعة"; row.InvoiceReference = First(o, "dailyInvoiceId");
                }
                if (_collection == "transactions")
                {
                    row.Reference = First(o, "docRef", "number", "id");
                    row.Date = First(o, "date"); row.Time = First(o, "time");
                    row.Type = TransactionTypeLabel(o);
                    row.Name = First(o, "description", "typeLabel", "docRef");
                    row.Details = String.Join(" • ", (o["lines"] as JArray ?? new JArray()).OfType<JObject>()
                        .Select(line => (string)line["memo"] ?? String.Empty).Where(value => !String.IsNullOrWhiteSpace(value)).Distinct().Take(3));
                    var lines = (o["lines"] as JArray ?? new JArray()).OfType<JObject>().ToList();
                    Func<JObject, string> accountLabel = line =>
                    {
                        var accountId = (string)line["accountId"] ?? String.Empty;
                        string accountName;
                        return transactionAccountNames.TryGetValue(accountId, out accountName) ? accountName : accountId;
                    };
                    row.DebitAccount = String.Join("، ", lines.Where(line => MoneyMath.D(line, "debit") > 0.005d).Select(accountLabel).Distinct());
                    row.CreditAccount = String.Join("، ", lines.Where(line => MoneyMath.D(line, "credit") > 0.005d).Select(accountLabel).Distinct());
                    row.DebitTotal = F(lines.Sum(line => MoneyMath.D(line, "debit")));
                    row.CreditTotal = F(lines.Sum(line => MoneyMath.D(line, "credit")));
                    var amount = MoneyMath.D(o, "amount");
                    if (amount <= 0.005d) amount = lines.Sum(line => MoneyMath.D(line, "debit"));
                    row.Total = F(amount);
                    row.User = First(o, "user", "createdBy", "updatedBy");
                    row.InvoiceReference = First(o, "invoiceId", "dailyClosingId");
                    row.Status = "مرحّل";
                    if (MoneyMath.B(o, "isArchived")) row.Status = "مؤرشف";
                }
                else if (_collection == "dailyJournalEntries")
                {
                    row.Reference = First(o, "id"); row.Date = First(o, "date"); row.Time = First(o, "time");
                    row.Name = First(o, "name"); row.Details = First(o, "details", "notes");
                    row.Type = "تذكير / التزام يومي";
                    var amount = MoneyMath.D(o, "amount");
                    var paid = Math.Max(0d, Math.Min(amount, MoneyMath.D(o, "paidAmount")));
                    var remaining = Math.Max(0d, amount - paid);
                    if (MoneyMath.B(o, "isPaid") || String.Equals((string)o["status"], "paid", StringComparison.OrdinalIgnoreCase)) { paid = amount; remaining = 0d; }
                    row.Total = F(amount); row.PaidAmount = F(paid); row.RemainingAmount = F(remaining);
                    row.Status = remaining <= 0.005d ? "مسدد" : paid > 0.005d ? "مسدد جزئياً" : "غير مسدد";
                    row.User = First(o, "createdBy", "user");
                    if (_dailyJournalStatusFilter == "unpaid" && row.Status != "غير مسدد") continue;
                    if (_dailyJournalStatusFilter == "partially_paid" && row.Status != "مسدد جزئياً") continue;
                    if (_dailyJournalStatusFilter == "paid" && row.Status != "مسدد") continue;
                }
                else if (_collection == "dailyClosings")
                {
                    row.Reference = First(o, "number", "id"); row.Date = First(o, "date"); row.Time = First(o, "time");
                    row.Name = First(o, "cashboxName", "cashboxId"); row.Details = First(o, "notes"); row.Type = "إغلاق يومي";
                    row.OpeningBalance = F(MoneyMath.D(o, "openingCashBalance"));
                    var expectedCash = MoneyMath.D(o, "bookBalance");
                    if (expectedCash == 0d) expectedCash = MoneyMath.D(o, "systemCashBalance");
                    var hasWindowsBookBalance = o["bookBalance"] != null || o["systemCashBalance"] != null;
                    if (!hasWindowsBookBalance && o["expectedCashInDrawer"] != null) expectedCash = MoneyMath.D(o, "expectedCashInDrawer");
                    row.Total = F(expectedCash) + (hasWindowsBookBalance ? String.Empty : " • صافي نقد اليوم");
                    var actualCash = MoneyMath.D(o, "actualCashBalance");
                    if (actualCash == 0d) actualCash = MoneyMath.D(o, "actualCashCounted");
                    row.ActualBalance = F(actualCash);
                    var diff = MoneyMath.D(o, "difference");
                    if (Math.Abs(diff) < 0.005d && MoneyMath.D(o, "differenceAmount") > 0.005d)
                    {
                        if (o["surplusAmount"] != null || o["deficitAmount"] != null)
                            diff = MoneyMath.D(o, "surplusAmount") - MoneyMath.D(o, "deficitAmount");
                        else if (hasWindowsBookBalance)
                            diff = actualCash - expectedCash;
                        else
                            diff = MoneyMath.D(o, "differenceAmount"); // Magnitude only when source record omitted surplus/deficit sign.
                    }
                    row.Difference = F(diff);
                    var receipts = MoneyMath.D(o, "totalReceipts");
                    if (receipts == 0d) receipts = MoneyMath.D(o, "cashSalesTotal") +
                        (o["customerPaymentsIn"] != null ? MoneyMath.D(o, "customerPaymentsIn") : MoneyMath.D(o, "customerReceiptsTotal"));
                    var payments = MoneyMath.D(o, "totalPayments");
                    if (payments == 0d) payments = MoneyMath.D(o, "cashPurchases") + MoneyMath.D(o, "debts") + MoneyMath.D(o, "cashReturnsTotal") + MoneyMath.D(o, "supplierPaymentsTotal") + MoneyMath.D(o, "dailyExpensesTotal") + MoneyMath.D(o, "operationalExpensesTotal");
                    row.Receipts = F(receipts); row.Payments = F(payments);
                    row.User = First(o, "createdBy", "user");
                    row.Status = MoneyMath.B(o, "isArchived") ? "مؤرشف" : "مغلق";
                }
                if (balances != null && accountList != null) { double bal; if (balances.TryGetValue(kv.Key, out bal)) row.Total = F(bal) + " • " + DoubleEntryAndBalanceEngine.BalanceStatus(bal); }
                if (_collection == "accounts" && typeTag != "all")
                {
                    var actualType = o["category"] == null ? "" : o["category"].ToString();
                    if (typeTag == "capital_drawings")
                    {
                        if (actualType != "capital" && actualType != "drawings") continue;
                    }
                    else if (!String.Equals(actualType, typeTag, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (!PassDateRange(row.Date, fromDate, toDate)) continue;
                if (query.Length > 0 && String.Join(" ", new[] { row.Id, row.Name, row.Date, row.Type, row.Quantity, row.Total, row.Status, kv.Value }).IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                _rows.Add(row);
            }
            if (_collection == "accounts" && _accountSortFilter != "default") SortAccountRows(_accountSortFilter);
            if (_collection == "invoices" || _collection == "quotations")
            {
                // Invoice and quotation lists are always newest-first, independent of tab,
                // filters or whether the source date is an ISO date or an epoch timestamp.
                var ordered = _rows.OrderByDescending(InvoiceActivityTimestamp)
                    .ThenByDescending(r => r.Time ?? String.Empty, StringComparer.Ordinal)
                    .ThenByDescending(r => r.Reference ?? String.Empty, StringComparer.Ordinal).ToList();
                _rows.Clear(); foreach (var item in ordered) _rows.Add(item);
            }
            else if (_collection == "transactions" || _collection == "dailyJournalEntries" || _collection == "dailyClosings")
            {
                var ordered = _rows.OrderByDescending(r => r.Date ?? String.Empty, StringComparer.Ordinal)
                    .ThenByDescending(r => r.Time ?? String.Empty, StringComparer.Ordinal).ToList();
                _rows.Clear(); foreach (var item in ordered) _rows.Add(item);
            }
            if (_collection == "accounts" && accountList != null)
            {
                RefreshAccountsOverview(accountList, balances, accountBalanceTransactions, archivedAccountsMode);
            }
            var productsPage = PageHost.Content as ProductsView;
            if (productsPage != null)
            {
                productsPage.SetProductContext(ReadObjects("products").ToList());
                productsPage.RefreshFilters();
            }
            var journalPage = PageHost.Content as JournalView;
            if (journalPage != null && _collection == "dailyJournalEntries")
                journalPage.SetSummary("عدد التذكيرات: " + _rows.Count + " • الإجمالي: " + F(_rows.Sum(r => ParseFirstNumber(r.Total))) + " • المدفوع: " + F(_rows.Sum(r => ParseFirstNumber(r.PaidAmount))) + " • المتبقي: " + F(_rows.Sum(r => ParseFirstNumber(r.RemainingAmount))));
            var dailyTransactionsPage = PageHost.Content as DailyTransactionsView;
            if (dailyTransactionsPage != null && _collection == "transactions")
            {
                var debitTotal = _rows.Sum(r => ParseFirstNumber(r.DebitTotal));
                var creditTotal = _rows.Sum(r => ParseFirstNumber(r.CreditTotal));
                dailyTransactionsPage.SetSummary("عدد الحركات: " + _rows.Count + " • إجمالي الجانب الأول: " + F(debitTotal) + " • إجمالي الجانب المقابل: " + F(creditTotal) + " • فرق التوازن: " + F(debitTotal - creditTotal));
            }
            var dailyClosingsPage = PageHost.Content as DailyClosingsView;
            if (dailyClosingsPage != null && _collection == "dailyClosings")
                dailyClosingsPage.SetSummary("عدد الإغلاقات: " + _rows.Count + " • المقبوضات: " + F(_rows.Sum(r => ParseFirstNumber(r.Receipts))) + " • المدفوعات: " + F(_rows.Sum(r => ParseFirstNumber(r.Payments))) + " • صافي فروق الجرد: " + F(_rows.Sum(r => ParseFirstNumber(r.Difference))));
            var displayTotal = _rows.Sum(r => ParseFirstNumber(r.Total));
            if (txtSectionTotals != null) txtSectionTotals.Text = "عدد السجلات: " + _rows.Count + "   •   مجموع القيم الرقمية المعروضة: " + F(displayTotal);
            var invoiceSummaryPage = PageHost.Content as InvoicesView;
            if (invoiceSummaryPage != null)
            {
                // The invoice screen owns a dedicated ObservableCollection. This avoids the
                // blank-grid defect caused by the generic workspace grid being rebound while
                // invoice rows are refreshed after save/sync/filter operations.
                invoiceSummaryPage.SetRows(_rows);
                // يُبقي العلامة الذهبية على التبويب الصحيح أيضاً عند الوصول للشاشة
                // من الشريط العلوي مباشرة (لا من أزرار التبويبات الداخلية).
                invoiceSummaryPage.SetActiveTab(_section);
                invoiceSummaryPage.SetSummary(_rows.Count, _rows.Sum(r => ParseFirstNumber(r.Total)), _rows.Sum(r => ParseFirstNumber(r.PaidAmount)), _rows.Sum(r => ParseFirstNumber(r.RemainingAmount)));
            }
            if (_section == "reports")
            {
                txtSectionSubtitle.Text = "فواتير محلية: " + _rows.Count + " • إجمالي الفواتير المعروضة: " + F(_rows.Sum(r => { double v; return Double.TryParse(r.Total, NumberStyles.Any, CultureInfo.InvariantCulture, out v) ? v : 0; }));
            }
            var servicePageMetrics = PageHost.Content as ServiceOrdersView;
            if (servicePageMetrics != null) servicePageMetrics.SetSummary(_rows.Count, _rows.Sum(r => ParseFirstNumber(r.Total)));
            var printingPageMetrics = PageHost.Content as PrintingCopyingView;
            if (printingPageMetrics != null)
            {
                var todayKey = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var todayRows = _rows.Where(r => r.Date == todayKey).ToList();
                printingPageMetrics.SetMetrics(todayRows.Sum(r => ParseFirstNumber(r.Total)), todayRows.Sum(r => { int n; return Int32.TryParse(r.Quantity, out n) ? n : 0; }), todayRows.Count, _rows.Sum(r => ParseFirstNumber(r.Total)), _rows.Sum(r => { int n; return Int32.TryParse(r.Quantity, out n) ? n : 0; }));
            }
            txtPending.Text = "سجلات: " + _rows.Count + " • في انتظار المزامنة: " + _sync.PendingCount;
            var selectedRowForActions = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
            var selectedNodeForActions = selectedRowForActions == null ? null : TryParseRow(selectedRowForActions);
            btnEdit.IsEnabled = selectedNodeForActions != null &&
                (_collection == "invoices" ? CanEditInvoiceRecord(selectedNodeForActions) :
                 _collection == "quotations" ? (HasPermission("create_sales") || HasPermission("edit_delete_sales")) && !String.Equals((string)selectedNodeForActions["status"], "converted", StringComparison.OrdinalIgnoreCase) :
                 _collection == "accounts" ? HasPermission("manage_accounts") :
                 _collection == "products" ? HasPermission("manage_products") :
                 _collection == "dailyJournalEntries" ? HasPermission("manage_daily_journal") :
                 _collection == "transactions" && _section == "transactions"
                     ? (CanEditTransaction(selectedNodeForActions) || !String.IsNullOrWhiteSpace((string)selectedNodeForActions["invoiceId"]))
                     :
                 _collection == "serviceOrders" || _collection == "printingCopyRecordsV31" ? HasPermission("manage_service_orders") : false);
            btnDelete.IsEnabled = selectedNodeForActions != null &&
                (_collection == "invoices" ? CanDeleteInvoiceRecord(selectedNodeForActions) :
                 _collection == "quotations" ? (HasPermission("create_sales") || HasPermission("edit_delete_sales")) && !MoneyMath.B(selectedNodeForActions, "isDeleted") :
                 _collection == "accounts" ? CanManageAccountRecord((string)selectedNodeForActions["category"]) :
                 _collection == "dailyJournalEntries" ? HasPermission("manage_daily_journal") :
                 _collection == "transactions" && _section == "transactions"
                     ? (CanEditTransaction(selectedNodeForActions) || !String.IsNullOrWhiteSpace((string)selectedNodeForActions["invoiceId"]))
                     :
                 _collection == "serviceOrders" || _collection == "printingCopyRecordsV31" ? HasPermission("manage_service_orders") : false);
        }
        private void OpenQuickDailyExpense(string presetNote)
        {
            if (!HasPermission("manage_expenses"))
            {
                MessageBox.Show("لا تملك صلاحية تسجيل المصروفات اليومية.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var account = _workspace.ReadCollection("accounts").FirstOrDefault(a => String.Equals((string)a["id"], "ACC-EXP-DAILY", StringComparison.Ordinal) && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")))
                ?? _workspace.ReadCollection("accounts").FirstOrDefault(a => String.Equals((string)a["category"], "daily_expense", StringComparison.Ordinal) && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")));
            if (account == null)
            {
                MessageBox.Show("حساب المصروفات اليومية (5200) غير متاح. افحص شجرة الحسابات الافتراضية.", "تعذر تسجيل المصروف", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try
            {
                var editor = new PartyVoucherWindow(_workspace, account, _session.Name, _session.Uid, null, presetNote) { Owner = this };
                if (editor.ShowDialog() == true)
                {
                    LoadRows();
                    SafeFireAndForget(TrySyncAsync(false), "مزامنة المصروف اليومي");
                }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح المصروف السريع", ex, "تعذر فتح المصروف السريع. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void OpenAccountRow(CloudRow row)
        {
            if (row == null) return;
            JObject account = null;
            try
            {
                account = _workspace.ReadCollection("accounts").FirstOrDefault(x =>
                    String.Equals((string)x["id"], row.Id, StringComparison.Ordinal) &&
                    !MoneyMath.B(x, "isDeleted"));
                if (account == null && !String.IsNullOrWhiteSpace(row.RawJson))
                    account = JObject.Parse(row.RawJson);
                if (account == null)
                {
                    MessageBox.Show("تعذر العثور على الحساب في قاعدة البيانات المحلية. حدّث البيانات ثم حاول مرة أخرى.", "فتح كشف الحساب", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر قراءة بيانات الحساب", ex, "تعذر قراءة بيانات الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى.");
                return;
            }
            OpenAccountDetail(account);
        }

        private void HandleAccountAction(string action)
        {
            var row = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
            if (row == null) return;
            JObject account;
            try { account = JObject.Parse(row.RawJson ?? "{}"); }
            catch { MessageBox.Show("تعذر قراءة بيانات الحساب المحدد."); return; }
            var accountId = (string)account["id"] ?? row.Id;
            var category = (string)account["category"] ?? "";
            if (action == "open") { OpenAccountDetail(account); return; }
            if (action == "voucher")
            {
                if (!CanAddAccountTransaction(category)) { MessageBox.Show("لا تملك صلاحية تسجيل سند لهذا الحساب."); return; }
                try
                {
                    var editor = new PartyVoucherWindow(_workspace, account, _session.Name, _session.Uid) { Owner = this };
                    if (editor.ShowDialog() == true) { LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة سند الحساب"); }
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح سند الحساب", ex, "تعذر فتح سند الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (action == "edit")
            {
                var canEdit = CanManageAccountRecord(category);
                if (!canEdit) { MessageBox.Show("لا تملك صلاحية تعديل هذا الحساب."); return; }
                var editor = new AccountEditorWindow(_workspace, account) { Owner = this };
                if (editor.ShowDialog() == true) { LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة تعديل الحساب"); }
                return;
            }
            if (action == "archive")
            {
                if (!CanManageAccountRecord(category)) { MessageBox.Show("لا تملك صلاحية أرشفة هذا الحساب."); return; }
                var archiveBalance = row.Total ?? "—";
                if (MessageBox.Show("الحساب: " + row.Name + "\nالرقم: " + row.Reference + "\nالرصيد الحالي: " + archiveBalance + "\nسيُخفى من القوائم النشطة مع الاحتفاظ بالحركات والفواتير التاريخية. هل تريد الأرشفة؟", "أرشفة حساب", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                try { _workspace.ArchiveAccount(accountId); LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة أرشفة الحساب"); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر أرشفة الحساب", ex, "تعذر أرشفة الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (action == "restore")
            {
                if (!CanManageAccountRecord(category)) { MessageBox.Show("لا تملك صلاحية استعادة هذا الحساب."); return; }
                try { _workspace.RestoreAccount(accountId); _accountCategoryFilter = "all"; LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة استعادة الحساب"); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر استعادة الحساب", ex, "تعذر استعادة الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (action == "delete")
            {
                if (!CanManageAccountRecord(category)) { MessageBox.Show("لا تملك صلاحية حذف هذا الحساب."); return; }
                if (MessageBox.Show("الحساب: " + row.Name + "\nالرقم: " + row.Reference + "\nالرصيد الحالي: " + (row.Total ?? "—") + "\nلن يُحذف إلا إذا كان بلا حركات أو فواتير ورصيده صفري. سيبقى الحذف منطقياً فقط. هل تريد المتابعة؟", "حذف حساب", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try { _workspace.DeleteUnusedAccount(accountId); LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة حذف الحساب"); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف الحساب", ex, "تعذر حذف الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            }
        }

        private void OpenAccountDetail(JObject account)
        {
            if (account == null) return;
            var accountCategory = (string)account["category"] ?? "";
            if (!CanViewAccountCategory(accountCategory)) { MessageBox.Show("لا تملك صلاحية عرض هذا التصنيف من الحسابات."); return; }
            if (_session.IsSubUser && !HasPermission("view_statements")) { MessageBox.Show("ليس لديك صلاحية عرض تفاصيل أو كشف الحساب."); return; }
            try
            {
                var detail = new AccountDetailWindow(_workspace, account, _session,
                    () => { LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة حركة الحساب"); },
                    (target, owner) => OpenInvoiceForAccount(target, owner),
                    (invoiceId, owner) => OpenInvoicePreviewFromLedger(invoiceId, owner));
                // كشف الحساب صفحة كاملة مستقلة داخل الشاشة الرئيسية، لا نافذة جانبية:
                // يُستبدل محتوى مساحة العمل بالكشف ويبقى زر «رجوع» ظاهراً في الأعلى.
                var host = detail.ActivateEmbedded(() => ReturnFromAccountStatement());
                _accountStatementPage = host;
                PageHost.Content = host;
                AnimateWorkspaceEntry(PageHost);
                ApplyDensityRecursive(PageHost);
                if (_darkTheme) ApplyThemeRecursive(PageHost);
                ShowBackBar("كشف الحساب: " + (account["name"] == null ? "" : account["name"].ToString()));
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح كشف الحساب", ex, "تعذر فتح كشف الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void OpenInvoicePreviewFromLedger(string invoiceId, Window owner)
        {
            if (String.IsNullOrWhiteSpace(invoiceId)) return;
            var invoice = _workspace.ReadCollection("invoices").FirstOrDefault(x => String.Equals((string)x["id"], invoiceId, StringComparison.Ordinal));
            if (invoice == null || MoneyMath.B(invoice, "isDeleted")) { MessageBox.Show("الفاتورة المرتبطة غير موجودة أو محذوفة."); return; }
            var kind = (string)invoice["kind"] ?? "";
            var canView = kind == "purchase" ? HasPermission("view_purchases") || HasPermission("view_reports") :
                kind == "sale" || kind == "sale_return" ? HasPermission("view_sales") || HasPermission("view_reports") : HasPermission("view_reports");
            if (!canView) { MessageBox.Show("لا تملك صلاحية عرض تفاصيل هذه الفاتورة."); return; }
            try
            {
                var preview = new InvoiceDetailsWindow(invoice, ReadStore(), _session.Name, HasPermission("export_share_pdf")) { Owner = owner ?? this };
                preview.ShowDialog();
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح معاينة الفاتورة", ex, "تعذر فتح معاينة الفاتورة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void OpenInvoiceForAccount(JObject account, Window owner)
        {
            if (account == null) return;
            var category = (string)account["category"] ?? "";
            var kind = category == "supplier" ? "purchase" : category == "customer" ? "sale" : "";
            if (kind.Length == 0) { MessageBox.Show("إنشاء فاتورة من كشف الحساب متاح للعملاء والموردين فقط."); return; }
            var requiredPermission = kind == "purchase" ? "create_purchases" : "create_sales";
            if (!HasPermission(requiredPermission)) { MessageBox.Show(kind == "purchase" ? "لا تملك صلاحية إنشاء فاتورة مشتريات." : "لا تملك صلاحية إنشاء فاتورة مبيعات."); return; }
            if (MoneyMath.B(account, "isDeleted") || MoneyMath.B(account, "isArchived")) { MessageBox.Show("الحساب محذوف أو مؤرشف؛ استعده قبل إنشاء فاتورة جديدة."); return; }
            try
            {
                var editor = new InvoiceEditorWindow(_workspace, kind, null, _session.Name, false, (string)account["id"], HasPermission("export_share_pdf")) { Owner = owner ?? this };
                if (editor.ShowDialog() == true)
                {
                    LoadRows();
                    SafeFireAndForget(TrySyncAsync(false), "مزامنة فاتورة الحساب");
                }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر إنشاء الفاتورة", ex, "تعذر إنشاء الفاتورة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void SortAccountRows(string sortTag)
        {
            if (_rows == null || _rows.Count < 2) return;
            IEnumerable<CloudRow> ordered = _rows;
            if (sortTag == "name")
                ordered = _rows.OrderBy(row => row.Name ?? String.Empty, StringComparer.CurrentCultureIgnoreCase);
            else if (sortTag == "debt_desc")
                ordered = _rows.OrderByDescending(row => AccountDebtSortValue(row));
            else if (sortTag == "transactions_desc")
                ordered = _rows.OrderByDescending(row => ParseInteger(row.Quantity));
            else if (sortTag == "recent")
                ordered = _rows.OrderByDescending(row => row.LastActivityAt);
            else return;
            var sortedRows = ordered.ToList();
            _rows.Clear();
            foreach (var sortedRow in sortedRows) _rows.Add(sortedRow);
        }

        private static double AccountDebtSortValue(CloudRow row)
        {
            if (row == null) return 0d;
            var balance = ParseFirstNumber(row.Total);
            JObject account = null;
            try { if (!String.IsNullOrWhiteSpace(row.RawJson)) account = JObject.Parse(row.RawJson); } catch { }
            var category = account == null ? String.Empty : (string)account["category"] ?? String.Empty;
            if (String.Equals(category, "customer", StringComparison.OrdinalIgnoreCase) || String.Equals(category, "customers", StringComparison.OrdinalIgnoreCase))
                return Math.Max(0d, -balance);
            if (String.Equals(category, "supplier", StringComparison.OrdinalIgnoreCase))
                return Math.Max(0d, balance);
            return Math.Abs(balance);
        }

        private static int ParseInteger(string value)
        {
            int result;
            return Int32.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result) ? result : 0;
        }

        private static long InvoiceActivityTimestamp(CloudRow row)
        {
            if (row == null) return 0L;
            JObject invoice = null;
            if (!String.IsNullOrWhiteSpace(row.RawJson))
            {
                try { invoice = JObject.Parse(row.RawJson); }
                catch { invoice = null; }
            }

            // Prefer the business invoice date and time. Fall back to creation/update stamps
            // for migrated records that do not carry a separate date field.
            var dateText = invoice == null ? row.Date : (string)invoice["date"] ?? row.Date;
            var timeText = invoice == null ? row.Time : (string)invoice["time"] ?? row.Time;
            long numericDate;
            if (Int64.TryParse(dateText, NumberStyles.Integer, CultureInfo.InvariantCulture, out numericDate) && numericDate > 0)
            {
                // Some migrated documents store a compact yyyyMMdd date instead of ISO text.
                if (numericDate >= 19000101L && numericDate <= 29991231L)
                {
                    DateTime compactDate;
                    if (DateTime.TryParseExact(numericDate.ToString(CultureInfo.InvariantCulture), "yyyyMMdd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out compactDate))
                        return new DateTimeOffset(compactDate).ToUnixTimeMilliseconds();
                }
                return numericDate < 100000000000L ? numericDate * 1000L : numericDate;
            }

            DateTimeOffset parsedDate;
            var combined = String.IsNullOrWhiteSpace(timeText) ? dateText : (dateText ?? String.Empty) + " " + timeText;
            if (!String.IsNullOrWhiteSpace(combined) && DateTimeOffset.TryParse(combined, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out parsedDate))
                return parsedDate.ToUnixTimeMilliseconds();

            if (invoice != null)
            {
                foreach (var key in new[] { "timestamp", "createdAt", "updatedAt", "issuedAt" })
                {
                    var token = invoice[key];
                    if (token == null || token.Type == JTokenType.Null) continue;
                    long stamp;
                    if (Int64.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out stamp) && stamp > 0)
                        return stamp < 100000000000L ? stamp * 1000L : stamp;
                    if (DateTimeOffset.TryParse(token.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out parsedDate))
                        return parsedDate.ToUnixTimeMilliseconds();
                }
            }
            return 0L;
        }

        private static long TransactionActivityTimestamp(JObject transaction)
        {
            if (transaction == null) return 0L;
            var stamp = MoneyMath.Safe(transaction["timestamp"]);
            if (stamp > 0) return (long)stamp;
            stamp = MoneyMath.Safe(transaction["date"]);
            if (stamp > 0) return (long)stamp;
            DateTime parsed;
            var date = (string)transaction["date"] ?? String.Empty;
            var time = (string)transaction["time"] ?? "00:00:00";
            return DateTime.TryParse(date + " " + time, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)
                ? new DateTimeOffset(parsed).ToUnixTimeMilliseconds() : 0L;
        }

        private static long AccountActivityTimestamp(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw)) return 0L;
            JObject account;
            try { account = JObject.Parse(raw); } catch { return 0L; }
            foreach (var key in new[] { "lastActivityAt", "updatedAt", "createdAt" })
            {
                var token = account[key];
                if (token == null || token.Type == JTokenType.Null) continue;
                long number;
                if (Int64.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)) return number;
                DateTimeOffset parsed;
                if (DateTimeOffset.TryParse(token.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out parsed)) return parsed.ToUnixTimeMilliseconds();
            }
            return 0L;
        }

        private void RefreshAccountsOverview(IList<JObject> accounts, IDictionary<string, double> balances, IList<JObject> transactions, bool archivedMode)
        {
            var page = PageHost.Content as AccountsView;
            if (page == null) return;
            var active = accounts.Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active"))).ToList();
            var trialAccounts = accounts.Where(a => !MoneyMath.B(a, "isDeleted")).ToList();
            var activeTransactions = (transactions ?? new List<JObject>()).Where(t => !MoneyMath.B(t, "isArchived")).ToList();
            var activeBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, activeTransactions, false);
            double lahuTotal = 0d;
            double alayhTotal = 0d;
            double trialDebit = 0d;
            double trialCredit = 0d;
            foreach (var account in trialAccounts)
            {
                var accountId = (string)account["id"] ?? String.Empty;
                double balance;
                if (!activeBalances.TryGetValue(accountId, out balance)) balance = MoneyMath.D(account, "openingBalance");
                if (balance > 0.005d) lahuTotal += balance;
                else if (balance < -0.005d) alayhTotal += Math.Abs(balance);
                var debitParty = DoubleEntryAndBalanceEngine.IsDebitPartyAccount(account);
                var debitNature = String.Equals((string)account["nature"] ?? "debit", "debit", StringComparison.OrdinalIgnoreCase);
                var normalDebitSide = debitParty ? balance < -0.005d : debitNature ? balance > 0.005d : balance < -0.005d;
                if (normalDebitSide) trialDebit += Math.Abs(balance);
                else if (Math.Abs(balance) > 0.005d) trialCredit += Math.Abs(balance);
            }
            var canSeeTrial = HasPermission("view_reports") || HasPermission("view_capital_report") || HasPermission("manage_accounts");
            page.SetOverview(active.Count.ToString("N0", CultureInfo.InvariantCulture), canSeeTrial ? F(lahuTotal) : "محمي", canSeeTrial ? F(alayhTotal) : "محمي", canSeeTrial ? F(trialDebit - trialCredit) : "محمي");
            var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "all", "جميع الحسابات" }, { "customer", "العملاء" }, { "supplier", "الموردون" }, { "cashbox", "الصناديق النقدية" },
                { "bank", "البنوك والمصارف" }, { "wallet", "المحافظ الإلكترونية" }, { "capital_drawings", "رأس المال والسحوبات" },
                { "expense", "المصروفات التشغيلية" }, { "daily_expense", "المصروفات اليومية" }, { "revenue", "الإيرادات والمبيعات" }
            };
            var categoryIds = new[] { "all", "customer", "supplier", "cashbox", "bank", "wallet", "capital_drawings", "expense", "daily_expense", "revenue" };
            var summaries = new List<AccountCategoryCardData>();
            foreach (var categoryId in categoryIds)
            {
                var subset = categoryId == "all" ? active : active.Where(a => AccountMatchesCategory(a, categoryId)).ToList();
                var permitted = CanViewAccountCategory(categoryId);
                var balanceText = SummarizeAccountBalances(categoryId, subset, activeBalances, trialDebit - trialCredit);
                summaries.Add(new AccountCategoryCardData { Id = categoryId, Count = subset.Count, IsRestricted = !permitted, BalanceText = balanceText, Description = categoryId == "all" ? "كل الحسابات النشطة" : titles[categoryId] + " • " + subset.Count.ToString("N0") + " حساب" });
            }
            var store = ReadStore();
            foreach (var custom in (store["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>().Where(x => !MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isDeleted")))
            {
                var id = (string)custom["id"] ?? "";
                if (id.Length == 0) continue;
                var subset = active.Where(a => String.Equals((string)a["category"], id, StringComparison.Ordinal)).ToList();
                var balanceText = SummarizeCustomAccountBalances(subset, activeBalances, (string)custom["nature"] ?? "debit");
                summaries.Add(new AccountCategoryCardData { Id = id, Count = subset.Count, IsRestricted = !CanViewAccountCategory(id), BalanceText = balanceText, Description = (string)custom["name"] + " • تصنيف مخصص" });
            }
            page.SetCustomCategories((store["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>());
            page.SetCategorySummaries(summaries);
            var monthPrefix = DateTime.Today.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var expenseBreakdown = new List<KeyValuePair<string, double>>();
            foreach (var expenseAccount in active.Where(a => String.Equals((string)a["category"], "expense", StringComparison.OrdinalIgnoreCase)))
            {
                var expenseId = (string)expenseAccount["id"] ?? String.Empty;
                var amount = (transactions ?? new List<JObject>()).Where(t => !MoneyMath.B(t, "isDeleted") && !MoneyMath.B(t, "isArchived") && ((string)t["date"] ?? String.Empty).StartsWith(monthPrefix, StringComparison.Ordinal))
                    .SelectMany(t => (t["lines"] as JArray ?? new JArray()).OfType<JObject>())
                    .Where(line => String.Equals((string)line["accountId"], expenseId, StringComparison.Ordinal))
                    .Sum(line => MoneyMath.D(line, "debit") - MoneyMath.D(line, "credit"));
                if (amount > 0.005d) expenseBreakdown.Add(new KeyValuePair<string, double>((string)expenseAccount["name"] ?? expenseId, amount));
            }
            page.SetExpenseBreakdown(expenseBreakdown);
            var customTitle = (store["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>()
                .FirstOrDefault(x => String.Equals((string)x["id"], _accountCategoryFilter, StringComparison.Ordinal));
            var selectedTitle = titles.ContainsKey(_accountCategoryFilter) ? titles[_accountCategoryFilter] : customTitle == null ? _accountCategoryFilter : (string)customTitle["name"];
            // حالة «الشاشة المستقلة» تُحفظ عند اختيار تصنيف أو الدخول للأرشيف،
            // وإعادة تحميل الصفوف بعد فتح كشف حساب لا تعيد البطاقات إلى الشاشة.
            var accountsListMode = _accountCategoryFilter != "all" || archivedMode;
            page.SetSelectedCategory(_accountCategoryFilter, selectedTitle, archivedMode, accountsListMode);
            var displayedAccounts = new HashSet<string>(_rows.Select(r => r.Id), StringComparer.Ordinal);
            double displayedLahu = 0d, displayedAlayh = 0d;
            double displayedTrialDebit = 0d, displayedTrialCredit = 0d;
            foreach (var account in accounts.Where(a => displayedAccounts.Contains((string)a["id"] ?? String.Empty)))
            {
                var accountId = (string)account["id"] ?? String.Empty;
                double balance;
                if (balances == null || !balances.TryGetValue(accountId, out balance)) balance = MoneyMath.D(account, "openingBalance");
                var debitParty = DoubleEntryAndBalanceEngine.IsDebitPartyAccount(account);
                var debitNature = String.Equals((string)account["nature"] ?? "debit", "debit", StringComparison.OrdinalIgnoreCase);
                if (balance > 0.005d) displayedLahu += balance;
                else if (balance < -0.005d) displayedAlayh += Math.Abs(balance);
                if (debitParty)
                {
                    if (balance < 0) displayedTrialDebit += Math.Abs(balance); else displayedTrialCredit += balance;
                }
                else if (debitNature)
                {
                    if (balance >= 0) displayedTrialDebit += balance; else displayedTrialCredit += Math.Abs(balance);
                }
                else
                {
                    if (balance >= 0) displayedTrialCredit += balance; else displayedTrialDebit += Math.Abs(balance);
                }
            }
            page.SetTableSummary(_rows.Count, F(displayedLahu), F(displayedAlayh), F(displayedTrialDebit - displayedTrialCredit), archivedMode);
            page.RecordsGrid.IsReadOnly = true;
        }

        private static string SummarizeAccountBalances(string category, IList<JObject> accounts, IDictionary<string, double> balances, double trialDifference)
        {
            if (category == "all") return "فرق قيود اليومية: " + F(trialDifference);
            var accountList = accounts ?? new List<JObject>();
            var values = accountList.Select(a =>
            {
                var id = (string)a["id"] ?? String.Empty;
                double value;
                return balances != null && balances.TryGetValue(id, out value) ? value : MoneyMath.D(a, "openingBalance");
            }).ToList();
            if (category == "capital_drawings")
            {
                var capital = accountList.Where(a => String.Equals((string)a["category"], "capital", StringComparison.OrdinalIgnoreCase))
                    .Select(a => { double value; return balances != null && balances.TryGetValue((string)a["id"] ?? String.Empty, out value) ? value : MoneyMath.D(a, "openingBalance"); }).Sum();
                var drawings = accountList.Where(a => String.Equals((string)a["category"], "drawings", StringComparison.OrdinalIgnoreCase))
                    .Select(a => { double value; return balances != null && balances.TryGetValue((string)a["id"] ?? String.Empty, out value) ? value : MoneyMath.D(a, "openingBalance"); }).Sum();
                return "رأس المال: " + F(capital) + " • المسحوبات: " + F(drawings) + " • الصافي: " + F(capital - drawings);
            }
            var owed = values.Where(v => v < -0.005d).Sum(v => Math.Abs(v));
            var credit = values.Where(v => v > 0.005d).Sum();
            if (category == "customer") return "عليهم: " + F(owed) + " • لهم: " + F(credit);
            if (category == "supplier") return "علينا: " + F(credit) + " • لنا: " + F(owed);
            if (category == "cashbox" || category == "bank" || category == "wallet") return "السيولة المتاحة: " + F(values.Sum());
            if (category == "expense" || category == "daily_expense") return "صافي المصروف: " + F(values.Sum(v => Math.Max(0d, v)));
            if (category == "revenue") return "صافي الإيرادات: " + F(values.Sum());
            return "صافي الرصيد: " + F(values.Sum());
        }

        private static string SummarizeCustomAccountBalances(IList<JObject> accounts, IDictionary<string, double> balances, string nature)
        {
            var values = (accounts ?? new List<JObject>()).Select(a =>
            {
                var id = (string)a["id"] ?? String.Empty;
                double value;
                return balances != null && balances.TryGetValue(id, out value) ? value : MoneyMath.D(a, "openingBalance");
            }).ToList();
            var first = values.Where(v => v < -0.005d).Sum(v => Math.Abs(v));
            var second = values.Where(v => v > 0.005d).Sum();
            return String.Equals(nature, "credit", StringComparison.OrdinalIgnoreCase)
                ? "له رصيد: " + F(second) + " • عليه: " + F(first)
                : "عليهم: " + F(first) + " • لهم: " + F(second);
        }

        private bool CanViewAccountCategory(string category)
        {
            category = (category ?? String.Empty).Trim().ToLowerInvariant();
            if (category == "cashbox" || category == "bank" || category == "wallet") return HasPermission("manage_cashboxes");
            if (category == "capital_drawings" || category == "capital" || category == "drawings") return HasPermission("view_capital_report");
            if (category == "expense" || category == "daily_expense") return HasPermission("manage_expenses") || HasPermission("view_reports");
            if (category.StartsWith("revenue", StringComparison.Ordinal)) return HasPermission("view_sales") || HasPermission("view_reports");
            return HasPermission("view_accounts") || HasPermission("manage_accounts");
        }

        private static JObject TryParseRow(CloudRow row)
        {
            if (row == null || String.IsNullOrWhiteSpace(row.RawJson)) return null;
            try { return JObject.Parse(row.RawJson); } catch { return null; }
        }

        private bool CanAddAccountTransaction(string category)
        {
            category = (category ?? String.Empty).Trim().ToLowerInvariant();
            if (category == "cashbox" || category == "bank" || category == "wallet") return HasPermission("manage_cashboxes");
            if (category == "capital" || category == "drawings" || category == "capital_drawings")
                return HasPermission("view_capital_report") && HasPermission("manage_accounts");
            if (category == "expense" || category == "daily_expense") return HasPermission("manage_expenses");
            return HasPermission("add_payments") || HasPermission("manage_accounts");
        }

        private bool CanManageAccountRecord(string category)
        {
            category = (category ?? String.Empty).Trim().ToLowerInvariant();
            if (category == "cashbox" || category == "bank" || category == "wallet") return HasPermission("manage_cashboxes");
            return HasPermission("manage_accounts");
        }

        private bool CanCreateAccountInSelectedCategory()
        {
            var category = (_accountCategoryFilter ?? "all").Trim().ToLowerInvariant();
            if (category == "cashbox" || category == "bank" || category == "wallet") return HasPermission("manage_cashboxes");
            return HasPermission("manage_accounts");
        }

        private async void CreateAccountFromAccountsView()
        {
            if (_collection != "accounts" || !CanCreateAccountInSelectedCategory())
            {
                MessageBox.Show("لا تملك صلاحية إنشاء حساب في هذا التصنيف.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var initialCategory = _accountCategoryFilter == "all" ? null : _accountCategoryFilter == "capital_drawings" ? "capital" : _accountCategoryFilter;
            var accountEditor = new AccountEditorWindow(_workspace, null, initialCategory) { Owner = this };
            if (accountEditor.ShowDialog() == true)
            {
                LoadRows();
                await TrySyncAsync(false);
            }
        }

        private static bool AccountMatchesCategory(JObject account, string category)
        {
            var actual = account == null ? "" : (string)account["category"] ?? "";
            if (category == "capital_drawings") return actual == "capital" || actual == "drawings";
            if (category == "revenue") return actual.StartsWith("revenue", StringComparison.OrdinalIgnoreCase);
            return String.Equals(actual, category, StringComparison.OrdinalIgnoreCase);
        }

        private static bool AccountMatchesBalanceFilter(JObject account, double balance, string filter)
        {
            if (filter == "zero") return Math.Abs(balance) <= 0.005d;
            if (Math.Abs(balance) <= 0.005d) return false;
            if (filter == "alayh") return balance < -0.005d;
            if (filter == "lahu") return balance > 0.005d;
            return true;
        }

        private static string AccountCategoryLabel(string category, IDictionary<string, string> customNames)
        {
            string customName;
            if (customNames != null && customNames.TryGetValue(category ?? "", out customName)) return customName;
            switch (category ?? "")
            {
                case "customer": case "customers": return "عميل";
                case "supplier": return "مورد";
                case "cashbox": return "صندوق نقدي";
                case "bank": return "بنك";
                case "wallet": return "محفظة إلكترونية";
                case "capital": return "رأس مال";
                case "drawings": return "مسحوبات";
                case "expense": return "مصروف تشغيلي";
                case "daily_expense": return "مصروف يومي";
                case "revenue": case "revenue_contra": return "إيراد / مردود";
                default: return category;
            }
        }

        private static string First(JObject o, params string[] names)
        {
            foreach (var n in names) if (o[n] != null && o[n].Type != JTokenType.Null) { var v = o[n].ToString(); if (v.Length > 0) return v; }
            return "—";
        }

        private static string FormatTimestampOrDate(string value)
        {
            if (String.IsNullOrWhiteSpace(value) || value == "—") return "—";
            DateTime parsed;
            if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out parsed))
                return parsed.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            long epoch;
            if (Int64.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out epoch))
            {
                try
                {
                    if (epoch > 0 && epoch < 100000000000L) epoch *= 1000L;
                    return DateTimeOffset.FromUnixTimeMilliseconds(epoch).LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                }
                catch { }
            }
            return value;
        }
        private bool _syncingWorkspaceDates;

        private static DateTime? ParseWorkspaceDate(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return null;
            DateTime parsed;
            if (DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)) return parsed.Date;
            return DateTime.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.None, out parsed) ? parsed.Date : (DateTime?)null;
        }

        private static string WorkspaceDateText(DatePicker picker)
        {
            return picker == null || !picker.SelectedDate.HasValue
                ? String.Empty
                : picker.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        /// <summary>يضبط تاريخَي شريط العمل من دون إطلاق تصفية مزدوجة.</summary>
        private void SetWorkspaceDateRange(string from, string to)
        {
            _syncingWorkspaceDates = true;
            try
            {
                if (dpDateFrom != null) dpDateFrom.SelectedDate = ParseWorkspaceDate(from);
                if (dpDateTo != null) dpDateTo.SelectedDate = ParseWorkspaceDate(to);
            }
            finally { _syncingWorkspaceDates = false; }
        }

        private void Filter_DateChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingWorkspaceDates) return;
            if (_collection.Length > 0 && DataPanel.Visibility == Visibility.Visible) LoadRows();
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
        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            var now = DateTime.UtcNow;
            if ((now - _lastManualSyncClickUtc).TotalMilliseconds < 800d) return;
            _lastManualSyncClickUtc = now;
            await TrySyncAsync(true);
        }

        private async void New_Click(object sender, RoutedEventArgs e)
        {
            if (!btnNew.IsEnabled) return;
            if (_collection == "invoices")
            {
                if (_section == "returns")
                {
                    await ProcessReturnForSelectedInvoiceAsync();
                    return;
                }
                var kind = _section == "purchases" ? "purchase" : "sale";
                var editor = new InvoiceEditorWindow(_workspace, kind, null, _session.Name, _section == "wholesale", null, HasPermission("export_share_pdf")) { Owner = this };
                if (editor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                return;
            }
            if (_collection == "accounts")
            {
                var initialCategory = _accountCategoryFilter == "all" ? null : _accountCategoryFilter == "capital_drawings" ? "capital" : _accountCategoryFilter;
                var accountEditor = new AccountEditorWindow(_workspace, null, initialCategory) { Owner = this };
                if (accountEditor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                return;
            }
            if (_collection == "dailyJournalEntries")
            {
                var journalEditor = new DailyJournalEditorWindow(_workspace, null) { Owner = this };
                if (journalEditor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                return;
            }
            if (_collection == "transactions" && _section == "transactions")
            {
                if (!HasPermission("manage_daily_journal")) { MessageBox.Show("لا تملك صلاحية إنشاء القيود المحاسبية اليدوية.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
                var manualEditor = new ManualJournalWindow(_workspace, _session, null) { Owner = this };
                if (manualEditor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                return;
            }
            if (_collection == "quotations")
            {
                var quotationEditor = new QuotationEditorWindow(_workspace, null, _session.Name, HasPermission("export_share_pdf")) { Owner = this };
                if (quotationEditor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                return;
            }
            if (_collection == "products")
            {
                if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية إدارة المنتجات."); return; }
                try
                {
                    var editor = new ProductEditorWindow(ReadStore(), _workspace.ReadCollection("warehouses"), _workspace.ReadCollection("products"), HasPermission("view_product_cost")) { Owner = this };
                    if (editor.ShowDialog() == true)
                    {
                        _workspace.SaveProduct(editor.Product, editor.SelectedWarehouseId, editor.RequestedQuantity,
                            HasPermission("manage_accounts"), HasPermission("stock_adjustment"), editor.PostOpeningStockJournal, _session.Name);
                        LoadRows();
                        await TrySyncAsync(false);
                    }
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ الصنف", ex, "تعذر حفظ الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            }
        }
        private async Task ProcessReturnForSelectedInvoiceAsync()
        {
            var selected = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
            if (selected == null || _collection != "invoices" || _section != "returns")
            {
                MessageBox.Show("حدد فاتورة بيع أو شراء من قائمة المرتجعات أولاً، ثم اضغط إنشاء مرتجع.", "اختيار الفاتورة الأصلية", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!HasPermission("manage_returns")) { MessageBox.Show("لا تملك صلاحية إدارة المرتجعات."); return; }
            JObject invoice;
            try { invoice = JObject.Parse(selected.RawJson); }
            catch { MessageBox.Show("تعذر قراءة الفاتورة المحددة."); return; }
            if (MoneyMath.B(invoice, "isProgrammingAndPrintingDailyInvoiceV31"))
            { MessageBox.Show("فاتورة خدمات اليوم لا تقبل مرتجعاً مباشراً؛ عدّل سجلات الخدمة والطباعة المصدرية.", "فاتورة محمية", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            var returnWindow = new InvoiceReturnWindow(invoice) { Owner = this };
            if (returnWindow.ShowDialog() != true) return;
            if (MessageBox.Show("سيتم تحديث الفاتورة الأصلية، وتسجيل معاملة مرتجع، وتعديل كميات المخزون وفق الكميات المحددة. العملية ذرية ولا تُنشئ فاتورة ثانية. هل تريد الاعتماد؟", "اعتماد مرتجع الفاتورة", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try
            {
                _workspace.CommitInvoiceReturn(invoice, returnWindow.RequestedQuantities, _session.Name);
                LoadRows();
                await TrySyncAsync(false);
                MessageBox.Show("تم ترحيل المرتجع وتحديث الفاتورة الأصلية والمخزون والقيود المحاسبية.", "تم اعتماد المرتجع", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر اعتماد المرتجع", ex, "تعذر اعتماد المرتجع. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى.");
            }
        }

        private async void ConvertQuotation_Click(object sender, RoutedEventArgs e)
        {
            var selected = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
            if (_collection != "quotations" || selected == null || !HasPermission("create_sales"))
            {
                MessageBox.Show("حدد عرض سعر نشطاً وتأكد من امتلاك صلاحية إنشاء فاتورة بيع.", "تحويل عرض السعر", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            JObject quotation;
            try { quotation = JObject.Parse(selected.RawJson ?? "{}"); }
            catch { MessageBox.Show("تعذر قراءة عرض السعر المحدد."); return; }
            if (String.Equals((string)quotation["status"], "converted", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show("تم تحويل عرض السعر مسبقاً.", "تحويل عرض السعر", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (MessageBox.Show("سيتم إنشاء فاتورة مبيعات فعلية بنفس الأصناف والأسعار، وترحيل المخزون والقيود، ثم وضع علامة (تم التحويل) على عرض السعر. طريقة الدفع الافتراضية نقدي. هل تريد المتابعة؟", "تحويل عرض السعر إلى فاتورة", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try
            {
                var invoice = _workspace.ConvertQuotationToInvoice((string)quotation["id"], _session.Name);
                LoadRows();
                await TrySyncAsync(false);
                MessageBox.Show("تم تحويل العرض إلى الفاتورة " + (string)invoice["number"] + " بنجاح.", "تم التحويل", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر تحويل عرض السعر", ex, "تعذر تحويل عرض السعر. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void OpenUnifiedTransactionDetails()
        {
            var row = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
            if (row == null) return;
            JObject tx;
            try { tx = JObject.Parse(row.RawJson ?? "{}"); }
            catch { MessageBox.Show("تعذر قراءة تفاصيل المعاملة."); return; }
            var invoiceId = (string)tx["invoiceId"] ?? String.Empty;
            if (!String.IsNullOrWhiteSpace(invoiceId)) { OpenInvoicePreviewFromLedger(invoiceId, this); return; }
            var closingId = (string)tx["dailyClosingId"] ?? String.Empty;
            if (!String.IsNullOrWhiteSpace(closingId))
            {
                Navigate("dailyClosings");
                txtSearch.Text = closingId;
                return;
            }
            var accountId = (string)tx["partyId"] ?? (string)tx["fromAccountId"] ?? (string)tx["toAccountId"] ?? String.Empty;
            var account = _workspace.ReadCollection("accounts").FirstOrDefault(a => String.Equals((string)a["id"], accountId, StringComparison.Ordinal));
            var lines = (tx["lines"] as JArray ?? new JArray()).OfType<JObject>()
                .Select(line => (string)line["accountId"] + " | الجانب الأول: " + F(MoneyMath.D(line, "debit")) + " | الجانب المقابل: " + F(MoneyMath.D(line, "credit")) + " | " + ((string)line["memo"] ?? String.Empty));
            var message = "المرجع: " + ((string)tx["docRef"] ?? row.Id) + Environment.NewLine +
                "النوع: " + TransactionTypeLabel(tx) + Environment.NewLine +
                "التاريخ: " + ((string)tx["date"] ?? "") + " " + ((string)tx["time"] ?? "") + Environment.NewLine +
                "البيان: " + ((string)tx["description"] ?? "") + Environment.NewLine +
                "المبلغ: " + F(MoneyMath.D(tx, "amount")) + Environment.NewLine +
                "المستخدم: " + ((string)tx["user"] ?? "") + Environment.NewLine +
                (account == null ? String.Empty : "الحساب المرتبط: " + ((string)account["name"] ?? accountId) + Environment.NewLine) +
                Environment.NewLine + "الأطراف المحاسبية:" + Environment.NewLine + String.Join(Environment.NewLine, lines);
            MessageBox.Show(message, "تفاصيل المعاملة اليومية", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void OpenSelectedDailyClosingDetails()
        {
            var row = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
            if (row == null) return;
            JObject close;
            try { close = JObject.Parse(row.RawJson ?? "{}"); }
            catch { MessageBox.Show("تعذر قراءة محضر الإغلاق."); return; }
            var detailRows = BuildDailyClosingReportRows(close);
            ShowClosingDetailsWindow("تفاصيل الإغلاق اليومي", "محضر " + row.Reference + " • " + row.Date + " • " + row.Name,
                detailRows, () => ExportDailyClosingPdf(row));
        }

        private List<IList<string>> BuildDailyClosingReportRows(JObject close)
        {
            var result = new List<IList<string>>();
            Action<string, string, string> add = (section, label, value) => result.Add(new List<string> { section, label, value ?? "—" });
            // Android V1.3.76 stores expectedCashInDrawer as the day's net cash movement,
            // while this Windows cash-count workflow stores the ledger closing balance.
            // Never mix those meanings when opening a migrated closing record.
            var androidCustomerReceipts = close["customerPaymentsIn"] != null
                ? MoneyMath.D(close, "customerPaymentsIn") : MoneyMath.D(close, "customerReceiptsTotal");
            var receipts = close["totalReceipts"] == null
                ? MoneyMath.D(close, "cashSalesTotal") + androidCustomerReceipts
                : MoneyMath.D(close, "totalReceipts");
            var payments = close["totalPayments"] == null
                ? MoneyMath.D(close, "cashPurchases") + MoneyMath.D(close, "debts") + MoneyMath.D(close, "cashReturnsTotal") + MoneyMath.D(close, "supplierPaymentsTotal") + MoneyMath.D(close, "dailyExpensesTotal") + MoneyMath.D(close, "operationalExpensesTotal")
                : MoneyMath.D(close, "totalPayments");
            var hasWindowsBookBalance = close["bookBalance"] != null || close["systemCashBalance"] != null;
            var bookBalance = close["bookBalance"] != null ? MoneyMath.D(close, "bookBalance") : MoneyMath.D(close, "systemCashBalance");
            var actualBalance = close["actualCashBalance"] == null ? MoneyMath.D(close, "actualCashCounted") : MoneyMath.D(close, "actualCashBalance");
            var difference = close["difference"] != null ? MoneyMath.D(close, "difference") :
                (close["surplusAmount"] != null || close["deficitAmount"] != null
                    ? MoneyMath.D(close, "surplusAmount") - MoneyMath.D(close, "deficitAmount")
                    : close["differenceAmount"] != null ? (actualBalance >= bookBalance ? MoneyMath.D(close, "differenceAmount") : -MoneyMath.D(close, "differenceAmount"))
                    : hasWindowsBookBalance ? actualBalance - bookBalance : 0d);
            add("بيانات المحضر", "رقم الإغلاق", First(close, "number", "id"));
            add("بيانات المحضر", "التاريخ", First(close, "date"));
            add("بيانات المحضر", "الوقت", First(close, "time"));
            add("بيانات المحضر", "الصندوق", First(close, "cashboxName", "cashboxId"));
            add("بيانات المحضر", "المستخدم", First(close, "createdBy", "user"));
            add("أرصدة الإغلاق", "الرصيد الافتتاحي", F(MoneyMath.D(close, "openingCashBalance")));
            add("أرصدة الإغلاق", "إجمالي المقبوضات", F(receipts));
            add("أرصدة الإغلاق", "إجمالي المدفوعات", F(payments));
            if (hasWindowsBookBalance) add("أرصدة الإغلاق", "الرصيد الدفتري الختامي", F(bookBalance));
            else if (close["expectedCashInDrawer"] != null) add("حساب أندرويد اليومي", "صافي النقد المتوقع لليوم (ليس رصيداً ختامياً)", F(MoneyMath.D(close, "expectedCashInDrawer")));
            if (close["actualCashBalance"] != null || close["actualCashCounted"] != null) add("أرصدة الإغلاق", "الجرد الفعلي", F(actualBalance));
            if (close["difference"] != null || close["differenceAmount"] != null || close["surplusAmount"] != null || close["deficitAmount"] != null || hasWindowsBookBalance)
                add("أرصدة الإغلاق", "فرق الجرد / التسوية", F(difference));
            // These Android V1.3.76 breakdowns are printed when they exist in migrated records.
            var androidFields = new[]
            {
                new[] { "cashSalesTotal", "المبيعات النقدية" }, new[] { "servicesDailyTotal", "خدمات اليوم" },
                new[] { "generalExpenses", "المصروفات العامة" }, new[] { "dailyExpenses", "المصروفات اليومية" },
                new[] { "cashPurchases", "المشتريات النقدية" }, new[] { "debts", "المديونيات" },
                new[] { "extraBalance", "الرصيد / الأرباح الإضافية" }, new[] { "cashReturnsTotal", "مرتجعات المبيعات النقدية" },
                new[] { "customerReceiptsTotal", "تسديدات العملاء" }, new[] { "customerPaymentsIn", "دفعات العملاء من الصندوق" },
                new[] { "supplierPaymentsTotal", "دفعات الموردين" }, new[] { "dailyExpensesTotal", "إجمالي المصروفات اليومية" },
                new[] { "operationalExpensesTotal", "المصروفات التشغيلية" }, new[] { "creditSalesTotal", "المبيعات الآجلة غير النقدية" },
                new[] { "creditTelecomTotal", "اتصالات آجلة غير نقدية" }, new[] { "customPositiveTotal", "الحقول المخصصة الإضافية" },
                new[] { "customNegativeTotal", "الحقول المخصصة الخصمية" }, new[] { "totalAdditions", "إجمالي الإضافات" },
                new[] { "totalDeductions", "إجمالي الخصومات" }, new[] { "netAmount", "صافي الإغلاق" },
                new[] { "transferAmount", "مبلغ التحويل" }, new[] { "settlementDelta", "فرق التسوية المرحّل" }
            };
            foreach (var item in androidFields)
                if (close[item[0]] != null) add("تفاصيل العمليات", item[1], F(MoneyMath.D(close, item[0])));
            if (close["actualCashCounted"] != null && close["actualCashBalance"] == null)
                add("أرصدة الإغلاق", "الجرد الفعلي (حقل أندرويد)", F(MoneyMath.D(close, "actualCashCounted")));
            add("التسوية والتحويل", "حساب التحويل / الوجهة", First(close, "transferToAccountId", "transferTargetName"));
            add("التسوية والتحويل", "معرّف قيد التسوية", First(close, "settlementTxId"));
            add("التسوية والتحويل", "معرّف قيد التحويل", First(close, "transferTxId"));
            add("حالة المحضر", "الأرشفة", MoneyMath.B(close, "isArchived") ? "مؤرشف" : "نشط");
            add("حالة المحضر", "السنة المالية", First(close, "closedFiscalYear", "annualClosingId"));
            add("ملاحظات", "ملاحظات الإغلاق", First(close, "notes"));
            return result;
        }

        private void ExportDailyClosingPdf(CloudRow row)
        {
            if (!_session.Can("export_share_pdf")) { MessageBox.Show("لا تملك صلاحية تصدير محضر الإغلاق اليومي إلى PDF.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (row == null) return;
            JObject close;
            try { close = JObject.Parse(row.RawJson ?? "{}"); }
            catch { MessageBox.Show("تعذر قراءة محضر الإغلاق."); return; }
            var store = ReadStore() ?? new JObject();
            var headers = new List<string> { "المجموعة", "البند", "القيمة" };
            var rows = BuildDailyClosingReportRows(close);
            var title = "محضر الإغلاق اليومي";
            var subtitle = "التاريخ: " + row.Date + " • الصندوق: " + row.Name + " • المرجع: " + row.Reference;
            var summary = ((close["bookBalance"] != null || close["systemCashBalance"] != null) ? "الرصيد الدفتري الختامي: " : "صافي النقد المتوقع لليوم: ") + row.Total + " • الجرد الفعلي: " + row.ActualBalance + " • فرق الجرد / التسوية: " + row.Difference;
            PdfDocumentPreviewWindow.ShowPreview(this, title, subtitle, summary, headers, rows, "إغلاق_يومي_" + SafePdfFileName(First(close, "date", row.Date)) + ".pdf", path =>
            {
                PdfExportService.ExportGridReport(path, First(store, "name", "storeName"), First(store, "address"), First(store, "phone"), title, subtitle, summary, _session.Name, headers, rows, store);
                VerifyPdfFile(path);
            }, store);
        }

        private List<IList<string>> BuildAnnualClosingReportRows(JObject record)
        {
            var rows = new List<IList<string>>();
            Action<string, string, double> add = (section, label, value) => rows.Add(new List<string> { section, label, F(value) });
            var year = First(record, "year");
            rows.Add(new List<string> { "بيانات الإغلاق", "السنة المالية", year });
            rows.Add(new List<string> { "بيانات الإغلاق", "الفترة", First(record, "dateFrom") + " إلى " + First(record, "dateTo") });
            rows.Add(new List<string> { "بيانات الإغلاق", "نفذ بواسطة", First(record, "closedBy", "archivedBy") });
            rows.Add(new List<string> { "بيانات الإغلاق", "تاريخ الاعتماد", FormatTimestampOrDate(First(record, "closedAt", "archivedAt")) });
            add("الإيرادات", "إجمالي المبيعات", MoneyMath.D(record, "grossSales"));
            add("الإيرادات", "مرتجعات المبيعات", MoneyMath.D(record, "salesReturns"));
            add("الإيرادات", "خصومات المبيعات", MoneyMath.D(record, "salesDiscounts"));
            add("الإيرادات", "صافي المبيعات", MoneyMath.D(record, "netSales"));
            add("الإيرادات", "تكلفة البضاعة المباعة", MoneyMath.D(record, "cogs"));
            add("الإيرادات", "ربح المبيعات", MoneyMath.D(record, "salesProfit"));
            add("الإيرادات", "أرباح البرمجة والطباعة", MoneyMath.D(record, "programmingProfit"));
            add("الإيرادات", "إيرادات الأرصدة الإضافية", MoneyMath.D(record, "additionalBalanceProfit"));
            add("الإيرادات", "إجمالي الإيرادات", MoneyMath.D(record, "totalRevenue"));
            add("المصروفات والخسائر", "المصروفات التشغيلية", MoneyMath.D(record, "operatingExpenses"));
            add("المصروفات والخسائر", "المصروفات اليومية", MoneyMath.D(record, "dailyExpenses"));
            add("المصروفات والخسائر", "تسويات المخزون", MoneyMath.D(record, "inventoryAdjustments"));
            add("المصروفات والخسائر", "إجمالي المصروفات", MoneyMath.D(record, "totalExpenses"));
            add("النتيجة", "صافي الربح / الخسارة", MoneyMath.D(record, "netProfitOrLoss"));
            add("المركز المالي", "قيمة المخزون", MoneyMath.D(record, "inventoryValue"));
            add("المركز المالي", "ذمم العملاء", MoneyMath.D(record, "customerReceivables"));
            add("المركز المالي", "مستحقات الموردين", MoneyMath.D(record, "supplierPayables"));
            add("المركز المالي", "دفعات الموردين المقدمة", MoneyMath.D(record, "supplierAdvances"));
            add("المركز المالي", "الصناديق النقدية", MoneyMath.D(record, "cashboxBalance"));
            add("المركز المالي", "الأرصدة البنكية", MoneyMath.D(record, "bankBalance"));
            add("المركز المالي", "المحافظ الإلكترونية", MoneyMath.D(record, "walletBalance"));
            add("المركز المالي", "إجمالي السيولة", MoneyMath.D(record, "totalLiquidity"));
            var netCapital = record["netCapital"] != null
                ? MoneyMath.D(record, "netCapital")
                : MoneyMath.D(record, "totalLiquidity") + MoneyMath.D(record, "inventoryValue") + MoneyMath.D(record, "customerReceivables") + MoneyMath.D(record, "supplierAdvances") - MoneyMath.D(record, "supplierPayables");
            add("المركز المالي", "صافي رأس المال للسنة الجديدة", netCapital);
            var carry = record["carryForwardRows"] as JArray ?? new JArray();
            foreach (var item in carry.OfType<JObject>())
                rows.Add(new List<string> { "ترحيل الأرصدة", First(item, "category"), First(item, "accountName") + " | افتتاحي: " + F(MoneyMath.D(item, "openingBalance")) + " | حركة: " + F(MoneyMath.D(item, "netMovement")) + " | ختامي: " + F(MoneyMath.D(item, "closingBalance")) });
            rows.Add(new List<string> { "الأرشيف", "فواتير المبيعات والمرتجعات", First(record, "archivedSalesCount") });
            rows.Add(new List<string> { "الأرشيف", "فواتير المشتريات والمرتجعات", First(record, "archivedPurchasesCount") });
            rows.Add(new List<string> { "الأرشيف", "الفواتير الآجلة", First(record, "archivedCreditCount") });
            rows.Add(new List<string> { "الأرشيف", "سجلات المصروفات", First(record, "archivedExpensesCount") });
            rows.Add(new List<string> { "إحصاءات", "عدد الفواتير الداخلة في الإغلاق", First(record, "invoiceCount") });
            rows.Add(new List<string> { "إحصاءات", "عدد القيود الداخلة في الإغلاق", First(record, "transactionCount") });
            return rows;
        }

        private void ExportAnnualClosingPdf(CloudRow row)
        {
            if (!_session.Can("export_share_pdf")) { MessageBox.Show("لا تملك صلاحية تصدير التقرير السنوي إلى PDF.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (row == null) return;
            JObject record;
            try { record = JObject.Parse(row.RawJson ?? "{}"); }
            catch { MessageBox.Show("تعذر قراءة سجل الإغلاق السنوي."); return; }
            var year = First(record, "year");
            var reportNetCapital = record["netCapital"] != null ? MoneyMath.D(record, "netCapital") : MoneyMath.D(record, "totalLiquidity") + MoneyMath.D(record, "inventoryValue") + MoneyMath.D(record, "customerReceivables") + MoneyMath.D(record, "supplierAdvances") - MoneyMath.D(record, "supplierPayables");
            var store = ReadStore() ?? new JObject();
            var headers = new List<string> { "القسم", "البند", "القيمة / التفاصيل" };
            var rows = BuildAnnualClosingReportRows(record);
            var title = "التقرير السنوي الختامي";
            var subtitle = "السنة المالية " + year + " • " + First(record, "dateFrom") + " إلى " + First(record, "dateTo");
            var summary = "صافي النتيجة: " + F(MoneyMath.D(record, "netProfitOrLoss")) + " • إجمالي السيولة: " + F(MoneyMath.D(record, "totalLiquidity")) + " • قيمة المخزون: " + F(MoneyMath.D(record, "inventoryValue")) + " • صافي رأس المال: " + F(reportNetCapital);
            PdfDocumentPreviewWindow.ShowPreview(this, title, subtitle, summary, headers, rows, "الإغلاق_السنوي_" + SafePdfFileName(year) + ".pdf", path =>
            {
                PdfExportService.ExportGridReport(path, First(store, "name", "storeName"), First(store, "address"), First(store, "phone"), title, subtitle, summary, _session.Name, headers, rows, store);
                VerifyPdfFile(path);
            }, store);
        }

        private void OpenSelectedAnnualClosingDetails()
        {
            var row = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
            if (row == null) return;
            JObject record;
            try { record = JObject.Parse(row.RawJson ?? "{}"); }
            catch { MessageBox.Show("تعذر قراءة سجل الإغلاق السنوي."); return; }
            ShowClosingDetailsWindow("تفاصيل الإغلاق السنوي", "السنة المالية " + First(record, "year") + " • " + First(record, "dateFrom") + " إلى " + First(record, "dateTo"),
                BuildAnnualClosingReportRows(record), () => ExportAnnualClosingPdf(row));
        }

        private sealed class ClosingDetailRow
        {
            public string Section { get; set; }
            public string Field { get; set; }
            public string Value { get; set; }
        }

        private void ShowClosingDetailsWindow(string title, string subtitle, IList<IList<string>> rows, Action exportPdf)
        {
            var window = new Window { Title = title, Width = 980, Height = 740, MinWidth = 720, MinHeight = 520,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this, FlowDirection = FlowDirection.RightToLeft,
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI"), Background = new SolidColorBrush(Color.FromRgb(244, 247, 251)) };
            var root = new DockPanel { Margin = new Thickness(16), LastChildFill = true };
            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            header.Children.Add(new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)) });
            header.Children.Add(new TextBlock { Text = subtitle ?? String.Empty, FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)), Margin = new Thickness(0, 4, 0, 0) });
            DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
            var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) };
            var export = new Button { Content = "📄 تصدير PDF", Padding = new Thickness(18, 10, 18, 10), Background = new SolidColorBrush(Color.FromRgb(30, 64, 175)), Foreground = Brushes.White, Margin = new Thickness(3), IsEnabled = _session.Can("export_share_pdf"), ToolTip = "يتطلب صلاحية export_share_pdf" };
            export.Click += (sender, args) => exportPdf();
            var close = new Button { Content = "إغلاق", Padding = new Thickness(18, 10, 18, 10), Margin = new Thickness(3), IsCancel = true };
            close.Click += (sender, args) => window.Close();
            footer.Children.Add(export); footer.Children.Add(close);
            DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
            var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserSortColumns = true,
                HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.All,
                RowHeight = 38, AlternatingRowBackground = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                ItemsSource = (rows ?? new List<IList<string>>()).Select(r => new ClosingDetailRow
                { Section = r.Count > 0 ? r[0] : String.Empty, Field = r.Count > 1 ? r[1] : String.Empty, Value = r.Count > 2 ? r[2] : String.Empty }).ToList() };
            grid.Columns.Add(new DataGridTextColumn { Header = "القسم", Binding = new System.Windows.Data.Binding("Section"), Width = new DataGridLength(1.0, DataGridLengthUnitType.Star) });
            grid.Columns.Add(new DataGridTextColumn { Header = "البند / الحساب", Binding = new System.Windows.Data.Binding("Field"), Width = new DataGridLength(2.0, DataGridLengthUnitType.Star) });
            grid.Columns.Add(new DataGridTextColumn { Header = "القيمة / التفاصيل", Binding = new System.Windows.Data.Binding("Value"), Width = new DataGridLength(2.0, DataGridLengthUnitType.Star) });
            root.Children.Add(grid);
            window.Content = root;
            window.ShowDialog();
        }

        // يُنشئ طلب خدمة من جهاز تم فحصه في شاشة برمجة الجوال، ويترك الحفظ النهائي للمستخدم.
        private async Task CreateServiceOrderAsync(AndroidDeviceInfo device, string title, string notes)
        {
            if (!HasPermission("manage_service_orders")) { MessageBox.Show("لا تملك صلاحية إدارة طلبات البرمجة والصيانة."); return; }
            var editor = new ServiceOrderEditorWindow() { Owner = this };
            editor.ApplyServiceRequest(title, notes);
            if (device != null) editor.ApplyDetectedDevice(device);
            if (editor.ShowDialog() == true)
            {
                try { _workspace.SaveServiceOrder(editor.Order, _session.Name); LoadRows(); await TrySyncAsync(false); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ طلب الخدمة", ex, "تعذر حفظ طلب الخدمة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            }
        }

        private void Edit_Click(object sender, RoutedEventArgs e) { EditSelected(); }
        private void DataGrid_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            var reportView = PageHost == null ? null : PageHost.Content as ReportsView;
            if (reportView != null)
            {
                OpenReportRow(reportView);
                return;
            }
            if (_section == "dailyTransactions") { OpenUnifiedTransactionDetails(); return; }
            if (_section == "dailyClosings") { OpenSelectedDailyClosingDetails(); return; }
            if (_section == "annualClosings") { OpenSelectedAnnualClosingDetails(); return; }
            if (_section == "accounts")
            {
                var activeGrid = sender as DataGrid;
                var selectedAccountRow = activeGrid == null ? null : activeGrid.SelectedItem as CloudRow;
                OpenAccountRow(selectedAccountRow);
                return;
            }
            EditSelected();
        }

        private void OpenReportRow(ReportsView view)
        {
            if (view == null) return;
            var row = view.RecordsGrid.SelectedItem as CloudRow;
            if (row == null) return;
            var key = view.SelectedReportKey;
            if (key == "customers" || key == "suppliers" || key == "debt_aging" ||
                key == "cashboxes_banks_rep" || key == "cashflow_rep")
            {
                var account = _workspace.ReadCollection("accounts").FirstOrDefault(x => String.Equals((string)x["id"], row.Id, StringComparison.Ordinal));
                if (account != null) OpenAccountDetail(account);
                return;
            }
            if (key == "sales_rep" || key == "purchases_rep")
            {
                var invoiceId = String.IsNullOrWhiteSpace(row.InvoiceReference) ? row.Id : row.InvoiceReference;
                OpenInvoicePreviewFromLedger(invoiceId, this);
                return;
            }
            if (key == "warehouse_statement_rep" || key == "products_perf" || key == "sales_by_product_rep" ||
                key == "purchases_by_product_rep" || key == "low_stock")
            {
                var product = _workspace.ReadCollection("products").FirstOrDefault(x => String.Equals((string)x["id"], row.Id, StringComparison.Ordinal));
                if (product == null) { MessageBox.Show("الصنف غير موجود أو تم حذفه."); return; }
                try
                {
                    var movementWindow = new ProductMovementWindow(product, _workspace.ReadCollection("stockMovements"), _workspace.ReadCollection("warehouses"), ReadStore(), _session.Name, HasPermission("export_share_pdf")) { Owner = this };
                    movementWindow.ShowDialog();
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح حركة الصنف", ex, "تعذر فتح حركة الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (key == "daily_journal_rep" || key == "daily_summary_rep")
            {
                JObject transaction = null;
                try { if (!String.IsNullOrWhiteSpace(row.RawJson)) transaction = JObject.Parse(row.RawJson); } catch { }
                var invoiceId = transaction == null ? row.InvoiceReference : (string)transaction["invoiceId"];
                if (String.IsNullOrWhiteSpace(invoiceId) && transaction != null && !String.IsNullOrWhiteSpace((string)transaction["txId"]))
                {
                    var linkedTxId = (string)transaction["txId"];
                    var linkedTx = _workspace.ReadCollection("transactions").FirstOrDefault(x => String.Equals((string)x["id"], linkedTxId, StringComparison.Ordinal));
                    invoiceId = linkedTx == null ? null : (string)linkedTx["invoiceId"];
                }
                if (!String.IsNullOrWhiteSpace(invoiceId)) OpenInvoicePreviewFromLedger(invoiceId, this);
                else MessageBox.Show("القيد: " + row.Reference + Environment.NewLine + "التاريخ: " + row.Date + Environment.NewLine + "البيان: " + row.Name + Environment.NewLine + "المبلغ: " + row.Total,
                    "تفاصيل القيد", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        /// <summary>
        /// تعديل حركة مؤهلة (قيد يدوي أو سند طرف) من محررها الأصلي — يُستخدم من شاشتي المعاملات اليومية والقيود.
        /// الفواتير وإغلاقات اليوميات تبقى محمية وتُعدّل من مستندها.
        /// </summary>
        private async void EditTransactionRecord(JObject transaction)
        {
            if (transaction == null) return;
            if (!CanEditTransaction(transaction))
            {
                MessageBox.Show("هذه الحركة للعرض فقط أو لا تملك صلاحية تعديلها. الفواتير وإغلاقات اليومية تُعدّل من مستندها الأصلي.", "حماية الحركة", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            try
            {
                var txType = (string)transaction["type"] ?? String.Empty;
                if (txType == "manual_journal")
                {
                    var editor = new ManualJournalWindow(_workspace, _session, transaction) { Owner = this };
                    if (editor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                }
                else
                {
                    var partyId = (string)transaction["partyId"] ?? (string)transaction["fromAccountId"] ?? String.Empty;
                    var party = _workspace.ReadCollection("accounts").FirstOrDefault(a => String.Equals((string)a["id"], partyId, StringComparison.Ordinal) && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"));
                    if (party == null) throw new InvalidOperationException("الحساب المرتبط بالسند غير موجود أو غير نشط؛ لا يمكن تعديل السند بأمان.");
                    var editor = new PartyVoucherWindow(_workspace, party, _session.Name, _session.Uid, transaction) { Owner = this };
                    if (editor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر تعديل المعاملة", ex, "تعذر تعديل المعاملة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void EditSelected()
        {
            var productsPage = PageHost.Content as ProductsView;
            var selected = productsPage != null ? productsPage.SelectedProduct : (dataGrid == null ? null : dataGrid.SelectedItem as CloudRow);
            if (selected == null) return;
            if (_collection == "accounts")
            {
                JObject account;
                try { account = JObject.Parse(selected.RawJson ?? "{}"); }
                catch { MessageBox.Show("تعذر قراءة بيانات الحساب المحدد."); return; }
                if (!CanManageAccountRecord((string)account["category"])) { MessageBox.Show("لا تملك صلاحية تعديل هذا الحساب."); return; }
                try
                {
                    var accountEditor = new AccountEditorWindow(_workspace, account) { Owner = this };
                    if (accountEditor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر تعديل الحساب", ex, "تعذر تعديل الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            // المعاملات: الفاتورة المرتبطة تُفتح في مستندها الأصلي بنقرة واحدة على «عرض/تعديل».
            if (_collection == "transactions" && (_section == "transactions" || _section == "dailyTransactions"))
            {
                JObject transaction;
                try { transaction = JObject.Parse(selected.RawJson ?? "{}"); }
                catch { MessageBox.Show("تعذر قراءة الحركة المحددة."); return; }
                var linkedInvoiceId = (string)transaction["invoiceId"] ?? String.Empty;
                if (linkedInvoiceId.Length > 0)
                {
                    OpenInvoicePreviewFromLedger(linkedInvoiceId, this);
                    return;
                }
                if (CanEditTransaction(transaction))
                {
                    EditTransactionRecord(transaction);
                    return;
                }
                if (_section == "dailyTransactions") { OpenUnifiedTransactionDetails(); return; }
                MessageBox.Show("هذه الحركة للعرض فقط أو لا تملك صلاحية تعديلها. الفواتير وإغلاقات اليومية تُعدّل من مستندها الأصلي.", "حماية الحركة", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (_collection == "invoices" && _section == "returns")
            {
                await ProcessReturnForSelectedInvoiceAsync();
                return;
            }
            if (_collection == "invoices")
            {
                var kind = _section == "purchases" ? "purchase" : "sale";
                JObject selectedInvoiceForEdit;
                try { selectedInvoiceForEdit = JObject.Parse(selected.RawJson ?? "{}"); }
                catch { MessageBox.Show("تعذر قراءة الفاتورة المحددة."); return; }
                if (!CanEditInvoiceRecord(selectedInvoiceForEdit)) { MessageBox.Show("لا تملك صلاحية تعديل هذه الفاتورة، أو أن نوعها غير قابل للتعديل من هذه الشاشة."); return; }
                try
                {
                    var editor = new InvoiceEditorWindow(_workspace, kind, selectedInvoiceForEdit, _session.Name, false, null, HasPermission("export_share_pdf")) { Owner = this };
                    if (editor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("خطأ في العملية", ex, "تعذّر إكمال هذه الخطوة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (_collection == "serviceOrders" && HasPermission("manage_service_orders"))
            {
                try
                {
                    var editor = new ServiceOrderEditorWindow(JObject.Parse(selected.RawJson)) { Owner = this };
                    if (editor.ShowDialog() == true) { _workspace.SaveServiceOrder(editor.Order, _session.Name); LoadRows(); await TrySyncAsync(false); }
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر تعديل طلب الخدمة", ex, "تعذر تعديل طلب الخدمة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (_collection == "printingCopyRecordsV31" && HasPermission("manage_service_orders"))
            {
                try
                {
                    var editor = new PrintingRecordEditorWindow(JObject.Parse(selected.RawJson)) { Owner = this };
                    if (editor.ShowDialog() == true) { _workspace.SavePrintingCopyRecord(editor.Record, _session.Name); LoadRows(); await TrySyncAsync(false); }
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر تعديل عملية الطباعة", ex, "تعذر تعديل عملية الطباعة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (_collection == "dailyJournalEntries" && HasPermission("manage_daily_journal"))
            {
                var journalEditor = new DailyJournalEditorWindow(_workspace, JObject.Parse(selected.RawJson)) { Owner = this };
                if (journalEditor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                return;
            }
            if (_collection == "transactions" && (_section == "transactions" || _section == "dailyTransactions"))
            {
                JObject transaction;
                try { transaction = JObject.Parse(selected.RawJson ?? "{}"); }
                catch { MessageBox.Show("تعذر قراءة الحركة المحددة."); return; }
                EditTransactionRecord(transaction);
                return;
            }
            if (_collection == "quotations" && (HasPermission("create_sales") || HasPermission("edit_delete_sales")))
            {
                if (String.Equals(JObject.Parse(selected.RawJson)["status"]?.ToString(), "converted", StringComparison.OrdinalIgnoreCase))
                { MessageBox.Show("عرض السعر محوّل بالفعل إلى فاتورة ولا يمكن تعديل بنوده بعد التحويل.", "عرض سعر محوّل", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                var quoteEditor = new QuotationEditorWindow(_workspace, JObject.Parse(selected.RawJson), _session.Name, HasPermission("export_share_pdf")) { Owner = this };
                if (quoteEditor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                return;
            }
            if (_collection == "products" && _section == "products" && HasPermission("manage_products"))
            {
                if (_productsArchivedMode) { MessageBox.Show("الصنف المؤرشف لا يُعدّل من القائمة النشطة. استخدم الاستعادة أولاً."); return; }
                try
                {
                    var original = JObject.Parse(selected.RawJson ?? "{}");
                    if (MoneyMath.B(original, "isComposite"))
                    {
                        OpenCompositeProductEditor(original);
                        return;
                    }
                    var editor = new ProductEditorWindow(ReadStore(), _workspace.ReadCollection("warehouses"), _workspace.ReadCollection("products"), original, HasPermission("view_product_cost")) { Owner = this };
                    if (editor.ShowDialog() == true)
                    {
                        _workspace.SaveProduct(editor.Product, editor.SelectedWarehouseId, editor.RequestedQuantity,
                            HasPermission("manage_accounts"), HasPermission("stock_adjustment"), editor.PostOpeningStockJournal, _session.Name);
                        LoadRows();
                        await TrySyncAsync(false);
                    }
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر تعديل الصنف", ex, "تعذر تعديل الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (_collection == "accounts")
            {
                try { OpenAccountDetail(JObject.Parse(selected.RawJson)); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح كشف الحساب", ex, "تعذر فتح كشف الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            var viewOnly = new JsonEditorWindow("عرض السجل (قراءة فقط)", selected.RawJson, true) { Owner = this }; viewOnly.ShowDialog();
        }
        private static bool InvoiceHasReturns(JObject invoice)
        {
            var returned = invoice == null ? null : invoice["returnedQuantities"] as JObject;
            return returned != null && returned.Properties().Any(p => MoneyMath.Safe(p.Value) > 0.000001d);
        }

        private bool CanEditInvoiceRecord(JObject invoice)
        {
            if (invoice == null || MoneyMath.B(invoice, "isDeleted") || MoneyMath.B(invoice, "isArchived")) return false;
            var kind = NormalizeInvoiceKind(invoice);
            if (_section == "returns") return HasPermission("manage_returns") && (kind == "sale" || kind == "purchase") && !String.Equals((string)invoice["status"], "returned", StringComparison.OrdinalIgnoreCase);
            if (MoneyMath.B(invoice, "isProgrammingAndPrintingDailyInvoiceV31") || InvoiceHasReturns(invoice)) return false;
            if (kind == "purchase") return HasPermission("edit_delete_purchases");
            if (kind == "sale_return") return HasPermission("manage_returns");
            if (kind == "sale" && MoneyMath.B(invoice, "isWholesaleSaleV31")) return HasPermission("manage_wholesale_sales");
            if (kind == "sale") return HasPermission("edit_delete_sales");
            return false;
        }

        private bool CanDeleteInvoiceRecord(JObject invoice)
        {
            if (invoice == null || MoneyMath.B(invoice, "isDeleted") || MoneyMath.B(invoice, "isArchived") || _section == "returns" ||
                MoneyMath.B(invoice, "isProgrammingAndPrintingDailyInvoiceV31") || InvoiceHasReturns(invoice)) return false;
            var kind = NormalizeInvoiceKind(invoice);
            if (kind == "purchase") return HasPermission("edit_delete_purchases");
            if (kind == "sale_return") return HasPermission("manage_returns");
            if (kind == "sale" && MoneyMath.B(invoice, "isWholesaleSaleV31")) return HasPermission("manage_wholesale_sales");
            if (kind == "sale") return HasPermission("edit_delete_sales");
            return false;
        }

        private void OpenProductCategoryManager()
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية إدارة فئات المنتجات."); return; }
            try
            {
                var editor = new ProductCategoryManagerWindow(_workspace) { Owner = this };
                editor.ShowDialog();
                LoadRows();
                var view = PageHost.Content as ProductsView;
                if (view != null)
                {
                    var store = ReadStore();
                    var deleted = new HashSet<string>((store["deletedProductCategoriesV37"] as JArray ?? new JArray()).Select(x => x.ToString()), StringComparer.OrdinalIgnoreCase);
                    var categories = (store["productCategories"] as JArray ?? new JArray("عام")).Select(x => x.ToString()).Where(x => !deleted.Contains(x));
                    var warehouses = _workspace.ReadCollection("warehouses").Where(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived"))
                        .Select(w => new KeyValuePair<string, string>((string)w["id"] ?? "", (string)w["name"] ?? (string)w["id"] ?? ""));
                    view.SetFilterOptions(categories, warehouses);
                }
                SafeFireAndForget(TrySyncAsync(false), "مزامنة فئات المنتجات");
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("إدارة فئات المنتجات", ex, "تعذّرت العملية: إدارة فئات المنتجات. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void OpenWarehouseManager()
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية إدارة المخازن."); return; }
            try
            {
                var manager = new WarehouseManagerWindow(_workspace, _session.IsOwner && !_session.IsSubUser, _session.Name) { Owner = this };
                manager.ShowDialog();
                LoadRows();
                var view = PageHost.Content as ProductsView;
                if (view != null)
                {
                    var warehouses = _workspace.ReadCollection("warehouses").Where(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived"))
                        .Select(w => new KeyValuePair<string, string>((string)w["id"] ?? "", (string)w["name"] ?? (string)w["id"] ?? ""));
                    var store = ReadStore();
                    var deleted = new HashSet<string>((store["deletedProductCategoriesV37"] as JArray ?? new JArray()).Select(x => x.ToString()), StringComparer.OrdinalIgnoreCase);
                    var categories = (store["productCategories"] as JArray ?? new JArray("عام")).Select(x => x.ToString()).Where(x => !deleted.Contains(x));
                    view.SetFilterOptions(categories, warehouses);
                }
                SafeFireAndForget(TrySyncAsync(false), "مزامنة المخازن");
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("إدارة المخازن", ex, "تعذّرت العملية: إدارة المخازن. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void OpenWarehouseTransfer()
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية التحويل المخزني."); return; }
            try
            {
                var transfer = new WarehouseTransferWindow(_workspace, _session.Name) { Owner = this };
                if (transfer.ShowDialog() == true) { LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة التحويل المخزني"); }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("التحويل المخزني", ex, "تعذّرت العملية: التحويل المخزني. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void OpenCompositeProductEditor(JObject existing)
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية إدارة المنتجات."); return; }
            try
            {
                var editor = new CompositeProductEditorWindow(_workspace, _workspace.ReadCollection("products"), existing, HasPermission("view_product_cost")) { Owner = this };
                if (editor.ShowDialog() == true) { LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة الصنف المركب"); }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("الأصناف المركبة", ex, "تعذّرت العملية: الأصناف المركبة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void HandleProductBarcodeScan(string code)
        {
            var clean = (code ?? String.Empty).Trim();
            if (clean.Length == 0) return;
            try
            {
                var matches = _workspace.ReadCollection("products")
                    .Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived"))
                    .Where(p => String.Equals(((string)p["barcode"] ?? String.Empty).Trim(), clean, StringComparison.OrdinalIgnoreCase) ||
                                String.Equals(((string)p["code"] ?? String.Empty).Trim(), clean, StringComparison.OrdinalIgnoreCase)).ToList();
                var view = PageHost.Content as ProductsView;
                if (matches.Count > 1)
                {
                    MessageBox.Show("يوجد أكثر من صنف يحمل هذا الكود في البيانات القديمة. راجع التكرار قبل إجراء أي عملية بيع.", "باركود مكرر", MessageBoxButton.OK, MessageBoxImage.Warning);
                    if (view != null) view.SetSearchText(clean);
                    return;
                }
                if (matches.Count == 1)
                {
                    if (view != null) view.SetSearchText(clean);
                    var matchId = (string)matches[0]["id"];
                    var row = _rows.FirstOrDefault(r => String.Equals(r.Id, matchId, StringComparison.Ordinal));
                    if (row != null && view != null) { view.RecordsGrid.SelectedItem = row; view.RecordsGrid.ScrollIntoView(row); view.RecordsGrid.Focus(); }
                    return;
                }
                if (!HasPermission("manage_products"))
                {
                    MessageBox.Show("لم يتم العثور على صنف بهذا الباركود، ولا تملك صلاحية إنشاء صنف جديد.", "باركود غير مسجل", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                var editor = new ProductEditorWindow(ReadStore(), String.Empty, 0d, _workspace.ReadCollection("warehouses"), _workspace.ReadCollection("products"), clean, HasPermission("view_product_cost")) { Owner = this };
                if (editor.ShowDialog() == true)
                {
                    _workspace.SaveProduct(editor.Product, editor.SelectedWarehouseId, editor.RequestedQuantity, HasPermission("manage_accounts"), HasPermission("stock_adjustment"), editor.PostOpeningStockJournal, _session.Name);
                    LoadRows();
                    if (view != null) view.SetSearchText(clean);
                    await TrySyncAsync(false);
                }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("قارئ الباركود", ex, "تعذّرت العملية: قارئ الباركود. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void ArchiveSelectedProduct()
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية أرشفة المنتجات."); return; }
            var productsPage = PageHost.Content as ProductsView;
            var row = productsPage != null ? productsPage.SelectedProduct : (dataGrid == null ? null : dataGrid.SelectedItem as CloudRow);
            if (row == null) { MessageBox.Show("حدد صنفاً أولاً."); return; }
            if (MessageBox.Show("سيتم إخفاء الصنف من القائمة النشطة مع الاحتفاظ بالفواتير والحركات والمخزون وسجل الصنف. يمكنك استعادته لاحقاً. هل تريد الأرشفة؟", "أرشفة صنف", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try
            {
                _workspace.ArchiveProduct(row.Id);
                LoadRows();
                MessageBox.Show("تمت أرشفة الصنف بنجاح. بقيت بياناته التاريخية ومخزونه محفوظة.", "تمت الأرشفة", MessageBoxButton.OK, MessageBoxImage.Information);
                SafeFireAndForget(TrySyncAsync(false), "مزامنة أرشفة الصنف");
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر أرشفة الصنف", ex, "تعذر أرشفة الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void DeleteSelectedProduct()
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية حذف المنتجات."); return; }
            var productsPage = PageHost.Content as ProductsView;
            var row = productsPage != null ? productsPage.SelectedProduct : (dataGrid == null ? null : dataGrid.SelectedItem as CloudRow);
            if (row == null) { MessageBox.Show("حدد صنفاً أولاً."); return; }
            if (MessageBox.Show("سيُحذف الصنف منطقياً فقط إذا كان رصيده صفراً ولا يرتبط بفواتير أو حركات أو صنف مركب. أما الصنف المستخدم فيجب أرشفته. هل تريد محاولة الحذف؟", "حذف صنف", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try
            {
                _workspace.DeleteUnusedProduct(row.Id);
                LoadRows();
                MessageBox.Show("تم حذف الصنف منطقياً بنجاح، وسيُرفع الحذف إلى بقية الأجهزة.", "تم الحذف", MessageBoxButton.OK, MessageBoxImage.Information);
                SafeFireAndForget(TrySyncAsync(false), "مزامنة حذف الصنف");
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف الصنف", ex, "تعذر حذف الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void RestoreSelectedProduct()
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية استعادة المنتجات."); return; }
            var productsPage = PageHost.Content as ProductsView;
            var row = productsPage != null ? productsPage.SelectedProduct : (dataGrid == null ? null : dataGrid.SelectedItem as CloudRow);
            if (row == null) { MessageBox.Show("حدد صنفاً مؤرشفاً أولاً."); return; }
            try
            {
                _workspace.RestoreProduct(row.Id);
                LoadRows();
                SafeFireAndForget(TrySyncAsync(false), "مزامنة استعادة الصنف");
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر استعادة الصنف", ex, "تعذر استعادة الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void DataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var sourceGrid = sender as DataGrid;
            var selected = sourceGrid == null ? null : sourceGrid.SelectedItem as CloudRow;
            JObject node = null;
            if (selected != null)
            {
                try { node = JObject.Parse(selected.RawJson ?? "{}"); }
                catch { node = null; }
            }
            var hasNode = selected != null && node != null;
            bool invoiceEdit = _collection == "invoices" && CanEditInvoiceRecord(node);
            // في شاشة المعاملات اليومية: «عرض/تعديل» يفتح الفاتورة المرتبطة (OpenInvoicePreviewFromLedger)،
            // أو يعدّل الحركة اليدوية المؤهلة فقط. الفواتير تُعدّل من مستندها الأصلي.
            var linkedTxInvoiceId = _collection == "transactions" && (_section == "transactions" || _section == "dailyTransactions") && node != null
                ? ((string)node["invoiceId"] ?? String.Empty) : String.Empty;
            if (linkedTxInvoiceId.Length > 0) btnEdit.IsEnabled = true;
            bool otherEdit = (_collection == "products" && _section != "stockAdjustment" && HasPermission("manage_products")) ||
                (_collection == "quotations" && (HasPermission("create_sales") || HasPermission("edit_delete_sales"))) ||
                (_collection == "dailyJournalEntries" && HasPermission("manage_daily_journal")) ||
                (_collection == "transactions" && (_section == "transactions" || _section == "dailyTransactions") && CanEditTransaction(node)) ||
                (_collection == "serviceOrders" && HasPermission("manage_service_orders")) ||
                (_collection == "printingCopyRecordsV31" && HasPermission("manage_service_orders")) ||
                (_collection == "accounts" && HasPermission("manage_accounts"));
            btnEdit.IsEnabled = (hasNode && (invoiceEdit || otherEdit) && !(_collection == "quotations" && String.Equals((string)node["status"], "converted", StringComparison.OrdinalIgnoreCase)))
                || linkedTxInvoiceId.Length > 0;
            btnConvertQuotation.IsEnabled = _collection == "quotations" && hasNode && HasPermission("create_sales") && !MoneyMath.B(node, "isDeleted") && !String.Equals((string)node["status"], "converted", StringComparison.OrdinalIgnoreCase);
            btnVoucher.IsEnabled = _collection == "accounts" && hasNode && CanAddAccountTransaction((string)node["category"]);
            var journalPaid = node != null && (MoneyMath.B(node, "isPaid") || String.Equals(node["status"]?.ToString(), "paid", StringComparison.OrdinalIgnoreCase));
            btnSettleJournal.IsEnabled = _collection == "dailyJournalEntries" && hasNode && HasPermission("manage_daily_journal") && !journalPaid;
            btnArchiveJournal.IsEnabled = _collection == "dailyJournalEntries" && hasNode && HasPermission("manage_daily_journal") && !MoneyMath.B(node, "isArchived");
            var selectedDeviceId = node == null ? "" : (node["deviceId"]?.ToString() ?? node["id"]?.ToString() ?? selected.Id);
            btnKickDevice.IsEnabled = _collection == "devices" && hasNode && _session.IsOwner && !_session.IsSubUser && _sessions != null &&
                !String.Equals(selectedDeviceId, _sessions.CurrentDeviceId, StringComparison.Ordinal);
            btnArchiveClosing.IsEnabled = _collection == "dailyClosings" && hasNode && HasPermission("manage_daily_closing") && !MoneyMath.B(node, "isArchived");
            btnDeleteClosing.IsEnabled = _collection == "dailyClosings" && hasNode && HasPermission("manage_daily_closing");
            btnDelete.IsEnabled = hasNode &&
                ((_collection == "products" && _section == "products" && HasPermission("manage_products") && !_productsArchivedMode) ||
                 (_collection == "dailyJournalEntries" && HasPermission("manage_daily_journal")) ||
                 (_collection == "transactions" && _section == "transactions" && CanEditTransaction(node)) ||
                 (_collection == "invoices" && CanDeleteInvoiceRecord(node)) ||
                 (_collection == "quotations" && (HasPermission("create_sales") || HasPermission("edit_delete_sales"))) ||
                 (_collection == "accounts" && CanManageAccountRecord((string)node["category"])) ||
                 (_collection == "serviceOrders" && HasPermission("manage_service_orders")) ||
                 (_collection == "printingCopyRecordsV31" && HasPermission("manage_service_orders")));
        }
        private async void OpenProductStockAdjustment(ProductsView productsPage)
        {
            if (!HasPermission("stock_adjustment")) { MessageBox.Show("لا تملك صلاحية الجرد والتسوية المخزنية."); return; }
            var selected = productsPage == null ? null : productsPage.SelectedProduct;
            if (selected == null) { MessageBox.Show("حدد صنفاً أولاً لإجراء التسوية."); return; }
            try
            {
                JObject product = JObject.Parse(selected.RawJson ?? "{}");
                if (MoneyMath.B(product, "isComposite")) { MessageBox.Show("لا يمكن جرد الصنف المركب مباشرة؛ جرد مكوناته الأساسية."); return; }
                var warehouseId = productsPage.SelectedWarehouseId;
                if (String.IsNullOrWhiteSpace(warehouseId) || warehouseId == "ALL")
                    warehouseId = (string)ReadStore()["defaultWarehouseId"] ?? "WH-MAIN";
                var editor = new StockAdjustmentWindow(_workspace, HasPermission("manage_accounts") || HasPermission("manage_cashboxes"), _session.Name, selected.Id, warehouseId, HasPermission("view_product_cost")) { Owner = this };
                if (editor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح تسوية الصنف", ex, "تعذر فتح تسوية الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void StockAdjust_Click(object sender, RoutedEventArgs e)
        {
            if (!HasPermission("stock_adjustment")) { MessageBox.Show("لا تملك صلاحية الجرد والتسوية المخزنية."); return; }
            var editor = new StockAdjustmentWindow(_workspace, HasPermission("manage_accounts") || HasPermission("manage_cashboxes"), _session.Name, null, null, HasPermission("view_product_cost")) { Owner = this };
            if (editor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
        }
        private async void DailyClosing_Click(object sender, RoutedEventArgs e)
        {
            if (!HasPermission("manage_daily_closing")) { MessageBox.Show("لا تملك صلاحية إغلاق اليومية.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            try
            {
                var date = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var preview = _workspace.PreviewDailyCashClosing(date);
                if (MoneyMath.B(preview, "alreadyClosed")) throw new InvalidOperationException("تم إغلاق هذا اليوم مسبقاً.");
                var dialog = new DailyCashClosingWindow(preview) { Owner = this };
                if (dialog.ShowDialog() != true) return;
                if (MessageBox.Show("سيُحفظ محضر الإغلاق ويُرحّل فرق الجرد، إن وجد، إلى حساب تسوية الإغلاق اليومي 3105 وفق إعدادات المتجر. هل تعتمد الإغلاق؟", "تأكيد إغلاق اليومية", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                var record = _workspace.CloseDailyCashbox(date, dialog.ActualBalance, dialog.Notes, _session.Name);
                LoadRows();
                await TrySyncAsync(false);
                MessageBox.Show("تم حفظ محضر إغلاق " + date + " بنجاح. الفرق: " + MoneyMath.D(record, "difference").ToString("N2", CultureInfo.InvariantCulture), "تم إغلاق اليومية", MessageBoxButton.OK, MessageBoxImage.Information);
                Navigate("dashboard");
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر إغلاق اليومية", ex, "تعذر إغلاق اليومية. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void SettleJournal_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "dailyJournalEntries") return;
            if (!HasPermission("manage_daily_journal")) { MessageBox.Show("لا تملك صلاحية تسديد قيود اليومية."); return; }
            if (MessageBox.Show("سيتم وضع القيد كمُسدد دون إنشاء سند قبض أو تغيير الصندوق أو الأرصدة. هل تريد المتابعة؟", "تسديد تذكير اليومية", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try { _workspace.SettleDailyJournalEntry(row.Id); LoadRows(); await TrySyncAsync(false); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر التسديد", ex, "تعذر التسديد. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        private async void ArchiveJournal_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "dailyJournalEntries") return;
            if (!HasPermission("manage_daily_journal")) return;
            if (MessageBox.Show("سيُنقل القيد إلى الأرشيف دون حذف سجل التدقيق. هل تريد المتابعة؟", "أرشفة قيد اليومية", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try { _workspace.ArchiveDailyJournalEntry(row.Id); LoadRows(); await TrySyncAsync(false); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذرت الأرشفة", ex, "تعذرت الأرشفة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void ArchiveClosing_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "dailyClosings") return;
            if (!HasPermission("manage_daily_closing")) return;
            if (MessageBox.Show("سيُنقل الإقفال إلى الأرشيف مع أرشفة قيود التسوية والتحويل المرتبطة به. هل تريد المتابعة؟", "أرشفة الإقفال اليومي", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try { _workspace.ArchiveDailyClosing(row.Id); LoadRows(); await TrySyncAsync(false); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذرت أرشفة الإقفال", ex, "تعذرت أرشفة الإقفال. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        private async void DeleteClosing_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "dailyClosings") return;
            if (!RequireSensitiveActionPin("الحذف النهائي لمحضر الإغلاق")) return;
            if (!HasPermission("manage_daily_closing")) return;
            var close = JObject.Parse(row.RawJson); var allowOld = MoneyMath.B(ReadStore(), "allowDeleteDailyClosingAfter24Hours");
            if (!DailyClosingDeletionPolicy.CanHardDelete((string)close["date"], (string)close["time"], allowOld))
            { MessageBox.Show("انتهت مهلة 24 ساعة. لا يسمح المصدر بحذف الإقفال نهائياً إلا بتفعيل خيار السماح بحذف الإغلاقات القديمة من إعدادات المحل.", "حماية الإقفال اليومي", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (MessageBox.Show("سيتم حذف الإقفال وحذف قيدي التسوية والتحويل المرتبطين به، وتسجيل deleted_items وdeletedClosingIdsV37. هذا الإجراء لا يمكن التراجع عنه. هل تريد المتابعة؟", "حذف نهائي للإقفال", MessageBoxButton.YesNo, MessageBoxImage.Stop) != MessageBoxResult.Yes) return;
            try { _workspace.DeleteDailyClosing(row.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); LoadRows(); await TrySyncAsync(false); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف الإقفال", ex, "تعذر حذف الإقفال. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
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
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر طرد الجهاز", ex, "تعذر طرد الجهاز. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void RecordVoucher_Click(object sender, RoutedEventArgs e)
        {
            var selected = dataGrid.SelectedItem as CloudRow;
            if (selected == null || _collection != "accounts") { MessageBox.Show("حدد حساباً أولاً."); return; }
            JObject target;
            try { target = JObject.Parse(selected.RawJson ?? "{}"); }
            catch { MessageBox.Show("تعذر قراءة بيانات الحساب المحدد."); return; }
            if (!CanAddAccountTransaction((string)target["category"])) { MessageBox.Show("لا تملك صلاحية إضافة السند لهذا التصنيف."); return; }
            try
            {
                var editor = new PartyVoucherWindow(_workspace, target, _session.Name, _session.Uid) { Owner = this };
                if (editor.ShowDialog() == true) { LoadRows(); Navigate("accounts"); await TrySyncAsync(false); }
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("سند قبض / صرف من قائمة الحسابات", ex,
                    "تعذّر فتح سند القبض/الصرف. تأكد من وجود حساب صندوق نشط، ثم أعد المحاولة.");
            }
        }

        private void OpenDailyServicesInvoice()
        {
            var date = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var id = "INV-PRG-DAILY-" + date;
            Navigate("invoices");
            txtSearch.Text = id;
        }

        private async Task DeleteServiceOrderOrPrintingAsync()
        {
            var row = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
            if (row == null) { MessageBox.Show("حدد السجل المراد حذفه أولاً."); return; }
            if (!HasPermission("manage_service_orders")) { MessageBox.Show("لا تملك صلاحية حذف سجل الخدمة."); return; }
            var isServiceOrder = _collection == "serviceOrders";
            var title = isServiceOrder ? "حذف طلب البرمجة والصيانة" : "حذف عملية الطباعة والتصوير";
            if (MessageBox.Show("سيتم وضع السجل المحدد كمحذوف وإعادة بناء فاتورة خدمات اليوم وقيودها دون المساس ببقية السجلات. هل تريد المتابعة؟", title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try
            {
                if (isServiceOrder) _workspace.DeleteServiceOrder(row.Id, _session.Name);
                else if (_collection == "printingCopyRecordsV31") _workspace.DeletePrintingCopyRecord(row.Id, _session.Name);
                else return;
                LoadRows(); await TrySyncAsync(false);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف السجل", ex, "تعذر حذف السجل. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private bool RequireSensitiveActionPin(string actionName)
        {
            if (!String.Equals(_local.GetMeta("settings.pinRequiredForSensitiveActions"), "1", StringComparison.Ordinal)) return true;
            if (!PinLockWindow.IsPinEnabled(_local))
                return MessageBox.Show("لم يتم إعداد رمز PIN بعد. هل تريد تنفيذ «" + actionName + "» دون حماية PIN؟ يُنصح بإعداد رمز من صفحة الأمان.", "حماية العمليات الحساسة", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
            var gate = new PinLockWindow(_local) { Owner = this };
            return gate.ShowDialog() == true;
        }

        private async void Delete_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null) return;
            if (!RequireSensitiveActionPin("الحذف")) return;
            if (_collection == "invoices")
            {
                JObject invoiceForDelete;
                try { invoiceForDelete = JObject.Parse(row.RawJson ?? "{}"); }
                catch { MessageBox.Show("تعذر قراءة الفاتورة المحددة."); return; }
                if (!CanDeleteInvoiceRecord(invoiceForDelete)) { MessageBox.Show("لا تملك صلاحية حذف هذه الفاتورة، أو أن حذفها غير مسموح من هذه الشاشة.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            }
            if (_collection == "quotations" && !(HasPermission("create_sales") || HasPermission("edit_delete_sales")))
            { MessageBox.Show("لا تملك صلاحية حذف عروض الأسعار.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (_collection == "products" && _section == "products")
            {
                if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية أرشفة المنتجات."); return; }
                DeleteSelectedProduct();
                return;
            }
            if (_collection == "serviceOrders" || _collection == "printingCopyRecordsV31") { await DeleteServiceOrderOrPrintingAsync(); return; }
            if (_collection == "accounts")
            {
                JObject selectedAccount;
                try { selectedAccount = JObject.Parse(row.RawJson ?? "{}"); }
                catch { MessageBox.Show("تعذر قراءة بيانات الحساب المحدد."); return; }
                if (!CanManageAccountRecord((string)selectedAccount["category"])) { MessageBox.Show("لا تملك صلاحية حذف هذا الحساب."); return; }
                if (MessageBox.Show("سيتم حذف الحساب منطقياً فقط إذا لم تكن له حركات أو فواتير أو رصيد. إذا كان مستخدماً فالأرشفة هي الإجراء الصحيح. هل تريد المتابعة؟", "حذف حساب", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try { _workspace.DeleteUnusedAccount(row.Id); LoadRows(); await TrySyncAsync(false); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف الحساب", ex, "تعذر حذف الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (_collection == "dailyJournalEntries")
            {
                if (!HasPermission("manage_daily_journal")) { MessageBox.Show("لا تملك صلاحية حذف قيود اليومية."); return; }
                if (MessageBox.Show("سيُحذف قيد اليومية فقط؛ لا توجد حركة مالية مرتبطة به في نمط الملاحظة اليدوية. هل تريد المتابعة؟", "حذف قيد اليومية", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try { _workspace.DeleteDailyJournalEntry(row.Id); LoadRows(); await TrySyncAsync(false); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف قيد اليومية", ex, "تعذر حذف قيد اليومية. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (_collection == "transactions" && _section == "transactions")
            {
                JObject transaction;
                try { transaction = JObject.Parse(row.RawJson ?? "{}"); }
                catch { MessageBox.Show("تعذر قراءة الحركة المحددة."); return; }
                if (!CanEditTransaction(transaction)) { MessageBox.Show("لا تملك صلاحية حذف هذه الحركة، أو أنها مرتبطة بفاتورة أو إغلاق محمي.", "حماية الحركة", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
                if (MessageBox.Show("سيتم حذف القيد أو السند المحدد منطقياً بعد التأكد من أنه غير مرتبط بفاتورة أو إغلاق يومي. هل تريد المتابعة؟", "حذف معاملة يومية", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try { _workspace.DeleteManualTransaction(row.Id); LoadRows(); await TrySyncAsync(false); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف المعاملة", ex, "تعذر حذف المعاملة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (_collection == "quotations")
            {
                if (MessageBox.Show("سيتم حذف عرض السعر المحدد من السحابة عبر deleted_items. هل تريد المتابعة؟", "حذف عرض سعر", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try { _workspace.DeleteQuotation(row.Id); LoadRows(); await TrySyncAsync(false); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف عرض السعر", ex, "تعذر حذف عرض السعر. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (_collection != "invoices") { MessageBox.Show("الحذف غير متاح لهذا السجل من هذه الشاشة."); return; }
            if (_section == "returns") { MessageBox.Show("من شاشة المرتجعات لا نحذف الفاتورة الأصلية؛ يمكنك تنفيذ مرتجع جزئي أو كامل مع الحفاظ على السجل التاريخي.", "حماية الفاتورة الأصلية", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            JObject selectedInvoice; try { selectedInvoice = JObject.Parse(row.RawJson); } catch { selectedInvoice = new JObject(); }
            if (MoneyMath.B(selectedInvoice, "isProgrammingAndPrintingDailyInvoiceV31")) { MessageBox.Show("لا يمكن حذف فاتورة خدمات اليوم مباشرة؛ احذف أو ألغِ سجلات الصيانة والطباعة المرتبطة بها ليعاد بناؤها تلقائياً.", "فاتورة خدمات محمية", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            if (MessageBox.Show("سيتم عكس أثر الفاتورة على المخزون وحذف قيدها عبر deleted_items. إذا وجدت حركة لاحقة على الأصناف فسيُرفض الحذف للحفاظ على متوسط التكلفة. هل تريد المتابعة؟", "حذف فاتورة مع عكس الترحيل", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try { _workspace.DeleteInvoice(row.Id); LoadRows(); await TrySyncAsync(false); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف الفاتورة", ex, "تعذر حذف الفاتورة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        private void Export_Click(object sender, RoutedEventArgs e)
        {
            if (!_session.Can("export_share_pdf"))
            {
                MessageBox.Show("لا تملك صلاحية تصدير الملفات إلى PDF.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_section == "accounts") { ExportAccountsPdf(); return; }
            var reportView = PageHost == null ? null : PageHost.Content as ReportsView;
            if (reportView != null) { ExportActiveReportPdf(reportView); return; }
            if (_section == "dailyClosings")
            {
                var selectedClosing = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
                if (selectedClosing != null) { ExportDailyClosingPdf(selectedClosing); return; }
            }
            if (_section == "annualClosings")
            {
                var selectedAnnual = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
                if (selectedAnnual != null) { ExportAnnualClosingPdf(selectedAnnual); return; }
            }
            ExportGenericSectionPdf();
        }

        private void ExportGenericSectionPdf()
        {
            var sourceRows = _rows.ToList();
            var headers = new List<string> { "م", "المرجع", "التاريخ", "الاسم / البيان", "النوع", "المبلغ", "قيمة الجانب الأول", "قيمة الجانب المقابل", "الحالة" };
            var rows = sourceRows.Select((row, index) => (IList<string>)new List<string>
            {
                (index + 1).ToString("N0", CultureInfo.InvariantCulture), String.IsNullOrWhiteSpace(row.Reference) ? row.Id : row.Reference,
                String.Join(" ", new[] { row.Date, row.Time }.Where(x => !String.IsNullOrWhiteSpace(x))),
                String.IsNullOrWhiteSpace(row.Name) ? row.Details : row.Name, row.Type, row.Total, row.DebitTotal, row.CreditTotal, row.Status
            }).ToList();
            var store = ReadStore() ?? new JObject();
            var title = txtSectionTitle.Text; var subtitle = txtSectionSubtitle.Text;
            var summary = "السجلات المعروضة بعد تطبيق البحث والتاريخ والتصنيفات: " + sourceRows.Count.ToString("N0", CultureInfo.InvariantCulture);
            PdfDocumentPreviewWindow.ShowPreview(this, title, subtitle, summary, headers, rows,
                SafePdfFileName(title) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture) + ".pdf", path =>
                {
                    PdfExportService.ExportGridReport(path, First(store, "name", "storeName"), First(store, "address"), First(store, "phone"), title, subtitle, summary, _session.Name, headers, rows, store);
                    VerifyPdfFile(path);
                }, store);
        }

        private static string SafePdfFileName(string value)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var safe = new string((value ?? "تقرير").Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
            return String.IsNullOrWhiteSpace(safe) ? "تقرير" : safe;
        }

        private void ExportAccountsPdf()
        {
            if (!_session.Can("export_share_pdf")) { MessageBox.Show("لا تملك صلاحية تصدير دليل الحسابات إلى PDF.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            var sourceRows = _rows.ToList();
            if (sourceRows.Count == 0) { MessageBox.Show("لا توجد حسابات مطابقة للتصفية الحالية لتصديرها.", "تصدير الحسابات", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            var categoryTitle = ResolveAccountExportCategoryTitle();
            var directoryRows = sourceRows.Select((row, index) => new PdfExportService.AccountDirectoryRow
            {
                Number = (index + 1).ToString("N0", CultureInfo.InvariantCulture), Name = row.Name, Category = row.Type,
                Phone = String.IsNullOrWhiteSpace(row.Phone) ? "—" : row.Phone, AccountNumber = String.IsNullOrWhiteSpace(row.Reference) ? "—" : row.Reference,
                Balance = row.Total, Status = row.Status
            }).ToList();
            var headers = new List<string> { "م", "اسم الحساب", "التصنيف", "الهاتف", "رقم الحساب", "الرصيد", "الحالة" };
            var rows = directoryRows.Select(x => (IList<string>)new List<string> { x.Number, x.Name, x.Category, x.Phone, x.AccountNumber, x.Balance, x.Status }).ToList();
            var store = ReadStore() ?? new JObject();
            var storeName = First(store, "name", "storeName"); if (String.IsNullOrWhiteSpace(storeName) || storeName == "—") storeName = "محاسب الراشدي";
            var summary = "عدد الحسابات: " + rows.Count.ToString("N0", CultureInfo.InvariantCulture) + " • النتائج وفق التصنيف والبحث ومرشح الرصيد الحالي";
            var title = "دليل الحسابات"; var subtitle = categoryTitle;
            PdfDocumentPreviewWindow.ShowPreview(this, title, subtitle, summary, headers, rows,
                SafePdfFileName("دليل_الحسابات_" + categoryTitle) + "_" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".pdf", path =>
                {
                    PdfExportService.ExportAccountDirectory(path, storeName, First(store, "address"), First(store, "phone"), categoryTitle, _session.Name, directoryRows, store);
                    VerifyPdfFile(path);
                }, store);
        }

        private string ResolveAccountExportCategoryTitle()
        {
            if (_accountCategoryFilter == "archived") return "الحسابات المؤرشفة";
            var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "all", "جميع الحسابات" }, { "customer", "العملاء" }, { "supplier", "الموردون" },
                { "cashbox", "الصناديق النقدية" }, { "bank", "البنوك والمصارف" }, { "wallet", "المحافظ الإلكترونية" },
                { "capital_drawings", "رأس المال والسحوبات" }, { "expense", "المصروفات التشغيلية" },
                { "daily_expense", "المصروفات اليومية" }, { "revenue", "الإيرادات والمبيعات" }
            };
            string title;
            if (titles.TryGetValue(_accountCategoryFilter ?? "all", out title)) return title;
            var custom = (ReadStore()["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>()
                .FirstOrDefault(item => String.Equals((string)item["id"], _accountCategoryFilter, StringComparison.Ordinal));
            return custom == null ? (_accountCategoryFilter ?? "الحسابات") : ((string)custom["name"] ?? _accountCategoryFilter);
        }
        private async void Backup_Click(object sender, RoutedEventArgs e)
        {
            await BackupCoreAsync();
        }

        private async Task BackupCoreAsync()
        {
            var dlg = new SaveFileDialog { Filter = "Rashidi JSON backup (*.json)|*.json", FileName = "Rashidi-Backup-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".json" };
            if (dlg.ShowDialog() != true) return;
            try { await _sync.ExportBackupAsync(_session, dlg.FileName); MessageBox.Show("تم تصدير نسخة من السجلات المحلية المسموح بها. تحقق من اكتمال المزامنة قبل اعتبارها نسخة سحابية كاملة.", "النسخ الاحتياطي", MessageBoxButton.OK, MessageBoxImage.Information); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("خطأ في العملية", ex, "تعذّر إكمال هذه الخطوة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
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
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("فشل مسح الغرفة", ex, "تعذّرت العملية: فشل مسح الغرفة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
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
            catch (Exception ex) { _timer.Start(); Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف حساب المالك", ex, "تعذر حذف حساب المالك. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void Restore_Click(object sender, RoutedEventArgs e)
        {
            await RestoreBackupCoreAsync();
        }

        private async Task RestoreBackupCoreAsync()
        {
            if (!_session.IsOwner || _session.IsSubUser) { MessageBox.Show("استعادة النسخة الاحتياطية متاحة لمالك الغرفة فقط."); return; }
            var dlg = new OpenFileDialog { Filter = "Rashidi JSON backup (*.json)|*.json|JSON (*.json)|*.json", CheckFileExists = true };
            if (dlg.ShowDialog() != true) return;
            if (MessageBox.Show("سيتم دمج السجلات من النسخة داخل الغرفة نفسها. العناصر غير الموجودة في النسخة لن تُحذف، وعناصر المحذوفات الحالية لن تُسترجع. يُنصح بإنشاء نسخة احتياطية أولاً. هل تريد المتابعة؟", "استعادة نسخة احتياطية", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try
            {
                var count = _sync.ImportBackup(_session, dlg.FileName);
                MessageBox.Show("تم وضع " + count + " سجلاً في قاعدة SQLite وطابور المزامنة. ستُرفع التغييرات بعد التحقق من صلاحية الجهاز والغرفة.", "تم الاستيراد", MessageBoxButton.OK, MessageBoxImage.Information);
                await TrySyncAsync(false);
                Navigate("dashboard");
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذرت استعادة النسخة", ex, "تعذرت استعادة النسخة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void Print_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
            if (row == null) { MessageBox.Show("حدد سجلاً للطباعة."); return; }
            try
            {
                JObject record;
                try { record = JObject.Parse(row.RawJson ?? "{}"); } catch { record = new JObject(); }
                var headers = new List<string> { "الحقل", "القيمة" };
                var rows = record.Properties().Select(p => (IList<string>)new List<string> { p.Name, p.Value == null || p.Value.Type == JTokenType.Null ? String.Empty : p.Value.ToString(Formatting.None) }).ToList();
                var summary = "المعرف: " + row.Id + " • المرجع: " + row.Reference + " • التاريخ: " + row.Date;
                PdfDocumentPreviewWindow.ShowPreview(this, txtSectionTitle.Text + " — " + (row.Name ?? row.Id), txtSectionSubtitle.Text,
                    summary, headers, rows, "سجل_" + SafePdfFileName(row.Id) + ".pdf", null, ReadStore());
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تجهيز معاينة الطباعة", ex, "تعذر تجهيز معاينة الطباعة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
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
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("خطأ في العملية", ex, "تعذّر إكمال هذه الخطوة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        private void SwitchAccount_Click(object sender, RoutedEventArgs e) { SignOut_Click(sender, e); }
        private void ChangePin_Click()
        {
            try
            {
                var pinWindow = new PinLockWindow(_local, true) { Owner = this };
                if (pinWindow.ShowDialog() == true) MessageBox.Show("تم حفظ رمز PIN محلياً.", "الأمان", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تغيير رمز PIN", ex, "تعذر تغيير رمز PIN. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private void LockApp_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!PinLockWindow.IsPinEnabled(_local))
                {
                    var setup = new PinLockWindow(_local) { Owner = this };
                    if (setup.ShowDialog() != true) return;
                }
                ShowMandatoryPinLock();
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر فتح قفل التطبيق", ex, "تعذر فتح قفل التطبيق. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private bool ShowMandatoryPinLock()
        {
            if (_showingPinDialog || !PinLockWindow.IsPinEnabled(_local)) return true;
            _showingPinDialog = true;
            _timer.Stop();
            try
            {
                var lockWindow = new PinLockWindow(_local) { Owner = this };
                var unlocked = lockWindow.ShowDialog() == true;
                if (unlocked) _lastUserInputUtc = DateTime.UtcNow;
                return unlocked;
            }
            finally
            {
                _showingPinDialog = false;
                if (!_closing && !_session.IsLocal) _timer.Start();
            }
        }

        private void InputManager_PreProcessInput(object sender, PreProcessInputEventArgs e)
        {
            if (_showingPinDialog || _closing) return;
            var input = e.StagingItem.Input;
            if (input is KeyEventArgs || input is MouseEventArgs || input is TouchEventArgs)
                _lastUserInputUtc = DateTime.UtcNow;
        }

        private void IdleLockTimer_Tick(object sender, EventArgs e)
        {
            if (_closing || _showingPinDialog || !PinLockWindow.IsPinEnabled(_local)) return;
            int minutes;
            if (!Int32.TryParse(_local.GetMeta("settings.autoLockMinutes"), NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes) || minutes <= 0) return;
            if ((DateTime.UtcNow - _lastUserInputUtc).TotalMinutes >= minutes)
                ShowMandatoryPinLock();
        }

        private async void SignOut_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("هل تريد تسجيل الخروج من هذا الكمبيوتر؟", "تسجيل الخروج", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _timer.Stop();
            if (!_session.IsLocal && _sessions != null) { try { await _sessions.SignOutAsync(_session); } catch { } }
            var login = new AuthWindow(); login.Show(); _closing = true; Close();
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
