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
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;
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
        private static readonly object BrushCacheLock = new object();
        private static readonly Dictionary<int, SolidColorBrush> FrozenBrushCache = new Dictionary<int, SolidColorBrush>();
        private FirebaseSession _session;
        private readonly SessionService _sessions;
        private readonly CloudSyncService _sync;
        private readonly LocalStore _local;
        private readonly FirebaseRestClient _db;
        private readonly AccountingWorkspaceService _workspace;
        private readonly DispatcherTimer _timer;
        private readonly DispatcherTimer _securityWatchTimer;
        private readonly DispatcherTimer _notificationsTimer;
        private readonly DispatcherTimer _idleLockTimer;
        private QuickSaleWindow _quickSaleWindow;
        private Forms.NotifyIcon _trayIcon;
        private bool _exitRequested;
        private int _lastTrayUnreadCount = -1;
        private string _section = "dashboard";
        private string _lastSettingsPageId = "account_profile";
        private string _collection = "";
        // "chat" أو "info": يحدد وضع مركز المساعد/الدردشة لعرض المؤشر الصحيح في القائمة الجانبية.
        private string _aiHubMode = "chat";
        private string _pendingChatConvType = String.Empty;
        private string _pendingChatConvId = String.Empty;
        private string _pendingChatPeerId = String.Empty;
        // مكدّس الرجوع: كل انتقال يُسجَّل كي يعيد زر «رجوع» المستخدم خطوة واحدة للشاشة السابقة.
        private readonly List<string> _navigationHistory = new List<string>();
        private bool _navigatingBack;
        private bool _signingOut;
        private bool _switchingSavedAccount;
        private bool _syncing;
        private bool _sessionSecurityCheckRunning;
        private bool _notificationRefreshRunning;
        private List<JObject> _notificationCache = new List<JObject>();
        private bool _notificationCacheReady;
        private int _statusLoadGeneration;
        private int _archiveLoadGeneration;
        private System.Threading.CancellationTokenSource _archiveLoadCancellation;
        private bool _handlingRemoteRevocation;
        private bool _syncHadWarning;
        private bool _closing;
        private System.Threading.CancellationTokenSource _aiRequestCancellation;
        private Action<FirebaseSession> _permissionsChangedHandler;
        private bool _workspaceFocusMode;
        private bool _showingPinDialog;
        private bool _lockedInBackground;
        private DateTime _lastUserInputUtc = DateTime.UtcNow;
        private DateTime _lastManualSyncClickUtc = DateTime.MinValue;
        private bool _darkTheme;
        private string _themeColor = "amber";
        private string _fontSizePreference = "medium";
        private string _uiDensityPreference = "comfortable";
        private bool _smallScreenMode;
        private bool _drawerOpen;
        private BulkObservableCollection<CloudRow> _rows = new BulkObservableCollection<CloudRow>();
        private int _rowsLoadGeneration;
        private System.Threading.CancellationTokenSource _rowsLoadCancellation;
        private int _dashboardLoadGeneration;
        private System.Threading.CancellationTokenSource _dashboardLoadCancellation;
        private int _statisticsLoadGeneration;
        private System.Threading.CancellationTokenSource _statisticsLoadCancellation;
        private int _reportRunToken;
        private System.Threading.CancellationTokenSource _reportCancellation;
        private DispatcherTimer _searchDebounceTimer;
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
            if (btnNotifications != null) btnNotifications.Visibility = CanOpenSection("notifications") ? Visibility.Visible : Visibility.Collapsed;
            _sync.SyncCompleted += Sync_SyncCompleted;
            _sync.SyncError += Sync_SyncError;
            _sync.SyncWarning += Sync_SyncWarning;
            if (_sessions != null)
            {
                _permissionsChangedHandler = updatedSession =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_closing) return;
                        if (updatedSession != null) _session = updatedSession;
                        ApplyDrawerNavigation();
                        if (_accountDetailWindow != null)
                        {
                            try { _accountDetailWindow.Close(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                            _accountDetailWindow = null;
                            _accountStatementPage = null;
                            Navigate("accounts");
                        }
                        foreach (var child in OwnedWindows.Cast<Window>().Where(w => w != null && w != this).ToList())
                        {
                            try { child.Close(); } catch (Exception closeError) { System.Diagnostics.Trace.TraceWarning("A child window refused to close during permission refresh: " + closeError.Message); }
                        }
                        if (btnNotifications != null) btnNotifications.Visibility = CanOpenSection("notifications") ? Visibility.Visible : Visibility.Collapsed;
                        if (!CanOpenSection(_section)) Navigate("dashboard");
                        else
                        {
                            UpdateTopNavigation(_section);
                            UpdateActionButtonsForCurrentSection();
                            ApplyCurrentPagePermissions();
                            var activeStatistics = PageHost == null ? null : PageHost.Content as StatisticsView;
                            if (activeStatistics != null)
                            {
                                activeStatistics.SetAccessAllowed(CanOpenSection("statistics"));
                                if (CanOpenSection("statistics")) SafeFireAndForget(LoadStatisticsAsync(), "تحديث الإحصائيات بعد تغيير الصلاحيات");
                            }
                            var activeArchive = PageHost == null ? null : PageHost.Content as ArchiveManagerView;
                            if (activeArchive != null)
                            {
                                activeArchive.SetCanManageArchive(HasPermission("manage_trash_archive"));
                                if (HasPermission("manage_trash_archive")) SafeFireAndForget(RefreshArchiveAsync(activeArchive), "تحديث الأرشيف بعد تغيير الصلاحيات");
                            }
                            if (PageHost != null && PageHost.Content is StatusView) UpdateStatusPage((StatusView)PageHost.Content);
                            // Re-evaluate the active page after live permission changes. Hidden/disabled
                            // controls are refreshed by each page's permission setter; disallowed pages
                            // were navigated away from above.
                            if (PageHost != null && PageHost.Content is IWorkspaceRecordsPage)
                            {
                                var hosted = (IWorkspaceRecordsPage)PageHost.Content;
                                if (hosted.RecordsGrid != null) hosted.RecordsGrid.IsEnabled = CanOpenSection(_section);
                            }
                        }
                    }));
                };
                _sessions.PermissionsChanged += _permissionsChangedHandler;
            }
            if (_session.IsLocal)
            {
                txtCloudStatus.Text = "● وضع محلي"; txtCloudStatus.Foreground = Brushes.DarkGoldenrod;
                btnSyncNow.Visibility = Visibility.Collapsed;
            }
            else if (_session.IsOfflineSession)
            {
                txtCloudStatus.Text = "● جلسة محفوظة محلياً";
                txtCloudStatus.Foreground = Brushes.DarkGoldenrod;
                txtPending.Text = "دخول دون إنترنت؛ ستُعاد مراجعة صلاحية الحساب عند عودة الاتصال.";
            }
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _timer.Tick += async (s, e) => await TrySyncAsync(false);
            // A dedicated watcher closes the gap between 30-second sync cycles. It polls the
            // same authoritative room/device/user revocation nodes observed live by Android.
            _securityWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _securityWatchTimer.Tick += async (s, e) => await CheckSessionSecurityAsync();
            _notificationsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _notificationsTimer.Tick += async (s, e) => await RefreshNotificationsAsync();
            _idleLockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _idleLockTimer.Tick += IdleLockTimer_Tick;
            InputManager.Current.PreProcessInput += InputManager_PreProcessInput;
            PreviewKeyDown += MainWindow_PreviewKeyDown;
            Navigate("dashboard");
            UpdateNotificationButton();
            ApplyCurrentTheme();
            InitializeTrayIcon();
        }

        private void InitializeTrayIcon()
        {
            try
            {
                var trayMenu = new Forms.ContextMenuStrip();
                var openItem = new Forms.ToolStripMenuItem("فتح محاسب الراشدي");
                openItem.Click += (s, e) => RestoreFromTray();
                var exitItem = new Forms.ToolStripMenuItem("خروج نهائي من البرنامج");
                exitItem.Click += (s, e) => ExitFromTray();
                trayMenu.Items.Add(openItem);
                trayMenu.Items.Add(new Forms.ToolStripSeparator());
                trayMenu.Items.Add(exitItem);
                _trayIcon = new Forms.NotifyIcon
                {
                    Icon = LoadTrayIcon(),
                    Text = "محاسب الراشدي - المزامنة والتنبيهات",
                    ContextMenuStrip = trayMenu,
                    Visible = true
                };
                _trayIcon.DoubleClick += (s, e) => RestoreFromTray();
            }
            catch (Exception ex)
            {
                // Tray support is optional: failure must not prevent normal app startup.
                try { ErrorReporter.ReportOperational("تهيئة أيقونة منطقة الإعلام", ex, "سيعمل البرنامج دون الإخفاء إلى منطقة الإعلام."); } catch (Exception reportEx) { System.Diagnostics.Trace.WriteLine(reportEx); }
            }
        }

        private static Drawing.Icon LoadTrayIcon()
        {
            try
            {
                var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "app.ico");
                if (File.Exists(path)) return new Drawing.Icon(path);
            }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
            return Drawing.SystemIcons.Application;
        }

        internal void RestoreFromTray()
        {
            var mustRequirePin = _lockedInBackground && PinLockWindow.IsPinEnabled(_local);
            _lockedInBackground = false;
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
            if (mustRequirePin && !_closing && !_showingPinDialog)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_closing && !_showingPinDialog && PinLockWindow.IsPinEnabled(_local))
                        ShowMandatoryPinLock();
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }

        private void ExitFromTray()
        {
            _exitRequested = true;
            Close();
        }

        private void ShowTrayNotification(string title, string message)
        {
            if (_trayIcon == null || !_trayIcon.Visible) return;
            try
            {
                _trayIcon.BalloonTipTitle = String.IsNullOrWhiteSpace(title) ? "محاسب الراشدي" : title;
                _trayIcon.BalloonTipText = String.IsNullOrWhiteSpace(message) ? "لديك تحديث جديد." : message;
                _trayIcon.BalloonTipIcon = Forms.ToolTipIcon.Info;
                _trayIcon.ShowBalloonTip(2500);
            }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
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
                UpdateNotificationButton();
                return;
            }
            await LoadDashboardAsync();
            await TrySyncAsync(true);
            _timer.Start();
            _securityWatchTimer.Start();
            _notificationsTimer.Start();
        }
        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_searchDebounceTimer != null) _searchDebounceTimer.Stop();
            if (!_closing)
            {
                var activeSettings = PageHost == null ? null : PageHost.Content as SettingsView;
                if (activeSettings != null && !activeSettings.ConfirmPendingChangesForNavigation())
                {
                    _exitRequested = false;
                    e.Cancel = true;
                    return;
                }
            }
            if (!_closing && (_syncing || (_sync != null && _sync.PendingCount > 0)))
            {
                var pending = _sync == null ? 0 : _sync.PendingCount;
                var isFinalExit = _exitRequested;
                var message = isFinalExit
                    ? "توجد " + pending.ToString(CultureInfo.InvariantCulture) + " عملية محلية معلقة" +
                      (_syncing ? " والمزامنة جارية الآن" : String.Empty) +
                      ". ستبقى العمليات محفوظة محلياً، لكن مزامنتها لن تستمر حتى فتح البرنامج مرة أخرى. هل تريد الخروج النهائي؟"
                    : _syncing
                        ? "المزامنة جارية الآن. هل تريد إخفاء النافذة مع بقاء البرنامج في منطقة الإعلام لمتابعة المزامنة؟ اختر نعم للإخفاء، ولا للإلغاء."
                        : "توجد " + pending.ToString(CultureInfo.InvariantCulture) + " عملية محلية لم تكتمل مزامنتها. سيبقى البرنامج في منطقة الإعلام لمتابعة المزامنة. هل تريد إخفاء النافذة؟";
                if (MessageBox.Show(message, isFinalExit ? "الخروج النهائي من محاسب الراشدي" : "إخفاء محاسب الراشدي",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    _exitRequested = false;
                    e.Cancel = true;
                    return;
                }
            }
            // Closing the main window keeps the cloud session alive in the notification area.
            // A separate explicit tray command is required for a real process exit.
            if (!_closing && !_exitRequested && _session != null && !_session.IsLocal && _trayIcon != null)
            {
                e.Cancel = true;
                _lockedInBackground = true;
                Hide();
                ShowTrayNotification("محاسب الراشدي يعمل في الخلفية", "المزامنة والتنبيهات مستمرة. انقر نقراً مزدوجاً على الأيقونة لفتح البرنامج، أو استخدم قائمة الأيقونة للخروج النهائي.");
                return;
            }
            _closing = true;
            var aiCancellation = System.Threading.Interlocked.Exchange(ref _aiRequestCancellation, null);
            if (aiCancellation != null) { try { aiCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            if (_rowsLoadCancellation != null) { try { _rowsLoadCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            if (_dashboardLoadCancellation != null) { try { _dashboardLoadCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            if (_statisticsLoadCancellation != null) { try { _statisticsLoadCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            if (_reportCancellation != null) { try { _reportCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            if (_archiveLoadCancellation != null) { try { _archiveLoadCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            _timer.Stop();
            _securityWatchTimer.Stop();
            _notificationsTimer.Stop();
            _idleLockTimer.Stop();
            InputManager.Current.PreProcessInput -= InputManager_PreProcessInput;
            PreviewKeyDown -= MainWindow_PreviewKeyDown;
            if (_sync != null)
            {
                _sync.SyncCompleted -= Sync_SyncCompleted;
                _sync.SyncError -= Sync_SyncError;
                _sync.SyncWarning -= Sync_SyncWarning;
            }
            if (_sessions != null && _permissionsChangedHandler != null)
            {
                _sessions.PermissionsChanged -= _permissionsChangedHandler;
                _permissionsChangedHandler = null;
            }
            if (_trayIcon != null)
            {
                try { _trayIcon.Visible = false; _trayIcon.Dispose(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                _trayIcon = null;
            }
        }
        private async Task CheckSessionSecurityAsync()
        {
            if (_closing || _session == null || _session.IsLocal || _sessions == null || _sessionSecurityCheckRunning || _handlingRemoteRevocation)
                return;
            _sessionSecurityCheckRunning = true;
            try
            {
                await _sessions.ValidateCurrentSessionSecurityAsync(_session);
            }
            catch (UnauthorizedAccessException ex)
            {
                await HandleRemoteSessionRevocationAsync(ex.Message);
            }
            catch (Exception ex)
            {
                // A timeout/DNS outage is not a revocation. Keep the local workspace available;
                // normal sync will remain fail-closed before uploading pending writes.
                var message = ex.GetBaseException() == null ? ex.Message : ex.GetBaseException().Message;
                if (!String.IsNullOrWhiteSpace(message))
                    txtPending.Text = "تعذر التحقق الأمني مؤقتاً؛ ستتم إعادة المحاولة تلقائياً. " + _sync.PendingCount.ToString(CultureInfo.InvariantCulture) + " عملية معلقة";
            }
            finally { _sessionSecurityCheckRunning = false; }
        }

        private async Task RefreshNotificationsAsync()
        {
            if (_closing || _session == null || _session.IsLocal || _sync == null || _notificationRefreshRunning) return;
            _notificationRefreshRunning = true;
            try
            {
                await _sync.RefreshNotificationsAsync(_session);
                // Journal/account/product scans can be costly on old 32-bit PCs. Build the
                // notification snapshot away from the WPF dispatcher and publish it once.
                var snapshot = await Task.Run(() => new NotificationSnapshot
                {
                    AutomaticLogChanged = RefreshAutomaticNotificationLog(),
                    Items = GetVisibleNotifications()
                });
                if (_closing || snapshot == null) return;
                _notificationCache = snapshot.Items ?? new List<JObject>();
                _notificationCacheReady = true;
                var unreadNow = _notificationCache.Count(x => !MoneyBool(x, "desktopIsRead") && !MoneyBool(x, "isRead"));
                if (_lastTrayUnreadCount >= 0 && unreadNow > _lastTrayUnreadCount)
                {
                    var increase = unreadNow - _lastTrayUnreadCount;
                    ShowTrayNotification("إشعار جديد من محاسب الراشدي", "لديك " + increase.ToString(CultureInfo.InvariantCulture) + " إشعار جديد. افتح البرنامج لمراجعته.");
                }
                _lastTrayUnreadCount = unreadNow;
                UpdateNotificationButton();
                if (snapshot.AutomaticLogChanged) SafeFireAndForget(TrySyncAsync(false), "مزامنة إشعارات اليومية والملخص الذكي");
            }
            catch (Exception notificationError)
            {
                // Notifications are optional and must never interrupt sales, inventory, or sync UI.
                System.Diagnostics.Trace.TraceWarning("Optional notification refresh failed: " + notificationError.Message);
            }
            finally { _notificationRefreshRunning = false; }
        }

        /// <summary>
        /// Creates the same stable owner notification records used by Android for overdue
        /// daily-journal entries and scheduled weekly/monthly recap availability. This runs
        /// while the desktop app is open; no background Windows service is claimed.
        /// </summary>
        private bool RefreshAutomaticNotificationLog()
        {
            if (_session == null || !_session.IsOwner || _session.IsSubUser || _session.IsLocal || _sync == null) return false;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var store = ReadStore() ?? new JObject();
            var current = ReadObjects("notifications_outbox");
            var byId = current.Where(x => !String.IsNullOrWhiteSpace((string)x["id"]))
                .GroupBy(x => (string)x["id"], StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var mutations = new Dictionary<string, LocalMutation>(StringComparer.Ordinal);
            var journals = ReadObjects("dailyJournalEntries");
            var journalById = journals.Where(x => !String.IsNullOrWhiteSpace((string)x["id"]))
                .GroupBy(x => (string)x["id"], StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            const long dayMs = 24L * 60L * 60L * 1000L;

            // Match Android DailyJournalEntry.effectiveCreatedTimestamp(): createdAtTimestamp,
            // then updatedAtTimestamp, then updatedAt. Do not infer age from the display date.
            Func<JObject, long> createdTimestamp = entry =>
            {
                var created = MoneyMath.D(entry, "createdAtTimestamp");
                if (created <= 0) created = MoneyMath.D(entry, "updatedAtTimestamp");
                if (created <= 0) created = MoneyMath.D(entry, "updatedAt");
                return created > 0 ? (long)created : 0L;
            };
            Func<JObject, bool> isEffectivelyPaid = entry =>
            {
                if (entry == null) return false;
                if (MoneyMath.B(entry, "isPaid") || String.Equals((string)entry["status"], "paid", StringComparison.OrdinalIgnoreCase)) return true;
                var amount = Math.Max(0d, MoneyMath.D(entry, "amount"));
                var paid = Math.Max(0d, MoneyMath.D(entry, "paidAmount"));
                return amount > 0d && paid >= amount - 0.005d;
            };
            Func<JObject, bool> isOverdue = entry => entry != null &&
                !MoneyMath.B(entry, "isDeleted") && !MoneyMath.B(entry, "isArchived") &&
                !isEffectivelyPaid(entry) && createdTimestamp(entry) > 0 && now - createdTimestamp(entry) >= dayMs;
            Func<double, string> money = amount =>
            {
                var decimals = (int)Math.Max(0, Math.Min(4, MoneyMath.D(store, "decimals")));
                var currency = (string)store["currency"] ?? "ريال";
                return amount.ToString("N" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) + " " + currency;
            };

            // Create or resolve the single stable overdue record for every journal entry.
            foreach (var entry in journals)
            {
                var entryId = (string)entry["id"] ?? String.Empty;
                if (entryId.Length == 0) continue;
                var notifId = "NOTIF_DJ_" + FirebasePaths.Sanitize(entryId);
                JObject existing;
                byId.TryGetValue(notifId, out existing);
                var overdue = isOverdue(entry);
                if (overdue && existing == null)
                {
                    var amount = Math.Max(0d, MoneyMath.D(entry, "amount"));
                    if (amount <= 0.005d) amount = Math.Max(0d, MoneyMath.D(entry, "remainingAmount"));
                    var name = (string)entry["name"] ?? "قيد يومية";
                    var date = (string)entry["date"] ?? "";
                    var notification = new JObject
                    {
                        ["id"] = notifId, ["type"] = "journal_overdue",
                        ["title"] = "تذكير دفتر اليومية: يوجد قيد غير مسدد",
                        ["body"] = "قيد «" + name + "» بمبلغ (" + money(amount) + ") بتاريخ " + date + " لم يُسدد بعد.",
                        ["targetId"] = entryId, ["entityId"] = entryId, ["entityType"] = "daily_journal",
                        ["conditionStatus"] = "active", ["isRead"] = false, ["createdAt"] = now,
                        ["updatedAt"] = now, ["createdByUid"] = _session.Uid ?? String.Empty, ["isAdminBroadcast"] = false
                    };
                    mutations[notifId] = LocalMutation.Upsert("notifications_outbox", notifId, notification);
                }
                else if (!overdue && existing != null && String.Equals((string)existing["conditionStatus"], "active", StringComparison.OrdinalIgnoreCase))
                {
                    var resolved = (JObject)existing.DeepClone();
                    resolved["conditionStatus"] = "resolved";
                    resolved["updatedAt"] = now;
                    if (String.IsNullOrWhiteSpace((string)resolved["createdByUid"])) resolved["createdByUid"] = _session.Uid ?? String.Empty;
                    mutations[notifId] = LocalMutation.Upsert("notifications_outbox", notifId, resolved);
                }
            }
            // Resolve notifications whose journal entry was deleted or removed from the active set.
            foreach (var existing in current.Where(x => String.Equals((string)x["type"], "journal_overdue", StringComparison.OrdinalIgnoreCase) &&
                String.Equals((string)x["conditionStatus"], "active", StringComparison.OrdinalIgnoreCase)))
            {
                var notifId = (string)existing["id"] ?? String.Empty;
                if (notifId.Length == 0) continue;
                var entryId = (string)existing["targetId"] ?? (string)existing["entityId"] ?? String.Empty;
                JObject entry;
                if (!journalById.TryGetValue(entryId, out entry) || !isOverdue(entry))
                {
                    var resolved = (JObject)existing.DeepClone();
                    resolved["conditionStatus"] = "resolved";
                    resolved["updatedAt"] = now;
                    if (String.IsNullOrWhiteSpace((string)resolved["createdByUid"])) resolved["createdByUid"] = _session.Uid ?? String.Empty;
                    mutations[notifId] = LocalMutation.Upsert("notifications_outbox", notifId, resolved);
                }
            }

            // Match Android's weekly boundary and month-end announcement schedule.
            var recapsEnabled = MoneyMath.B(store, "smartRecapEnabled") && MoneyMath.B(store, "smartRecapNotifyEnabled");
            if (recapsEnabled)
            {
                var today = DateTime.Today;
                if (MoneyMath.B(store, "smartRecapWeeklyEnabled"))
                {
                    var rawEnd = ((string)store["smartRecapWeekEndDay"] ?? "FRIDAY").Trim().ToUpperInvariant();
                    DayOfWeek endDay;
                    if (!Enum.TryParse(rawEnd, true, out endDay) || !Enum.IsDefined(typeof(DayOfWeek), endDay)) endDay = DayOfWeek.Friday;
                    DateTime? weekEnd = today.DayOfWeek == endDay ? today : today.DayOfWeek == (DayOfWeek)(((int)endDay + 1) % 7) ? today.AddDays(-1) : (DateTime?)null;
                    if (weekEnd.HasValue)
                    {
                        var end = weekEnd.Value.Date;
                        var start = end.AddDays(-6);
                        var id = "smart_weekly_recap_" + end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        var weekStartText = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        var weekEndText = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        var recapExists = current.Any(x => String.Equals((string)x["type"], "smart_weekly_recap", StringComparison.OrdinalIgnoreCase) &&
                            String.Equals((string)x["targetId"], weekStartText, StringComparison.Ordinal) &&
                            String.Equals((string)x["entityId"], weekEndText, StringComparison.Ordinal));
                        if (!recapExists)
                        {
                            var notification = new JObject
                            {
                                ["id"] = id, ["type"] = "smart_weekly_recap", ["title"] = "الملخص الذكي الأسبوعي جاهز",
                                ["body"] = "الفترة: " + start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " إلى " + end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ". راجع صافي المبيعات والأصناف الأكثر حركة والتوصيات العملية.",
                                ["targetId"] = weekStartText, ["entityId"] = weekEndText,
                                ["entityType"] = "smart_recap", ["conditionStatus"] = "active", ["createdAt"] = now, ["isRead"] = false,
                                ["createdByUid"] = _session.Uid ?? String.Empty, ["isAdminBroadcast"] = false
                            };
                            mutations[id] = LocalMutation.Upsert("notifications_outbox", id, notification);
                        }
                    }
                }
                if (MoneyMath.B(store, "smartRecapMonthlyEnabled"))
                {
                    DateTime? monthEnd = today.Day == DateTime.DaysInMonth(today.Year, today.Month)
                        ? today : today.Day <= 2 ? new DateTime(today.Year, today.Month, 1).AddDays(-1) : (DateTime?)null;
                    if (monthEnd.HasValue)
                    {
                        var end = monthEnd.Value.Date;
                        var start = new DateTime(end.Year, end.Month, 1);
                        var id = "smart_monthly_recap_" + end.Year.ToString(CultureInfo.InvariantCulture) + "_" + end.Month.ToString(CultureInfo.InvariantCulture);
                        var monthStartText = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        var monthEndText = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        var recapExists = current.Any(x => String.Equals((string)x["type"], "smart_monthly_recap", StringComparison.OrdinalIgnoreCase) &&
                            String.Equals((string)x["targetId"], monthStartText, StringComparison.Ordinal) &&
                            String.Equals((string)x["entityId"], monthEndText, StringComparison.Ordinal));
                        if (!recapExists)
                        {
                            var notification = new JObject
                            {
                                ["id"] = id, ["type"] = "smart_monthly_recap", ["title"] = "الملخص الذكي الشهري جاهز",
                                ["body"] = "الفترة: " + start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " إلى " + end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ". يتضمن الملخص مبيعات الشهر ومقارنتها بالشهر السابق.",
                                ["targetId"] = monthStartText, ["entityId"] = monthEndText,
                                ["entityType"] = "smart_recap", ["conditionStatus"] = "active", ["createdAt"] = now, ["isRead"] = false,
                                ["createdByUid"] = _session.Uid ?? String.Empty, ["isAdminBroadcast"] = false
                            };
                            mutations[id] = LocalMutation.Upsert("notifications_outbox", id, notification);
                        }
                    }
                }
            }
            if (mutations.Count == 0) return false;
            _sync.CommitBatch(mutations.Values.ToList());
            return true;
        }

        private async Task HandleRemoteSessionRevocationAsync(string reason)
        {
            if (_closing || _handlingRemoteRevocation) return;
            _handlingRemoteRevocation = true;
            _timer.Stop();
            _securityWatchTimer.Stop();
            _notificationsTimer.Stop();
            _idleLockTimer.Stop();
            _closing = true;
            try { if (_sessions != null && !String.IsNullOrWhiteSpace(_session.Uid)) _sessions.RemoveSavedAccount(_session.Uid); } catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("RemoveSavedAccount failed: " + ex.Message); }
            try { await _sessions.SignOutAsync(_session, true); } catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("SignOutAsync failed: " + ex.Message); }
            MessageBox.Show(String.IsNullOrWhiteSpace(reason) ? "تم إلغاء صلاحية هذه الجلسة من قِبل المالك." : reason,
                "تم إيقاف الجلسة عن بُعد", MessageBoxButton.OK, MessageBoxImage.Warning);
            var login = new AuthWindow();
            login.Show();
            Close();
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
                var quarantinedCount = _local.GetQuarantinedCount();
                if (_syncHadWarning || quarantinedCount > 0)
                {
                    txtCloudStatus.Text = "● متصل جزئياً"; txtCloudStatus.Foreground = Brushes.Crimson;
                    if (quarantinedCount > 0 && !_syncHadWarning)
                        txtSyncError.Text = "توجد " + quarantinedCount + " عملية معزولة في الحجر المحلي بانتظار المراجعة.";
                    syncErrorBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    txtCloudStatus.Text = "● متصل"; txtCloudStatus.Foreground = BrushFromColor(Color.FromRgb(5, 150, 105));
                    syncErrorBanner.Visibility = Visibility.Collapsed;
                }
                txtPending.Text = quarantinedCount > 0
                    ? "معلق: " + _sync.PendingCount + " • معزول: " + quarantinedCount
                    : (_sync.PendingCount > 0 ? "تغييرات معلقة: " + _sync.PendingCount : "آخر تحديث: " + DateTime.Now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
                if (_section == "dashboard") await LoadDashboardAsync();
                else if (_section == "statistics") await LoadStatisticsAsync();
                else LoadRows();
            }
            catch (UnauthorizedAccessException ex)
            {
                txtCloudStatus.Text = "● تم إيقاف الجلسة"; txtCloudStatus.Foreground = Brushes.Crimson;
                await HandleRemoteSessionRevocationAsync(ex.Message);
            }
            catch (Exception ex)
            {
                var isOfflineTransport = IsLikelyOfflineError(ex);
                if (_session.IsOfflineSession)
                {
                    // The local trust lease keeps the existing workspace available. Cloud writes
                    // remain queued and must wait until token refresh + remote authorization succeed.
                    txtCloudStatus.Text = "● بانتظار المزامنة";
                    txtCloudStatus.Foreground = Brushes.DarkGoldenrod;
                    txtPending.Text = "جلسة محفوظة محلياً • معلق: " + _sync.PendingCount +
                        " • ستُراجع الصلاحيات عند عودة الإنترنت.";
                    txtSyncError.Text = "أنت داخل الجلسة المحفوظة محلياً. لم تُرسل أي تغييرات إلى السحابة أثناء انقطاع الاتصال.";
                    syncErrorBanner.Visibility = Visibility.Collapsed;
                }
                else if (isOfflineTransport)
                {
                    txtCloudStatus.Text = "● بانتظار المزامنة";
                    txtCloudStatus.Foreground = Brushes.DarkGoldenrod;
                    txtPending.Text = _sync.PendingCount > 0 ? "بانتظار الإنترنت • معلق: " + _sync.PendingCount : "بانتظار الإنترنت";
                    syncErrorBanner.Visibility = Visibility.Collapsed;
                }
                else
                {
                    txtCloudStatus.Text = "● غير متصل"; txtCloudStatus.Foreground = BrushFromColor(Color.FromRgb(225, 29, 72));
                    txtPending.Text = "محلي • معلّق " + _sync.PendingCount;
                    ShowSyncError(ex.GetBaseException() == null ? ex.Message : ex.GetBaseException().Message);
                    if (showErrors) txtSectionSubtitle.Text = "تعذر الاتصال بالسحابة: " + ex.Message;
                }
            }
            finally { _syncing = false; }
        }
        private void Sync_SyncCompleted(object sender, EventArgs e)
        {
            _notificationCacheReady = false;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closing) return;
                if (_syncHadWarning)
                {
                    txtCloudStatus.Text = "● متصل جزئياً"; txtCloudStatus.Foreground = Brushes.Crimson;
                    syncErrorBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    txtCloudStatus.Text = "● متصل"; txtCloudStatus.Foreground = BrushFromColor(Color.FromRgb(5, 150, 105));
                    syncErrorBanner.Visibility = Visibility.Collapsed;
                }
                txtPending.Text = _sync.PendingCount > 0 ? "تغييرات معلقة: " + _sync.PendingCount : "مزامن";
                UpdateNotificationButton();
            }));
        }
        private void Sync_SyncError(string message)
        {
            Dispatcher.BeginInvoke(new Action(() => { if (_closing) return; ShowSyncError(message); }));
        }
        private void Sync_SyncWarning(string message)
        {
            _syncHadWarning = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closing) return;
                txtCloudStatus.Text = "● متصل جزئياً"; txtCloudStatus.Foreground = Brushes.Crimson;
                txtSyncError.Text = message;
                syncErrorBanner.Visibility = Visibility.Visible;
                var qCount = _local.GetQuarantinedCount();
                txtPending.Text = qCount > 0
                    ? "معلق: " + _sync.PendingCount + " • معزول: " + qCount
                    : "معلق: " + _sync.PendingCount + " (مع تحذير مزامنة)";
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
                    catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                    try { Dispatcher.BeginInvoke(new Action(() => ShowSyncError("تعذر " + operation + ": " + error.Message))); }
                    catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                }
            }, TaskScheduler.Default);
        }

        private static bool IsLikelyOfflineError(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is FirebaseNetworkException ||
                    current is System.Net.Http.HttpRequestException ||
                    current is System.Net.Sockets.SocketException ||
                    current is System.Net.WebException ||
                    current is TimeoutException ||
                    current is System.Threading.Tasks.TaskCanceledException)
                    return true;
                var msg = current.Message ?? String.Empty;
                if (msg.IndexOf("could not be resolved", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("Unable to connect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("No connection", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static bool IsLikelyOfflineMessage(string message)
        {
            var msg = message ?? String.Empty;
            return msg.IndexOf("could not be resolved", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   msg.IndexOf("Unable to connect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   msg.IndexOf("No connection", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   msg.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   msg.IndexOf("تعذر الاتصال بخدمة Firebase", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   msg.IndexOf("بانتظار المزامنة", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void ShowSyncError(string message)
        {
            if (IsLikelyOfflineMessage(message))
            {
                txtCloudStatus.Text = "● بانتظار المزامنة";
                txtCloudStatus.Foreground = Brushes.DarkGoldenrod;
                syncErrorBanner.Visibility = Visibility.Collapsed;
                return;
            }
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
            var accountItem = new MenuItem { Header = "الحساب والملف الشخصي" };
            // نفس مسار القائمة الجانبية: الإعدادات ثم قسم الملف الشخصي، لأن "account_profile"
            // ليس قسماً مستقلاً في موجّه الصفحات.
            accountItem.Click += (s, args) => OpenAccountProfileSection();
            var switchItem = new MenuItem { Header = "تسجيل الدخول بحساب آخر" };
            switchItem.Click += (s, args) => SignInAgain_Click(this, new RoutedEventArgs());
            var signOutItem = new MenuItem { Header = "↪  تسجيل الخروج" };
            signOutItem.Click += (s, args) => SignOut_Click(this, new RoutedEventArgs());
            menu.Items.Add(accountItem);
            menu.Items.Add(switchItem);
            var savedAccounts = _sessions == null || (_session != null && _session.IsLocal)
                ? new List<JObject>() : _sessions.GetSavedAccounts();
            var savedAccountsItem = new MenuItem { Header = "⇄  التبديل إلى حساب محفوظ", IsEnabled = savedAccounts.Count > 0 };
            savedAccountsItem.Click += (s, args) => OpenSavedAccounts();
            menu.Items.Add(savedAccountsItem);
            var quickSaleItem = new MenuItem { Header = "⚡  البيع السريع العائم  (Ctrl+Shift+Q)", IsEnabled = HasPermission("create_sales") || HasPermission("edit_delete_sales") };
            quickSaleItem.Click += (s, args) => OpenQuickSale();
            menu.Items.Add(quickSaleItem);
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


        private bool _debtReminderChecked;

        /// <summary>موعد تذكير العملاء (أسبوعي / نهاية الشهر / تاريخ محدد) مرة واحدة يومياً.</summary>
        private void CheckScheduledDebtReminder()
        {
            if (_debtReminderChecked || !HasPermission("send_whatsapp") || !HasPermission("view_customers")) return;
            _debtReminderChecked = true;
            try
            {
                var store = ReadStore() ?? new JObject();
                var schedule = ((string)store["whatsappDebtReminderScheduleV60"] ?? "").Trim().ToLowerInvariant();
                var today = DateTime.Today;
                var iso = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var due = schedule == "specific_date" ? ((string)store["whatsappDebtReminderSpecificDateV60"] ?? "").Trim() == iso
                    : schedule == "weekly" ? (int)today.DayOfWeek + 1 == (int)MoneyMath.D(store, "whatsappDebtReminderWeekdayV60")
                    : schedule == "end_of_month" && today.Day == DateTime.DaysInMonth(today.Year, today.Month);
                if (!due || _local.GetMeta("debtReminderShown") == iso) return;
                _local.SetMeta("debtReminderShown", iso);
                if (MessageBox.Show("اليوم موعد تذكير العملاء بالمبالغ المستحقة. هل تريد فتح القائمة؟", "تذكير المستحقات",
                    MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes) OpenDebtReminders();
            }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Debt reminder check: " + ex); }
        }

        public void OpenDebtReminders()
        {
            if (!HasPermission("send_whatsapp") || !HasPermission("view_customers"))
            {
                MessageBox.Show("يلزم صلاحية عرض العملاء والإرسال عبر واتساب.", "تذكير المستحقات", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try { new DebtReminderWindow(_workspace) { Owner = this }.ShowDialog(); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تذكير المستحقات", ex, "تعذر فتح قائمة المستحقات. لم يتغيّر أي شيء في بياناتك."); }
        }

        private static readonly string[] DailyCustomerViewPermissions = { "view_daily_customers", "add_daily_customers", "edit_daily_customers", "delete_daily_customers", "add_payments", "manage_customers", "manage_accounts", "view_customers", "create_sales" };

        public void OpenDailyCustomers()
        {
            if (!HasAnyPermission(DailyCustomerViewPermissions))
            {
                MessageBox.Show("لا تملك صلاحية العملاء اليوميين.", "العملاء اليوميون", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            // نفس قواعد الصلاحيات في أندرويد.
            var manage = HasAnyPermission("add_payments", "manage_customers", "manage_accounts");
            var view = HasPermission("view_daily_customers");
            var permissions = new DailyCustomersPermissions
            {
                Add = HasAnyPermission(DailyCustomerViewPermissions),
                Edit = manage || view || HasPermission("edit_daily_customers"),
                Delete = manage || view || HasPermission("delete_daily_customers"),
                Pay = manage,
                Sell = manage,
                Export = HasAnyPermission("export_daily_customers_pdf", "export_share_pdf")
            };
            new DailyCustomersWindow(_workspace, _session == null ? String.Empty : _session.Name, permissions) { Owner = this }.ShowDialog();
        }

        private void OpenQuickSale()
        {
            if (!(HasPermission("create_sales") || HasPermission("edit_delete_sales")))
            {
                MessageBox.Show("لا تملك صلاحية إنشاء فواتير المبيعات.", "البيع السريع", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_quickSaleWindow != null)
            {
                if (_quickSaleWindow.IsVisible) { _quickSaleWindow.Activate(); return; }
                _quickSaleWindow = null;
            }
            _quickSaleWindow = new QuickSaleWindow(_workspace, _session == null ? String.Empty : _session.Name,
                HasPermission("manage_products"), HasPermission("view_product_cost")) { Owner = this };
            _quickSaleWindow.Closed += (s, e) => _quickSaleWindow = null;
            _quickSaleWindow.Show();
            _quickSaleWindow.Activate();
        }

        private void OpenSavedAccounts()
        {
            if (_sessions == null || _session == null || _session.IsLocal) return;
            var saved = _sessions.GetSavedAccounts();
            if (saved.Count == 0)
            {
                MessageBox.Show("لا توجد حسابات محفوظة على هذا الجهاز.", "الحسابات المحفوظة", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var picks = saved.Select(x => new SavedAccountPick(
                (string)x["uid"],
                (string)x["name"],
                (string)x["email"],
                (string)x["roleLabel"])).ToList();
            var dialog = new Window
            {
                Title = "التبديل إلى حساب محفوظ", Width = 440, Height = 410, MinWidth = 380, MinHeight = 300,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
                ResizeMode = ResizeMode.CanResize, FlowDirection = FlowDirection.RightToLeft,
                Background = BrushFromColor(Color.FromRgb(248, 246, 240)), FontFamily = new FontFamily("Segoe UI")
            };
            var root = new DockPanel { Margin = new Thickness(14) };
            var hint = new TextBlock { Text = "اختر الحساب. سيتم إعادة التحقق من الجلسة والصلاحيات قبل فتح بياناته.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8), Foreground = Brushes.DimGray };
            DockPanel.SetDock(hint, Dock.Top); root.Children.Add(hint);
            var list = new ListBox { ItemsSource = picks, DisplayMemberPath = "Display", SelectedIndex = 0, MinHeight = 180, Background = Brushes.White };
            root.Children.Add(list);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
            var choose = new Button { Content = "التبديل إلى الحساب", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(3), IsDefault = true, Background = BrushFromColor(Color.FromRgb(217, 164, 32)) };
            choose.Click += (s, e) => { if (list.SelectedItem != null) dialog.DialogResult = true; };
            var cancel = new Button { Content = "إلغاء", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(3), IsCancel = true };
            buttons.Children.Add(choose); buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons);
            dialog.Content = root;
            if (dialog.ShowDialog() != true) return;
            var selected = list.SelectedItem as SavedAccountPick;
            if (selected != null) SafeFireAndForget(SwitchToSavedAccountAsync(selected.Uid), "التبديل إلى الحساب المحفوظ");
        }

        private async Task SwitchToSavedAccountAsync(string uid)
        {
            if (_closing || _handlingRemoteRevocation || _signingOut || _switchingSavedAccount || _session == null || String.IsNullOrWhiteSpace(uid)) return;
            _switchingSavedAccount = true;
            try
            {
                var nextSession = await _sessions.RestoreSavedAccountAsync(uid);
                if (_closing || _handlingRemoteRevocation || _signingOut || nextSession == null ||
                    !String.Equals(nextSession.Uid, uid, StringComparison.Ordinal)) return;
                var scope = "room-" + (nextSession.OwnerRoomKey ?? nextSession.OwnerUid ?? nextSession.Uid) + "-user-" + nextSession.Uid;
                var nextLocal = new LocalStore(scope);
                if (PinLockWindow.IsPinEnabled(nextLocal))
                {
                    _showingPinDialog = true;
                    bool? gateResult;
                    try
                    {
                        var gate = new PinLockWindow(nextLocal, false, true) { Owner = this };
                        gateResult = gate.ShowDialog();
                    }
                    finally { _showingPinDialog = false; }
                    if (gateResult != true || _closing || _handlingRemoteRevocation || _signingOut) return;
                }
                // Re-check the account identity and shutdown/revocation state after the PIN modal returns.
                if (nextSession == null || !String.Equals(nextSession.Uid, uid, StringComparison.Ordinal) ||
                    _closing || _handlingRemoteRevocation || _signingOut) return;
                var nextSessions = _sessions.ForLocalStore(nextLocal);
                var nextSync = new CloudSyncService(_db, nextSessions, nextLocal);
                var nextWindow = new MainWindow(nextSession, nextSessions, nextSync, nextLocal, _db);
                try
                {
                    nextWindow.Show();
                    // Do not make the saved account authoritative until its replacement window
                    // was constructed and shown successfully. The current account remains usable
                    // if WPF rejects creation or presentation of the new window.
                    nextSessions.ActivateSessionAsCurrentAccount(nextSession);
                }
                catch
                {
                    try { nextWindow.Close(); }
                    catch (InvalidOperationException closeError) { System.Diagnostics.Trace.WriteLine("Failed to close partially shown account window: " + closeError.Message); }
                    throw;
                }
                _closing = true;
                Close();
            }
            catch (Exception ex)
            {
                ErrorReporter.ReportOperational("التبديل إلى حساب محفوظ", ex,
                    "تعذر استعادة الحساب. لم يتم إغلاق الحساب الحالي؛ تحقق من الاتصال أو سجّل الدخول مجدداً.");
            }
            finally { _switchingSavedAccount = false; }
        }

        private bool ConfirmSettingsBeforeExit()
        {
            var activeSettings = PageHost == null ? null : PageHost.Content as SettingsView;
            return activeSettings == null || activeSettings.ConfirmPendingChangesForNavigation();
        }

        /// <summary>
        /// الخروج من الحساب الحالي ثم فتح شاشة تسجيل الدخول بالحساب الآخر.
        /// في الوضع المحلي لا توجد جلسة سحابية، فالمطلوب هو تحرير الجلسة المحلية فقط.
        /// </summary>
        private async void SignInAgain_Click(object sender, RoutedEventArgs e)
        {
            if (_closing || _signingOut) return;
            if (!ConfirmSettingsBeforeExit()) return;
            if (MessageBox.Show("سيتم تسجيل الخروج من الحساب الحالي وفتح شاشة تسجيل الدخول من جديد. هل تريد المتابعة؟",
                    "تسجيل الدخول بحساب آخر", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _signingOut = true;
            _closing = true;
            CloseDrawer();
            _timer.Stop();
            _securityWatchTimer.Stop();
            _notificationsTimer.Stop();
            _idleLockTimer.Stop();
            if (!_session.IsLocal && _sessions != null) { try { await _sessions.SignOutAsync(_session); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            var login = new AuthWindow(); login.Show(); Close();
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
            else if (section == "sales" || section == "wholesale" || section == "purchases" || section == "returns" || section == "returnable" || section == "quotations" || section == "invoices") key = "invoices";
            else if (section == "statistics" || section == "reports" || section == "annualClosings" || section == "annualArchive") key = "statistics";
            else if (section == "transactions" || section == "dailyTransactions" || section == "dailyJournalEntries" || section == "dailyClosings" || section == "stockAdjustment" || section == "products" || section == "dailyClosingsAll") key = "operations";
            else if (section == "serviceOrders") key = "programming";
            else if (section == "printingCopyRecordsV31") key = "printing";
            var isOwner = _session != null && (_session.IsLocal || (_session.IsOwner && !_session.IsSubUser));
            btnTabDashboard.Visibility = Visibility.Visible;
            btnTabAccounts.Visibility = isOwner || HasAnyPermission("view_accounts", "manage_accounts", "view_customers", "manage_customers", "view_suppliers", "manage_suppliers", "view_statements", "add_payments", "manage_cashboxes", "view_annual_closing", "perform_annual_closing", "view_annual_archive") ? Visibility.Visible : Visibility.Collapsed;
            btnTabInvoices.Visibility = isOwner || HasAnyPermission("view_sales", "create_sales", "edit_delete_sales", "view_purchases", "create_purchases", "edit_delete_purchases", "manage_wholesale_sales", "manage_returns") ? Visibility.Visible : Visibility.Collapsed;
            btnTabStatistics.Visibility = isOwner || HasAnyPermission("view_statistics", "view_reports", "view_capital_report") ? Visibility.Visible : Visibility.Collapsed;
            btnTabOperations.Visibility = isOwner || HasAnyPermission("view_transactions", "view_reports", "view_sales", "view_purchases", "view_accounts", "view_customers", "manage_customers", "view_suppliers", "manage_suppliers", "view_statements", "add_payments", "manage_expenses", "manage_cashboxes", "manage_daily_journal", "view_daily_journal", "manage_daily_closing", "view_daily_closing", "manage_service_orders", "stock_adjustment", "view_capital_report", "view_products", "manage_products") ? Visibility.Visible : Visibility.Collapsed;
            btnTabProgramming.Visibility = isOwner || HasPermission("manage_service_orders") ? Visibility.Visible : Visibility.Collapsed;
            btnTabPrinting.Visibility = isOwner || HasPermission("manage_service_orders") ? Visibility.Visible : Visibility.Collapsed;
            // The annual-close action is a global top-bar shortcut, not buried in an unreachable status page.
            if (btnAnnualClosingQuick != null)
                btnAnnualClosingQuick.Visibility = (_session != null && _session.IsOwner && !_session.IsSubUser) || HasPermission("perform_annual_closing")
                    ? Visibility.Visible : Visibility.Collapsed;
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
            button.Background = active ? BrushFromColor(Color.FromRgb(0xD6, 0xA2, 0x2A)) : Brushes.Transparent;
            button.Foreground = active ? BrushFromColor(Color.FromRgb(0x1C, 0x14, 0x08)) : BrushFromColor(Color.FromRgb(0x1C, 0x24, 0x30));
            button.FontWeight = active ? FontWeights.Bold : FontWeights.SemiBold;
            // خط ذهبي رفيع أسفل التبويب النشط فقط: علامة واضحة وبلا ضجيج
            button.BorderThickness = new Thickness(0, 0, 0, active ? 3 : 0);
            button.BorderBrush = active ? BrushFromColor(Color.FromRgb(0x9C, 0x6F, 0x06)) : Brushes.Transparent;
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

        /// <summary>Opens the annual-close workspace. It never executes a close directly.</summary>
        private void AnnualClosingQuick_Click(object sender, RoutedEventArgs e)
        {
            Navigate("annualClosings");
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
            rootGrid.Background = _darkTheme ? BrushFromColor(Color.FromRgb(0x14, 0x1C, 0x26)) : BrushFromColor(Color.FromRgb(0xFB, 0xF7, 0xEF));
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
            UpdateTopNavigation(_section);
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
            return BrushFromColor((Color)ColorConverter.ConvertFromString(value));
        }

        private static Brush BrushFromColor(Color color)
        {
            var key = (color.A << 24) | (color.R << 16) | (color.G << 8) | color.B;
            lock (BrushCacheLock)
            {
                SolidColorBrush cached;
                if (FrozenBrushCache.TryGetValue(key, out cached)) return cached;
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                FrozenBrushCache[key] = brush;
                return brush;
            }
        }

        private void ApplyThemeRecursive(DependencyObject parent, bool insideDrawer = false)
        {
            if (parent == null) return;
            // The drawer uses a permanent navy surface, so preserve its white/gray text in both themes.
            insideDrawer = insideDrawer || Object.ReferenceEquals(parent, drawerPanel);
            var border = parent as Border;
            if (border != null && !insideDrawer && (IsBrush(border.Background, "#FFFFFFFF") || IsBrush(border.Background, "#FF1E293B")))
            {
                border.Background = _darkTheme ? BrushFromColor(Color.FromRgb(0x1F, 0x29, 0x36)) : Brushes.White;
                border.BorderBrush = _darkTheme ? BrushFromColor(Color.FromRgb(0x35, 0x40, 0x4E)) : BrushFromColor(Color.FromRgb(0xE9, 0xDF, 0xCC));
            }
            var text = parent as TextBlock;
            if (text != null && !insideDrawer)
            {
                if (IsBrush(text.Foreground, "#FF0F172A") || IsBrush(text.Foreground, "#FFFFFFFF")) text.Foreground = _darkTheme ? Brushes.White : BrushFromColor(Color.FromRgb(0x1C, 0x27, 0x33));
                else if (IsBrush(text.Foreground, "#FF475569") || IsBrush(text.Foreground, "#FF64748B") || IsBrush(text.Foreground, "#FFCBD5E1")) text.Foreground = _darkTheme ? BrushFromColor(Color.FromRgb(0xCB, 0xD5, 0xE1)) : BrushFromColor(Color.FromRgb(0x6E, 0x7B, 0x89));
            }
            var grid = parent as DataGrid;
            if (grid != null)
            {
                grid.Background = _darkTheme ? BrushFromColor(Color.FromRgb(0x1F, 0x29, 0x36)) : Brushes.White;
                grid.Foreground = _darkTheme ? Brushes.White : BrushFromColor(Color.FromRgb(0x1C, 0x27, 0x33));
                grid.RowBackground = _darkTheme ? BrushFromColor(Color.FromRgb(0x1F, 0x29, 0x36)) : Brushes.White;
                grid.AlternatingRowBackground = _darkTheme ? BrushFromColor(Color.FromRgb(0x14, 0x1C, 0x26)) : BrushFromColor(Color.FromRgb(0xFC, 0xF8, 0xF0));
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
                case "blue": return BrushFromColor(Color.FromRgb(0x3D, 0x6E, 0xA8));
                case "teal": return BrushFromColor(Color.FromRgb(0x1D, 0x9A, 0x8A));
                case "green": return BrushFromColor(Color.FromRgb(0x3E, 0x9E, 0x5C));
                case "purple": return BrushFromColor(Color.FromRgb(0x7B, 0x5C, 0xC4));
                default: return BrushFromColor(Color.FromRgb(0xD9, 0xA4, 0x20));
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
                case "dashboard": return _session != null;
                case "accounts": return HasAnyPermission("view_accounts", "manage_accounts", "view_customers", "manage_customers", "view_suppliers", "manage_suppliers", "view_statements", "add_payments", "manage_cashboxes", "view_annual_closing", "perform_annual_closing", "view_annual_archive");
                case "invoices": return HasAnyPermission("view_sales", "create_sales", "edit_delete_sales", "view_purchases", "create_purchases", "edit_delete_purchases", "manage_wholesale_sales", "manage_returns");
                case "sales": return HasAnyPermission("view_sales", "create_sales", "edit_delete_sales");
                case "wholesale": return HasAnyPermission("view_sales", "manage_wholesale_sales");
                case "purchases": return HasAnyPermission("view_purchases", "create_purchases", "edit_delete_purchases");
                case "returns": case "returnable": return HasAnyPermission("manage_returns", "view_sales", "view_purchases");
                case "quotations": return HasAnyPermission("view_sales", "create_sales", "edit_delete_sales");
                case "products": return HasAnyPermission("view_products", "manage_products", "stock_adjustment");
                case "stockAdjustment": return HasAnyPermission("stock_adjustment", "manage_products");
                case "transactions": return HasAnyPermission("view_transactions", "view_reports", "manage_daily_journal", "view_daily_journal", "manage_accounts", "view_accounts", "view_customers", "manage_customers", "view_suppliers", "manage_suppliers", "add_payments", "manage_expenses", "manage_cashboxes", "view_daily_closing", "manage_daily_closing", "view_sales", "view_purchases", "view_capital_report");
                case "dailyTransactions": return HasAnyPermission("view_transactions", "view_reports", "view_sales", "view_purchases", "view_accounts", "view_customers", "manage_customers", "view_suppliers", "manage_suppliers", "view_statements", "add_payments", "manage_expenses", "manage_cashboxes", "manage_daily_journal", "view_daily_journal", "manage_daily_closing", "view_daily_closing", "manage_service_orders", "stock_adjustment", "view_capital_report");
                case "dailyJournalEntries": return HasAnyPermission("view_daily_journal", "manage_daily_journal");
                case "dailyClosings": return HasAnyPermission("view_daily_closing", "manage_daily_closing");
                case "annualClosings": return HasAnyPermission("view_annual_closing", "perform_annual_closing");
                case "annualArchive": return HasPermission("view_annual_archive");
                case "serviceOrders": case "printingCopyRecordsV31": return HasPermission("manage_service_orders");
                case "reports": return HasAnyPermission("view_reports", "view_capital_report", "view_report_profit", "view_statistics");
                case "statistics": return HasAnyPermission("view_statistics", "view_reports", "view_capital_report");
                case "notifications": return HasPermission("view_notifications");
                case "account_profile": return _session != null;
                case "syncNow": return _session != null && !_session.IsLocal;
                case "settings": return _session != null;
                case "aiAssistant": return _session != null && (HasPermission("use_ai_assistant") || String.Equals(_aiHubMode, "info", StringComparison.Ordinal));
                case "infoCenter": return _session != null;
                case "teamChat": return _session != null && !_session.IsLocal;
                case "archiveManager": return HasPermission("manage_trash_archive");
                case "users": return _session != null && _session.IsOwner && !_session.IsSubUser && HasPermission("manage_users");
                case "devices": return _session != null;
                case "auditLogs": return _session != null && _session.IsOwner && !_session.IsSubUser;
                case "systemStatus": return _session != null;
                default: return false;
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
                        : CanOpenSection(tag);
                    var label = Convert.ToString(button.Content, CultureInfo.InvariantCulture) ?? "";
                    var matches = String.IsNullOrWhiteSpace(query) || label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || tag.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    button.Visibility = allowed && matches ? Visibility.Visible : Visibility.Collapsed;
                    if (button.Visibility == Visibility.Visible) anyVisible = true;
                    var active = String.Equals(tag, _section, StringComparison.Ordinal) ||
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
            if (target == "notifications")
            {
                CloseDrawer();
                OpenNotificationsCenter();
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
            if (target == "infoCenter")
            {
                _aiHubMode = "info";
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
        private AccountDetailWindow _accountDetailWindow;

        /// <summary>يُرجع صفحة كشف الحساب ويستعيد قائمة الحسابات كما كانت.</summary>
        private void ReturnFromAccountStatement()
        {
            var detail = _accountDetailWindow;
            _accountDetailWindow = null;
            _accountStatementPage = null;
            if (detail != null) { try { detail.Close(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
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
            catch (Exception animationError) { System.Diagnostics.Trace.TraceInformation("Optional page animation skipped: " + animationError.Message); }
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
            if (!ConfirmSettingsBeforeExit()) return;
            var target = _navigationHistory[_navigationHistory.Count - 1];
            _navigationHistory.RemoveAt(_navigationHistory.Count - 1);
            _navigatingBack = true;
            try { Navigate(target); }
            finally { _navigatingBack = false; }
        }

        private void Navigate(string section)
        {
            var requestedSection = String.IsNullOrWhiteSpace(section) ? "dashboard" : section;
            if (PageHost != null && PageHost.Content is AIHubView)
            {
                var abandonedAiRequest = System.Threading.Interlocked.Exchange(ref _aiRequestCancellation, null);
                if (abandonedAiRequest != null) { try { abandonedAiRequest.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            }
            if (String.Equals(requestedSection, "warehouses", StringComparison.OrdinalIgnoreCase)) requestedSection = "products";
            var activeSettings = PageHost == null ? null : PageHost.Content as SettingsView;
            if (activeSettings != null && !String.Equals(requestedSection, "settings", StringComparison.Ordinal))
            {
                if (!activeSettings.ConfirmPendingChangesForNavigation()) return;
                _lastSettingsPageId = activeSettings.SelectedSection;
            }
            if (!CanOpenSection(requestedSection))
            {
                MessageBox.Show("لا تملك الصلاحية اللازمة لفتح هذا القسم.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning);
                if (_session == null) return;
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
            if (!String.Equals(_section, requestedSection, StringComparison.Ordinal))
            {
                if (_dashboardLoadCancellation != null) { try { _dashboardLoadCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
                if (_statisticsLoadCancellation != null) { try { _statisticsLoadCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
                if (_reportCancellation != null) { try { _reportCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
                if (_archiveLoadCancellation != null) { try { _archiveLoadCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
                if (_rowsLoadCancellation != null) { try { _rowsLoadCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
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
            if (_section == "annualClosings" && !HasAnyPermission("view_annual_closing", "perform_annual_closing"))
            { MessageBox.Show("لا تملك صلاحية عرض أو تنفيذ الإغلاق السنوي.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); _section = "dashboard"; }
            if (_section == "annualArchive" && !HasPermission("view_annual_archive"))
            { MessageBox.Show("لا تملك صلاحية عرض الأرشيف السنوي.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); _section = "dashboard"; }
            txtSearch.Text = "";
            if (_searchDebounceTimer != null) _searchDebounceTimer.Stop();
            SetWorkspaceDateRange("", "");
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
            var specializedPage = _section == "dashboard" || _section == "statistics" || _section == "aiAssistant" || _section == "teamChat" || _section == "archiveManager" || _section == "systemStatus" || _section == "settings" || _section == "reports" || _section == "serviceOrders" || _section == "printingCopyRecordsV31" || _section == "products" || _section == "annualClosings" || _section == "annualArchive";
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
                case "returns": _collection = "transactions"; _sectionTitle("المرتجعات المنفذة", "سجل المرتجعات التي تم ترحيلها فعلياً وربطها بالفواتير الأصلية"); break;
                case "returnable": _collection = "invoices"; _sectionTitle("فواتير قابلة للإرجاع", "اختر فاتورة بيع أو شراء لتنفيذ مرتجع جزئي أو كامل"); break;
                case "quotations": _collection = "quotations"; _sectionTitle("عروض الأسعار", "عروض الأسعار لا ترحّل مخزوناً قبل التحويل"); break;
                case "invoices": _collection = "invoices"; _sectionTitle("الفواتير", "البيع والجملة والشراء والمرتجعات والعروض"); break;
                case "accounts": _collection = "accounts"; _sectionTitle("الحسابات المالية", "الفئات المالية والأرصدة من القيود"); break;
                case "products": _collection = "products"; _productsArchivedMode = false; _sectionTitle("المنتجات والمخزون", "الأصناف والفئات والمخازن والباركود والكميات والأسعار"); break;
                case "stockAdjustment": _collection = "stockAdjustments"; _sectionTitle("التسوية الجردية", "التسويات المخزنية السابقة والجديدة"); break;
                case "transactions": _collection = "transactions"; _sectionTitle("القيود المحاسبية", "القيود المزدوجة اليدوية والسندات القابلة للتحرير"); break;
                case "dailyTransactions": _collection = "transactions"; _sectionTitle("المعاملات اليومية", "سجل موحّد للعمليات المالية الفعلية خلال الفترة المحددة"); break;
                case "dailyJournalEntries": _collection = "dailyJournalEntries"; _sectionTitle("دفتر اليومية", "تذكيرات والتزامات يومية مستقلة عن القيود المالية"); break;
                case "dailyClosings": _collection = "dailyClosings"; _sectionTitle("الإقفالات اليومية", "سجلات الإقفال اليومية"); break;
                case "serviceOrders": _collection = "serviceOrders"; _sectionTitle("طلبات البرمجة والصيانة", "سجلات طلبات الخدمة"); break;
                case "printingCopyRecordsV31": _collection = "printingCopyRecordsV31"; _sectionTitle("الطباعة والتصوير", "سجلات عمليات الطباعة والتصوير"); break;
                case "users": _collection = "users"; _sectionTitle("المستخدمون والصلاحيات", "مستخدمو الغرفة السحابية"); break;
                case "devices": _collection = (_session != null && _session.IsSubUser) ? "user_devices" : "devices"; _sectionTitle("الأجهزة المتصلة", "الأجهزة المسجلة في الغرفة السحابية"); break;
                case "auditLogs": _collection = "auditLogs"; _sectionTitle("سجل التدقيق", "العمليات الإدارية المسجلة"); break;
                case "annualClosings": _collection = ""; _sectionTitle("الإغلاق السنوي", "مراجعة الجاهزية، معاينة الترحيل، ثم تأكيد إقفال السنة"); break;
                case "annualArchive": _collection = ""; _sectionTitle("الأرشيف السنوي", "سجلات السنوات المغلقة والفواتير والحسابات والحركات المرحلة"); break;
                case "settings": _collection = "store"; _sectionTitle("الإعدادات", "إعدادات المحل والحساب المحلي"); break;
                case "reports": _collection = "transactions"; _sectionTitle("التقارير", "18 نوع تقرير محلي؛ دقة كل مؤشر تعتمد على اكتمال سجلات المصدر المستوردة"); break;
                case "aiAssistant": _collection = ""; _sectionTitle("المساعد الذكي", "تحليل محاسبي محلي أو عبر مزود خارجي تختاره من الإعدادات"); break;
                case "teamChat": _collection = ""; _sectionTitle("محادثات الفريق", "المجموعة العامة والمحادثات الخاصة المتوافقة مع أندرويد"); break;
                case "archiveManager": _collection = ""; _sectionTitle("مدير الأرشيف المركزي", "استعراض واستعادة السجلات المؤرشفة مع حماية القيود والمخزون"); break;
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
            var annualCenterPage = page as AnnualClosingCenterView;
            if (annualCenterPage != null) SafeFireAndForget(LoadAnnualClosingCenterAsync(annualCenterPage), "تحميل الإغلاق والأرشيف السنوي");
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

            UpdateActionButtonsForCurrentSection();
        }

        private void ApplyCurrentPagePermissions()
        {
            if (PageHost == null || PageHost.Content == null || _session == null) return;
            var products = PageHost.Content as ProductsView;
            if (products != null)
                products.SetPermissions(HasPermission("manage_products"), HasPermission("view_product_cost"),
                    HasPermission("stock_adjustment"), HasPermission("export_share_pdf"));

            var reports = PageHost.Content as ReportsView;
            if (reports != null)
            {
                var previousKey = reports.SelectedReportKey;
                reports.ApplyReportPermissions(HasPermission("view_reports"), HasPermission("view_capital_report"),
                    HasPermission("manage_cashboxes"), HasPermission("view_report_profit"));
                if (!String.Equals(previousKey, reports.SelectedReportKey, StringComparison.Ordinal))
                    RunActiveReport(reports); // Clear a result whose report access was just revoked.
            }

            var dashboard = PageHost.Content as DashboardView;
            if (dashboard != null)
                dashboard.SetSectionPermissions(
                    HasAnyPermission("view_daily_journal", "manage_daily_journal"),
                    HasAnyPermission("view_transactions", "view_reports", "view_sales", "view_purchases", "view_accounts", "view_statements", "add_payments", "manage_expenses", "manage_cashboxes", "manage_daily_journal", "view_daily_journal", "manage_daily_closing", "view_daily_closing", "manage_service_orders", "stock_adjustment", "view_capital_report"),
                    HasAnyPermission("view_daily_closing", "manage_daily_closing"));

            var statistics = PageHost.Content as StatisticsView;
            if (statistics != null) statistics.SetAccessAllowed(CanOpenSection("statistics"));

            var archive = PageHost.Content as ArchiveManagerView;
            if (archive != null) archive.SetCanManageArchive(HasPermission("manage_trash_archive"));

            var aiHub = PageHost.Content as AIHubView;
            if (aiHub != null)
                aiHub.SetAiAccess(HasPermission("use_ai_assistant"));

            var settings = PageHost.Content as SettingsView;
            if (settings != null)
                settings.SetSectionPermissions(_session != null && (!_session.IsSubUser || _session.IsOwner),
                    HasPermission("manage_trash_archive"), _session != null, // النسخ الاحتياطي متاح لكل مستخدم مسجل

                    _session != null,
                    _session != null && (!_session.IsSubUser || _session.IsOwner || HasPermission("access_settings")),
                    HasAnyPermission("send_whatsapp", "access_whatsapp_settings", "edit_whatsapp_templates"), HasPermission("view_notifications"));
        }

        private void UpdateActionButtonsForCurrentSection()
        {
            if (_session == null) return;
            if (btnExport != null) btnExport.IsEnabled = _session.Can("export_share_pdf");
            var invoiceCreate = _section == "sales" ? HasAnyPermission("create_sales", "edit_delete_sales") :
                _section == "wholesale" ? HasPermission("manage_wholesale_sales") :
                _section == "purchases" ? HasAnyPermission("create_purchases", "edit_delete_purchases") :
                _section == "returnable" ? HasPermission("manage_returns") : false;
            var canCreateQuotation = _section == "quotations" && (HasPermission("create_sales") || HasPermission("edit_delete_sales"));
            var canCreateAccount = _section == "accounts" && CanCreateAccountInSelectedCategory();
            var canManageJournal = _section == "dailyJournalEntries" && HasPermission("manage_daily_journal");
            var canCreateAccountingEntry = _section == "transactions" && HasPermission("manage_accounts");
            btnNew.IsEnabled = (_collection == "products" && _section == "products" && HasPermission("manage_products")) || (_collection == "invoices" && invoiceCreate) || canCreateQuotation || canCreateAccount || canManageJournal || canCreateAccountingEntry;
            btnNew.Content = _section == "returnable" ? "إنشاء مرتجع للفاتورة المحددة" : _section == "returns" ? "سجل المرتجعات" : _section == "wholesale" ? "فاتورة جملة جديدة" : _collection == "invoices" ? "فاتورة جديدة" : _collection == "quotations" ? "عرض سعر جديد" : _collection == "accounts" ? "حساب جديد" : _section == "transactions" ? "قيد محاسبي جديد" : _section == "dailyJournalEntries" ? "تذكير يومية جديد" : "إضافة صنف جديد";
            // سجل المرتجعات المنفذة للعرض فقط؛ إنشاء المرتجع يتم من تبويب الفواتير القابلة للإرجاع.
            btnNew.Visibility = _section == "dailyTransactions" || _section == "returns" ? Visibility.Collapsed : Visibility.Visible;
            btnConvertQuotation.Visibility = _collection == "quotations" ? Visibility.Visible : Visibility.Collapsed;
            btnConvertQuotation.IsEnabled = false;
            btnVoucher.Visibility = _section == "accounts" ? Visibility.Visible : Visibility.Collapsed;
            // شاشات المعاملات والحسابات لها أدواتها الخاصة داخل الصفحة، فلا زر حذف مكرر في الشريط.
            btnDelete.Visibility = _section == "dailyTransactions" || _section == "accounts" ? Visibility.Collapsed : Visibility.Visible;
            btnStockAdjust.Visibility = (_section == "products" || _section == "stockAdjustment") && HasPermission("stock_adjustment") ? Visibility.Visible : Visibility.Collapsed;
            btnSettleJournal.Visibility = _section == "dailyJournalEntries" && HasPermission("manage_daily_journal") ? Visibility.Visible : Visibility.Collapsed;
            btnArchiveJournal.Visibility = _section == "dailyJournalEntries" && HasPermission("manage_daily_journal") ? Visibility.Visible : Visibility.Collapsed;
            btnKickDevice.Visibility = !_session.IsLocal && _section == "devices" && ((_session.IsOwner && !_session.IsSubUser) || _session.IsSubUser) ? Visibility.Visible : Visibility.Collapsed;
            btnKickDevice.Content = _session.IsSubUser ? "إلغاء تسجيل جهازي" : "طرد الجهاز المحدد";
            btnEditClosing.Visibility = _section == "dailyClosings" && HasPermission("manage_daily_closing") ? Visibility.Visible : Visibility.Collapsed;
            btnArchiveClosing.Visibility = _section == "dailyClosings" && HasPermission("manage_daily_closing") ? Visibility.Visible : Visibility.Collapsed;
            btnDeleteClosing.Visibility = _section == "dailyClosings" && (_session != null && (_session.IsLocal || (_session.IsOwner && !_session.IsSubUser) || HasPermission("delete_daily_closing"))) ? Visibility.Visible : Visibility.Collapsed;
            btnVoucher.IsEnabled = _section == "accounts" && HasPermission("add_payments");
            var ownerSecurityVisible = !_session.IsLocal && _section == "settings" && _session.IsOwner && !_session.IsSubUser;
            btnWipe.Visibility = ownerSecurityVisible ? Visibility.Visible : Visibility.Collapsed;
            btnDeleteOwner.Visibility = ownerSecurityVisible ? Visibility.Visible : Visibility.Collapsed;
            btnEdit.IsEnabled = false;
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
                case "sales": case "wholesale": case "purchases": case "returns": case "returnable": case "quotations": case "invoices": return new InvoicesView();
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
                case "teamChat":
                    var chatView = new TeamChatView(_session, _sessions, _db, _pendingChatConvType, _pendingChatConvId, _pendingChatPeerId);
                    _pendingChatConvType = _pendingChatConvId = _pendingChatPeerId = String.Empty;
                    return chatView;
                case "archiveManager": return new ArchiveManagerView();
                case "annualClosings": return new AnnualClosingCenterView(false);
                case "annualArchive": return new AnnualClosingCenterView(true);
                case "systemStatus": case "users": case "devices": case "auditLogs": return new StatusView();
                default: return new StatusView();
            }
        }

        private string BuildPermissionFilteredAiContext(string context, IList<JObject> accounts)
        {
            var isOwner = _session != null && _session.IsOwner && !_session.IsSubUser;
            var canViewReports = isOwner || (_session != null && _session.Can("view_reports"));
            if (!canViewReports) return "لا يتوفر ملخص مالي خارجي لأن صلاحية عرض التقارير غير ممنوحة لهذا المستخدم.";
            var canViewProfit = isOwner || (_session != null && _session.HasProfitReportAccess());
            // Android AI context permits cashbox/bank/wallet balances only with manage_cashboxes.
            // view_accounts can be implied by customer/supplier access and must not expose liquidity.
            var canViewCash = isOwner || (_session != null && _session.Can("manage_cashboxes"));
            var canViewCost = isOwner || (_session != null && _session.Can("view_product_cost"));
            var canViewCustomers = isOwner || (_session != null && _session.HasCustomerAccess());
            var lines = (context ?? String.Empty).Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            var safeLines = new List<string>();
            foreach (var line in lines)
            {
                var lower = line ?? String.Empty;
                if (!canViewProfit && ContainsAny(lower, "ربح", "خسارة", "المصروف", "صافي النتيجة", "هامش")) continue;
                if (!canViewCost && ContainsAny(lower, "تكلفة", "تكاليف", "هامش الربح", "مجمل الربح")) continue;
                if (!canViewCash && ContainsAny(lower, "السيولة", "الصندوق", "البنك", "المحفظة", "أوعية السيولة", "النقد")) continue;
                if (!canViewCustomers && ContainsAny(lower, "العملاء", "الديون", "مستحقات العملاء")) continue;
                safeLines.Add(line);
            }
            return SanitizeExternalAiText(String.Join("\n", safeLines), accounts);
        }

        private static bool ContainsAny(string value, params string[] terms)
        {
            return terms.Any(term => value.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static string SanitizeExternalAiText(string value, IList<JObject> accounts)
        {
            var result = value ?? String.Empty;
            foreach (var account in accounts ?? new List<JObject>())
            {
                if (account == null) continue;
                foreach (var key in new[] { "name", "phone", "whatsapp", "email", "accountNumber" })
                {
                    var sensitive = (string)account[key];
                    if (String.IsNullOrWhiteSpace(sensitive) || sensitive.Trim().Length < 2) continue;
                    result = result.Replace(sensitive.Trim(), "[بيانات محجوبة]");
                }
            }
            try { result = System.Text.RegularExpressions.Regex.Replace(result, @"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", "[بريد محجوب]", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)); }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { result = String.Empty; }
            try { result = System.Text.RegularExpressions.Regex.Replace(result, @"(?<!\d)(?:\+?\d|[٠-٩۰-۹])(?:[\d٠-٩۰-۹\s().-]{6,})[\d٠-٩۰-۹](?!\d)", "[رقم محجوب]", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(100)); }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { result = String.Empty; }
            return result;
        }

        private async Task AskAssistantAsync(AIHubView hub, string prompt)
        {
            var requestCancellation = new System.Threading.CancellationTokenSource();
            var previousCancellation = System.Threading.Interlocked.Exchange(ref _aiRequestCancellation, requestCancellation);
            if (previousCancellation != null) { try { previousCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            var token = requestCancellation.Token;
            try
            {
                AiLocalSnapshot localSnapshot;
                try
                {
                    // Collection reads and local analysis stay off the WPF dispatcher and can be cancelled.
                    localSnapshot = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        var store = _workspace.ReadStore();
                        var accounts = _workspace.ReadCollection("accounts");
                        var transactions = _workspace.ReadCollection("transactions");
                        var invoices = _workspace.ReadCollection("invoices");
                        var products = _workspace.ReadCollection("products");
                        token.ThrowIfCancellationRequested();
                        var answer = LocalAssistantEngine.Answer(prompt, accounts, transactions, invoices, products, _workspace.ReadCollection("stockMovements"),
                            _workspace.ReadCollection("serviceOrders"), _workspace.ReadCollection("printingCopyRecordsV31"), store, _workspace.ReadCollection("dailyClosings"));
                        token.ThrowIfCancellationRequested();
                        return new AiLocalSnapshot { Store = store, Answer = answer, Accounts = accounts };
                    }, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    await Dispatcher.InvokeAsync(() => { if (!_closing && ReferenceEquals(PageHost.Content, hub)) hub.AddAnswer("تعذر إعداد التحليل المحلي: " + ex.Message, "المساعد المحلي"); });
                    return;
                }

                token.ThrowIfCancellationRequested();
                var localAnswer = localSnapshot == null ? "تعذر إعداد التحليل المحلي." : (localSnapshot.Answer ?? String.Empty);
                try
                {
                    var settings = localSnapshot == null || localSnapshot.Store == null ? new JObject() : localSnapshot.Store;
                    var rawProvider = ((string)settings["aiProviderMode"] ?? (string)settings["aiProvider"] ?? String.Empty).Trim();
                    var rawModel = ((string)settings["aiSelectedModel"] ?? (string)settings["aiModel"] ?? String.Empty).Trim();
                    var apiKey = ReadEffectiveAiApiKey(settings);
                    var hasApiKey = !String.IsNullOrWhiteSpace(apiKey);
                    var explicitLocal = String.Equals(rawProvider, "local", StringComparison.OrdinalIgnoreCase);
                    var enabled = hasApiKey && !explicitLocal;
                    if (!enabled && settings["aiEnabled"] != null)
                    {
                        var explicitEnabled = settings["aiEnabled"].Type == JTokenType.Boolean
                            ? settings["aiEnabled"].Value<bool>()
                            : String.Equals(settings["aiEnabled"].ToString(), "1", StringComparison.OrdinalIgnoreCase) ||
                              String.Equals(settings["aiEnabled"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
                        enabled = explicitEnabled && !explicitLocal;
                    }
                    if (!enabled)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (!_closing && ReferenceEquals(PageHost.Content, hub))
                            {
                                hub.SetAiStatus("تحليل محلي");
                                hub.AddAnswer(localAnswer, "المساعد المحلي");
                            }
                        });
                        return;
                    }
                    if (!hasApiKey)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (!_closing && ReferenceEquals(PageHost.Content, hub))
                            {
                                hub.SetAiStatus("تحليل محلي");
                                hub.AddAnswer(localAnswer + "\n\nالمساعد الخارجي غير متصل: أضف مفتاح API للمزود المحدد في إعدادات المساعد.", "تحليل محلي - المفتاح غير مضبوط");
                            }
                        });
                        return;
                    }
                    var safePrompt = SanitizeExternalAiText(prompt, localSnapshot == null ? null : localSnapshot.Accounts);
                    var safeContext = BuildPermissionFilteredAiContext(localAnswer, localSnapshot == null ? null : localSnapshot.Accounts);
                    var keyChain = BuildAiProviderChain(settings, rawProvider, rawModel);
                    var aiClient = new AiProviderService();
                    string remote = null;
                    string usedProvider = null;
                    foreach (var entry in keyChain)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            await Dispatcher.InvokeAsync(() =>
                            {
                                if (!_closing && ReferenceEquals(PageHost.Content, hub))
                                    hub.SetAiStatus("ذكاء اصطناعي: " + entry.Item1);
                            });
                            remote = await aiClient.AskAsync(entry.Item1, entry.Item2, entry.Item3,
                                safePrompt, "التحليل المحلي المختصر: " + safeContext, token).ConfigureAwait(false);
                            usedProvider = entry.Item1;
                            if (!String.IsNullOrWhiteSpace(remote)) break;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception providerEx)
                        {
                            System.Diagnostics.Trace.TraceWarning("AI failover skipped " + entry.Item1 + ": " + providerEx.Message);
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    if (!String.IsNullOrWhiteSpace(remote))
                    {
                        await Dispatcher.InvokeAsync(() => { if (!_closing && ReferenceEquals(PageHost.Content, hub)) hub.AddAnswer(remote, "مساعد " + usedProvider); });
                    }
                    else
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (!_closing && ReferenceEquals(PageHost.Content, hub))
                            {
                                hub.SetAiStatus("تحليل محلي");
                                hub.AddAnswer(localAnswer, "المساعد المحلي");
                            }
                        });
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested)
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (!_closing && ReferenceEquals(PageHost.Content, hub))
                            {
                                hub.SetAiStatus("تحليل محلي");
                                hub.AddAnswer(localAnswer, "المساعد المحلي");
                            }
                        });
                }
            }
            finally
            {
                if (Object.ReferenceEquals(System.Threading.Interlocked.CompareExchange(ref _aiRequestCancellation, null, requestCancellation), requestCancellation))
                {
                    try { await Dispatcher.InvokeAsync(() => { if (!_closing && ReferenceEquals(PageHost.Content, hub)) hub.SetBusy(false); }); }
                    catch (InvalidOperationException dispatchError) { System.Diagnostics.Trace.TraceInformation("AI busy-state dispatch skipped during shutdown: " + dispatchError.Message); }
                }
                requestCancellation.Dispose();
            }
        }

        private async Task RefreshArchiveAsync(ArchiveManagerView archive)
        {
            if (_closing || archive == null) return;
            if (_archiveLoadCancellation != null) { try { _archiveLoadCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            var cancellation = new System.Threading.CancellationTokenSource();
            _archiveLoadCancellation = cancellation;
            var token = cancellation.Token;
            var generation = ++_archiveLoadGeneration;
            try
            {
                var records = await Task.Run(() => BuildArchiveRecords(token), token);
                if (_closing || token.IsCancellationRequested || generation != _archiveLoadGeneration || !Object.ReferenceEquals(PageHost.Content, archive)) return;
                archive.SetRecords(records);
            }
            catch (OperationCanceledException cancelError) { System.Diagnostics.Trace.TraceInformation("Background operation cancelled: " + cancelError.Message); }
            catch (Exception ex)
            {
                if (!_closing && generation == _archiveLoadGeneration)
                    Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تحميل الأرشيف", ex, "تعذر تحميل الأرشيف. لم يتغيّر أي سجل.");
            }
            finally
            {
                if (Object.ReferenceEquals(_archiveLoadCancellation, cancellation)) _archiveLoadCancellation = null;
                cancellation.Dispose();
            }
        }

        private System.Collections.Generic.IList<ArchiveRecord> BuildArchiveRecords(System.Threading.CancellationToken cancellationToken)
        {
            var accounts = ReadObjects("accounts", cancellationToken);
            var invoices = ReadObjects("invoices", cancellationToken);
            var products = ReadObjects("products", cancellationToken);
            var transactions = ReadObjects("transactions", cancellationToken);
            var journals = ReadObjects("dailyJournalEntries", cancellationToken);
            var closings = ReadObjects("dailyClosings", cancellationToken);
            var serviceOrders = ReadObjects("serviceOrders", cancellationToken);
            var result = new System.Collections.Generic.List<ArchiveRecord>();
            var processed = 0;
            Action<string, string, System.Collections.Generic.IEnumerable<JObject>, Func<JObject, string>, Func<JObject, bool>, Func<JObject, string>> add =
                (type, label, rows, name, canRestore, reason) =>
                {
                    foreach (var row in rows ?? new JObject[0])
                    {
                        if ((processed++ & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                        if (!MoneyMath.B(row, "isArchived") && !MoneyMath.B(row, "isDeleted")) continue;
                        var deleted = MoneyMath.B(row, "isDeleted");
                        var allowed = canRestore != null && canRestore(row);
                        var why = allowed ? "" : reason == null ? "استعادة هذا السجل غير مدعومة بأمان حالياً." : reason(row);
                        var hardDeleteAllowed = CanManageArchiveEntity(type, row);
                        var hardDeleteReason = hardDeleteAllowed
                            ? "متاح بعد فحص الارتباطات ومنع تغيير التاريخ المحاسبي."
                            : "لا تملك صلاحية حذف هذا النوع نهائياً.";
                        if (deleted) hardDeleteReason = "السجل محذوف منطقياً بالفعل؛ لا يمكن حذفه مرة أخرى.";
                        result.Add(new ArchiveRecord
                        {
                            EntityType = type, TypeLabel = label, Id = (string)row["id"] ?? "", Name = name == null ? (string)row["id"] ?? "—" : name(row),
                            Date = ArchiveDateText(row), Status = deleted ? "محذوف منطقياً" : "مؤرشف",
                            RestoreAllowed = allowed, RestoreReason = why,
                            HardDeleteAllowed = hardDeleteAllowed && !deleted && MoneyMath.B(row, "isArchived"), HardDeleteReason = hardDeleteReason
                        });
                    }
                };
            add("account", "حساب", accounts, x => (string)x["name"] ?? (string)x["id"], x => MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isDeleted") && CanRestoreArchiveEntity("account", x), x => "استعادة الحسابات المحذوفة منطقياً غير مدعومة هنا.");
            add("invoice", "فاتورة", invoices, x => (string)x["number"] ?? (string)x["partyName"] ?? (string)x["id"],
                x => MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isDeleted") && CanRestoreArchiveEntity("invoice", x),
                x => "استعادة الفاتورة تتطلب إدارة الأرشيف وصلاحية نوع الفاتورة، وسيُرفض التنفيذ عند وجود ارتباط غير آمن.");
            add("product", "صنف", products, x => (string)x["name"] ?? (string)x["id"], x => (MoneyMath.B(x, "isArchived") || MoneyMath.B(x, "isDeleted")) && CanRestoreArchiveEntity("product", x), x => "استعادة الصنف تتطلب صلاحية إدارة الأرشيف وإدارة الأصناف.");
            add("transaction", "حركة", transactions, x => (string)x["description"] ?? (string)x["typeLabel"] ?? (string)x["id"], x =>
                {
                    var t = (string)x["type"] ?? "";
                    return MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isDeleted") && CanRestoreArchiveEntity("transaction", x) && String.IsNullOrWhiteSpace((string)x["invoiceId"]) && String.IsNullOrWhiteSpace((string)x["dailyClosingId"]) &&
                        (String.Equals(t, "manual_journal", StringComparison.OrdinalIgnoreCase) || String.Equals(t, "voucher_receipt", StringComparison.OrdinalIgnoreCase) || String.Equals(t, "voucher_payment", StringComparison.OrdinalIgnoreCase) || String.Equals(t, "customer_payout", StringComparison.OrdinalIgnoreCase) || String.Equals(t, "customer_payment", StringComparison.OrdinalIgnoreCase) || String.Equals(t, "supplier_credit_lahu", StringComparison.OrdinalIgnoreCase) || String.Equals(t, "supplier_payment", StringComparison.OrdinalIgnoreCase) || String.Equals(t, "capital_add", StringComparison.OrdinalIgnoreCase) || String.Equals(t, "capital_withdraw", StringComparison.OrdinalIgnoreCase) || String.Equals(t, "expense", StringComparison.OrdinalIgnoreCase) || String.Equals(t, "daily_expense", StringComparison.OrdinalIgnoreCase) || String.Equals(t, "expense_refund", StringComparison.OrdinalIgnoreCase));
                }, x => "لا تستعد حركة مرتبطة بفاتورة أو إغلاق أو صادرة عن مصدر آخر منفردة.");
            add("daily_journal", "دفتر يومية", journals, x => (string)x["title"] ?? (string)x["details"] ?? (string)x["id"], x => MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isDeleted") && CanRestoreArchiveEntity("daily_journal", x), x => "استعادة دفتر اليومية تتطلب صلاحية إدارة اليومية والأرشيف.");
            add("daily_closing", "إغلاق يومي", closings, x => (string)x["cashboxName"] ?? (string)x["date"] ?? (string)x["id"], x => MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isDeleted") && CanRestoreArchiveEntity("daily_closing", x), x => "استعادة الإغلاق اليومي تتطلب صلاحية إدارة الإغلاقات والأرشيف.");
            add("service_order", "طلب خدمة", serviceOrders, x => (string)x["number"] ?? (string)x["title"] ?? (string)x["id"], x =>
                (MoneyMath.B(x, "isArchived") || MoneyMath.B(x, "isDeleted")) && CanRestoreArchiveEntity("service_order", x),
                x => "استعادة طلب الخدمة تتطلب صلاحية إدارة الأرشيف وطلبات الخدمة لإعادة بناء فاتورة الخدمات عند الحاجة.");
            cancellationToken.ThrowIfCancellationRequested();
            return result.OrderBy(x => x.TypeLabel, StringComparer.CurrentCulture).ThenBy(x => x.Date, StringComparer.Ordinal).ToList();
        }

        private JObject FindArchiveEntityRow(ArchiveRecord item)
        {
            if (item == null) return null;
            string collection;
            switch (item.EntityType)
            {
                case "account": collection = "accounts"; break;
                case "invoice": collection = "invoices"; break;
                case "product": collection = "products"; break;
                case "transaction": collection = "transactions"; break;
                case "daily_journal": collection = "dailyJournalEntries"; break;
                case "daily_closing": collection = "dailyClosings"; break;
                case "service_order": collection = "serviceOrders"; break;
                default: return null;
            }
            var raw = _sync.GetNode(collection, item.Id);
            if (String.IsNullOrWhiteSpace(raw)) return null;
            try { return JObject.Parse(raw); } catch { return null; }
        }

        private bool CanRestoreArchiveEntity(string entityType, JObject row)
        {
            if (row == null || !HasPermission("manage_trash_archive")) return false;
            if (_session != null && _session.IsOwner && !_session.IsSubUser) return true;
            return CanManageArchiveEntity(entityType, row);
        }

        private bool CanManageArchiveEntity(string entityType, JObject row)
        {
            if (row == null) return false;
            if (HasPermission("manage_trash_archive") && _session != null && _session.IsOwner && !_session.IsSubUser) return true;
            if (!HasPermission("manage_trash_archive")) return false;
            switch (entityType)
            {
                case "account":
                    var category = (string)row["category"] ?? String.Empty;
                    return (category == "cashbox" || category == "bank" || category == "wallet")
                        ? HasAnyPermission("manage_cashboxes", "manage_accounts") : HasPermission("manage_accounts");
                case "invoice":
                    var kind = (string)row["kind"] ?? String.Empty;
                    return kind == "purchase" ? HasPermission("edit_delete_purchases") :
                        (kind == "sale_return" || kind == "purchase_return") ? HasPermission("manage_returns") : HasPermission("edit_delete_sales");
                case "product": return HasPermission("manage_products");
                case "daily_journal": return HasPermission("manage_daily_journal");
                case "daily_closing": return HasPermission("manage_daily_closing");
                case "service_order": return HasPermission("manage_service_orders");
                case "transaction":
                    var txType = (string)row["type"] ?? String.Empty;
                    if (txType.StartsWith("capital", StringComparison.OrdinalIgnoreCase) || txType.StartsWith("opening", StringComparison.OrdinalIgnoreCase) || txType.StartsWith("owner_drawing", StringComparison.OrdinalIgnoreCase)) return false;
                    if (txType == "expense" || txType == "daily_expense" || txType == "expense_refund") return HasPermission("manage_expenses");
                    if (txType == "customer_payment" || txType == "customer_payout" || txType == "supplier_payment" || txType == "supplier_credit_lahu" || txType == "voucher_receipt" || txType == "voucher_payment") return HasPermission("add_payments");
                    return HasAnyPermission("manage_accounts", "manage_daily_journal");
                default: return false;
            }
        }

        private static string ArchiveDateText(JObject row)
        {
            if (row == null) return "—";
            foreach (var key in new[] { "date", "archivedAt", "deletedAt", "updatedAt", "createdAt", "timestamp" })
            {
                var token = row[key];
                if (token == null || token.Type == JTokenType.Null) continue;
                var raw = token.ToString();
                DateTime parsed;
                if (DateTime.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out parsed) ||
                    DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out parsed))
                    return parsed.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                long epoch;
                if (Int64.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out epoch) && epoch > 0)
                {
                    try
                    {
                        var instant = epoch > 100000000000L
                            ? DateTimeOffset.FromUnixTimeMilliseconds(epoch)
                            : DateTimeOffset.FromUnixTimeSeconds(epoch);
                        return instant.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    }
                    catch (ArgumentOutOfRangeException dateError) { System.Diagnostics.Trace.TraceWarning("Invalid timestamp was omitted from device information: " + dateError.Message); }
                }
            }
            return "—";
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

        private async Task LoadSettingsLookupsAsync(SettingsView settings)
        {
            if (settings == null) return;
            try
            {
                var snapshot = await Task.Run(() =>
                {
                    var cashboxes = ReadObjects("accounts").Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")) &&
                        new[] { "cashbox", "bank", "wallet" }.Contains((string)a["category"] ?? ""))
                        .Select(a => new KeyValuePair<string, string>((string)a["id"] ?? "", (string)a["name"] ?? (string)a["id"] ?? ""))
                        .Where(x => !String.IsNullOrWhiteSpace(x.Key)).ToList();
                    var warehouses = ReadObjects("warehouses").Where(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived"))
                        .Select(w => new KeyValuePair<string, string>((string)w["id"] ?? "", (string)w["name"] ?? (string)w["id"] ?? ""))
                        .Where(x => !String.IsNullOrWhiteSpace(x.Key)).ToList();
                    return new SettingsLookupResult { Cashboxes = cashboxes, Warehouses = warehouses };
                });
                if (_closing || !Object.ReferenceEquals(PageHost.Content, settings)) return;
                settings.SetLookupOptions(snapshot.Cashboxes, snapshot.Warehouses);
            }
            catch (Exception ex)
            {
                if (!_closing && Object.ReferenceEquals(PageHost.Content, settings))
                    Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تحميل خيارات الإعدادات", ex, "تعذر تحميل قوائم الصناديق والمخازن؛ بقية الإعدادات ما زالت متاحة.");
            }
        }

        private void WirePageEvents(UserControl page)
        {
            var annualCenter = page as AnnualClosingCenterView;
            if (annualCenter != null)
            {
                annualCenter.CloseAnnualRequested += async (sender, args) => await PerformAnnualClosingAsync();
                annualCenter.ArchiveRequested += (sender, args) => Navigate("annualArchive");
                annualCenter.ClosingRequested += (sender, args) => Navigate("annualClosings");
                annualCenter.RefreshRequested += async (sender, args) => await LoadAnnualClosingCenterAsync(annualCenter);
            }
            var hub = page as AIHubView;
            if (hub != null)
            {
                hub.ModeChanged += mode => { _aiHubMode = mode; RefreshDrawerNavigation(); };
                hub.SetAiAccess(HasPermission("use_ai_assistant"));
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
                accounts.AccountActionRequested += action => SafeFireAndForget(HandleAccountActionAsync(action), "إجراء الحساب");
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
                accounts.CreateCustomCategoryRequested += async (s, e) =>
                {
                    if (!_session.IsOwner || _session.IsSubUser || !HasPermission("manage_accounts")) { MessageBox.Show("إنشاء التصنيفات المخصصة متاح لمالك المتجر المخوّل بإدارة الحسابات."); return; }
                    var editor = new CustomAccountCategoryEditorWindow() { Owner = this };
                    if (editor.ShowDialog() == true)
                    {
                        try { await _workspace.SaveCustomAccountCategoryAsync(editor.Category); LoadRows(); var store = await Task.Run(() => ReadStore()); var view = PageHost.Content as AccountsView; if (view != null) view.SetCustomCategories((store["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>()); }
                        catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ التصنيف", ex, "تعذر حفظ التصنيف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                    }
                };
                accounts.EditCustomCategoryRequested += async categoryId =>
                {
                    if (!_session.IsOwner || _session.IsSubUser || !HasPermission("manage_accounts")) return;
                    var store = await Task.Run(() => ReadStore());
                    var categories = store["customAccountCategories"] as JArray ?? new JArray();
                    var current = categories.OfType<JObject>().FirstOrDefault(x => (string)x["id"] == categoryId);
                    if (current == null) return;
                    var editor = new CustomAccountCategoryEditorWindow(current) { Owner = this };
                    if (editor.ShowDialog() == true)
                    {
                        try { await _workspace.SaveCustomAccountCategoryAsync(editor.Category); LoadRows(); }
                        catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر تعديل التصنيف", ex, "تعذر تعديل التصنيف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                    }
                };
                accounts.ArchiveCustomCategoryRequested += async categoryId =>
                {
                    if (!_session.IsOwner || _session.IsSubUser || !HasPermission("manage_accounts")) return;
                    if (MessageBox.Show("سيتم إخفاء التصنيف من قائمة الإنشاء مع إبقاء الحسابات والسجلات التاريخية. هل تريد الأرشفة؟", "أرشفة تصنيف", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                    try { await _workspace.SetCustomAccountCategoryArchivedAsync(categoryId, true); LoadRows(); var store = await Task.Run(() => ReadStore()); var view = PageHost.Content as AccountsView; if (view != null) view.SetCustomCategories((store["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>()); }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر أرشفة التصنيف", ex, "تعذر أرشفة التصنيف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                };
                accounts.RestoreCustomCategoryRequested += async categoryId =>
                {
                    if (!_session.IsOwner || _session.IsSubUser || !HasPermission("manage_accounts")) { MessageBox.Show("لا تملك صلاحية استعادة التصنيفات المخصصة."); return; }
                    try
                    {
                        await _workspace.SetCustomAccountCategoryArchivedAsync(categoryId, false);
                        LoadRows();
                        var store = await Task.Run(() => ReadStore());
                        var view = PageHost.Content as AccountsView;
                        if (view != null) view.SetCustomCategories((store["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>());
                    }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر استعادة التصنيف", ex, "تعذر استعادة التصنيف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                };
                accounts.DeleteCustomCategoryRequested += async categoryId =>
                {
                    if (!_session.IsOwner || _session.IsSubUser || !HasPermission("manage_accounts")) return;
                    if (MessageBox.Show("سيتم نقل الحسابات المرتبطة إلى العملاء أو الموردين حسب طبيعة التصنيف ثم حذف التصنيف. هل تريد المتابعة؟", "حذف تصنيف مخصص", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                    try { await _workspace.DeleteCustomAccountCategoryAsync(categoryId); _accountCategoryFilter = "all"; LoadRows(); var store = await Task.Run(() => ReadStore()); var view = PageHost.Content as AccountsView; if (view != null) view.SetCustomCategories((store["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>()); }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف التصنيف", ex, "تعذر حذف التصنيف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                };
            }
            var invoices = page as InvoicesView;
            if (invoices != null)
            {
                invoices.SectionSelected += Navigate;
                invoices.SetDateRange(WorkspaceDateText(dpDateFrom), WorkspaceDateText(dpDateTo));
                invoices.SetQuotationMode(_collection == "quotations");
                invoices.SetReturnDisplayMode(_section == "returns", _section == "returnable");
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
                SafeFireAndForget(ConfigureProductsFilterOptionsAsync(products), "إعداد مرشحات المنتجات");
                products.SetPermissions(HasPermission("manage_products"), HasPermission("view_product_cost"), HasPermission("stock_adjustment"), HasPermission("export_share_pdf"));
                products.CreateProductRequested += (s, e) => { if (HasPermission("manage_products")) New_Click(this, new RoutedEventArgs()); };
                products.CreateCompositeRequested += async (s, e) => await OpenCompositeProductEditorAsync(null);
                products.ManageWarehousesRequested += (s, e) => OpenWarehouseManager();
                products.ManageCategoriesRequested += (s, e) => OpenProductCategoryManager();
                products.MovementRequested += async (s, e) =>
                {
                    var selectedProduct = products.SelectedProduct;
                    if (selectedProduct == null) { MessageBox.Show("حدد صنفاً أولاً لعرض حركته.", "حركة الصنف", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                    try
                    {
                        var product = JObject.Parse(selectedProduct.RawJson);
                        var snapshot = await Task.Run(() => new { Movements = _workspace.ReadCollection("stockMovements"), Warehouses = _workspace.ReadCollection("warehouses"), Store = ReadStore() });
                        var movementWindow = new ProductMovementWindow(product, snapshot.Movements, snapshot.Warehouses, snapshot.Store, _session.Name, HasPermission("export_share_pdf")) { Owner = this };
                        movementWindow.ShowDialog();
                    }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر عرض حركة الصنف", ex, "تعذر عرض حركة الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                };
                products.StockAdjustmentRequested += (s, e) => OpenProductStockAdjustment(products);
                products.EditProductRequested += (s, e) => EditSelected();
                products.WarehouseTransferRequested += (s, e) => OpenWarehouseTransfer();
                products.BarcodeScanned += (s, code) => HandleProductBarcodeScan(code);
                products.ArchivedModeChanged += (s, e) => { _productsArchivedMode = products.ShowArchived; LoadRows(); };
                products.ArchiveProductRequested += async (s, e) => { if (RequireSensitiveActionPin("أرشفة الصنف")) await ArchiveSelectedProductAsync(); };
                products.DeleteProductRequested += async (s, e) => { if (RequireSensitiveActionPin("حذف الصنف")) await DeleteSelectedProductAsync(); };
                products.RestoreProductRequested += async (s, e) => await RestoreSelectedProductAsync();
            }
            var adjustment = page as StockAdjustmentView;
            if (adjustment != null) adjustment.NewAdjustmentRequested += (s, e) => StockAdjust_Click(this, new RoutedEventArgs());
            if (adjustment != null) adjustment.EditAdjustmentRequested += (s, e) => OpenStockAdjustmentEdit(adjustment.RecordsGrid.SelectedItem as CloudRow);
            var report = page as ReportsView;
            if (report != null)
            {
                if (_lastReportFromDate.Length > 0 && _lastReportToDate.Length > 0)
                    report.SetDateRange(_lastReportFromDate, _lastReportToDate);
                report.ApplyReportPermissions(HasPermission("view_reports"), HasPermission("view_capital_report"), HasPermission("manage_cashboxes"), HasPermission("view_report_profit"));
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
                stats.SmartRecapRequested += (s, e) => OpenSmartRecap();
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
                        try { await _workspace.SaveServiceOrderAsync(editor.Order, _session.Name); LoadRows(); await TrySyncAsync(false); }
                        catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ طلب الخدمة", ex, "تعذر حفظ طلب الخدمة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                    }
                };
                serviceOrders.EditRequested += (s, e) => EditSelected();
                serviceOrders.DeleteRequested += async (s, e) => { if (RequireSensitiveActionPin("حذف طلب الصيانة")) await DeleteServiceOrderOrPrintingAsync(); };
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
                        await _workspace.SaveServiceOrderAsync(order, _session.Name); LoadRows(); await TrySyncAsync(false);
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
                    try { await _workspace.SavePrintingCopyRecordAsync(record, _session.Name); printing.ClearEditor(); LoadRows(); await TrySyncAsync(false); }
                    catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ عملية الطباعة", ex, "تعذر حفظ عملية الطباعة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                };
                printing.EditRequested += (s, e) => EditSelected();
                printing.DeleteRequested += async (s, e) => { if (RequireSensitiveActionPin("حذف سجل الطباعة")) await DeleteServiceOrderOrPrintingAsync(); };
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
                SafeFireAndForget(LoadSettingsLookupsAsync(settings), "تحميل خيارات الصناديق والمخازن");
                settings.SetSectionPermissions(_session != null && (!_session.IsSubUser || _session.IsOwner),
                    HasPermission("manage_trash_archive"), _session != null, // النسخ الاحتياطي متاح لكل مستخدم مسجل

                    _session != null,
                    _session != null && (!_session.IsSubUser || _session.IsOwner || HasPermission("access_settings")),
                    HasAnyPermission("send_whatsapp", "access_whatsapp_settings", "edit_whatsapp_templates"), HasPermission("view_notifications"));
                settings.SetLocalValue("deviceId", _sessions == null ? "غير متاح" : _sessions.CurrentDeviceId);
                settings.SetLocalValue("localDatabasePath", _local.DatabasePath);
                settings.SetLocalValue("accountName", _session == null ? "غير متاح" : (_session.Name ?? ""));
                settings.SetLocalValue("accountEmail", _session == null ? "غير متاح" : (_session.Email ?? "حساب محلي"));
                settings.SetLocalValue("accountRoom", _session == null || _session.IsLocal ? "حساب محلي دون غرفة سحابية" : (_session.OwnerRoomKey ?? "غير محدد"));
                var effectiveAiKey = ReadEffectiveAiApiKey(_workspace == null ? null : _workspace.ReadStore());
            settings.SetLocalValue("geminiApiKey", effectiveAiKey);
                settings.SetLocalValue("pinEnabled", PinLockWindow.IsPinEnabled(_local) ? "مفعل" : "غير مفعل");
                settings.SetLocalValue("autoLockOnStart", _local.GetMeta("settings.autoLockOnStart") ?? "0");
                settings.SetLocalValue("autoLockMinutes", _local.GetMeta("settings.autoLockMinutes") ?? "0");
                settings.SetLocalValue("pinRequiredForSensitiveActions", _local.GetMeta("settings.pinRequiredForSensitiveActions") ?? "1");
                settings.SetLocalValue("defaultPrinter", _local.GetMeta("settings.defaultPrinter") ?? String.Empty);
                settings.SetLocalValue("pdfOutputFolder", _local.GetMeta("settings.pdfOutputFolder") ?? String.Empty);
                settings.SetLocalValue("overdueInvoiceAlerts", _local.GetMeta("settings.overdueInvoiceAlerts") ?? "1");
                settings.SetLocalValue("readyServiceAlerts", _local.GetMeta("settings.readyServiceAlerts") ?? "1");
                settings.SetLocalValue("syncAlerts", _local.GetMeta("settings.syncAlerts") ?? "1");
                settings.SetLocalValue("language", _local.GetMeta("settings.language") ?? "ar");
                settings.SaveRequestCallback = () => SaveSettings(settings); // compatibility for the unsaved-changes navigation prompt.
                settings.SaveRequestAsyncCallback = () => SaveSettingsAsync(settings);
                settings.SaveRequested += async (s, e) => await SaveSettingsAsync(settings);
                settings.PinRequested += (s, e) => ChangePin_Click();
                settings.LockRequested += (s, e) => LockApp_Click(this, new RoutedEventArgs());
                settings.BackupRequested += async (s, e) => await BackupCoreAsync();
                settings.RestoreRequested += async (s, e) => await RestoreBackupCoreAsync();
                settings.DiagnosticsRequested += (s, e) => RunLocalDiagnostics();
                settings.ShowSectionNotice(_lastSettingsPageId);
                settings.UsersRequested += (s, e) => OpenUsersPermissions();
                settings.AccountProfileRequested += async (s, e) => await EditAccountProfileAsync(settings);
                settings.SystemToolsRequested += (s, e) => OpenWarehouseManager();
                settings.SystemDevicesRequested += (s, e) => Navigate("devices");
                settings.DevicesRequested += (s, e) => Navigate("devices");
                settings.ArchiveRequested += (s, e) => Navigate("archiveManager");
            }
            var ai = page as AIHubView;
            if (ai != null) ai.PromptSubmitted += prompt => SafeFireAndForget(AskAssistantAsync(ai, prompt), "المساعد الذكي");
            var archive = page as ArchiveManagerView;
            if (archive != null)
            {
                Action refreshArchive = () => SafeFireAndForget(RefreshArchiveAsync(archive), "تحميل سجل الأرشيف");
                archive.RefreshRequested += (s, e) => refreshArchive();
                archive.RestoreRequested += item =>
                {
                    if (item == null || !item.RestoreAllowed) return;
                    SafeFireAndForget(RestoreArchiveItemAsync(item, refreshArchive), "استعادة سجل الأرشيف");
                };
                archive.HardDeleteRequested += item =>
                {
                    if (item == null || !item.HardDeleteAllowed) return;
                    if (!RequireSensitiveActionPin("الحذف النهائي من الأرشيف")) return;
                    var confirm = MessageBox.Show(
                        "تحذير: الحذف النهائي لا يمكن التراجع عنه. سيُرفض تلقائياً إذا كان السجل مرتبطاً بقيود أو فواتير أو مخزون أو يوم مغلق.\n\n" +
                        "النوع: " + item.TypeLabel + "\nالاسم: " + item.Name + "\nالمعرف: " + item.Id + "\n\nهل تريد المتابعة؟",
                        "تأكيد الحذف النهائي", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                    if (confirm != MessageBoxResult.Yes) return;
                    try
                    {
                        var isOwner = _session != null && _session.IsOwner && !_session.IsSubUser;
                        var sourceRow = FindArchiveEntityRow(item);
                        var manageEntity = CanManageArchiveEntity(item.EntityType, sourceRow);
                        // The CPU/SQLite-heavy dependency scan runs off the UI thread.
                        SafeFireAndForget(HardDeleteArchiveItemAsync(item, manageEntity, isOwner, refreshArchive), "حذف نهائي من الأرشيف");
                        return;
                    }
                    catch (Exception ex)
                    {
                        Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر الحذف النهائي", ex,
                            "لم يتم حذف السجل. قد يكون مرتبطاً بحركة أو فاتورة أو مخزون أو يوم مغلق، أو لا تملك الصلاحية المطلوبة.");
                    }
                };
                refreshArchive();
            }
            var status = page as StatusView;
            if (status != null)
            {
                status.NavigateSettings = () => Navigate("settings");
                status.SyncRequested += async (s, e) => await TrySyncAsync(true);
                status.PinRequested += (s, e) => ChangePin_Click();
                status.LockRequested += (s, e) => LockApp_Click(this, new RoutedEventArgs());
                status.ShowAnnualClose((_session != null && _session.IsOwner && !_session.IsSubUser) || HasAnyPermission("view_annual_closing", "perform_annual_closing"));
                // Every entry point opens the annual-close center first. The final close is only
                // available from its readiness/preview workflow, never directly from Status.
                status.AnnualCloseRequested += (s, e) => Navigate("annualClosings");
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

        private async Task LoadAnnualClosingCenterAsync(AnnualClosingCenterView view)
        {
            if (_closing || view == null || _workspace == null) return;
            try
            {
                var snapshot = await Task.Run(() => _workspace.ReadWorkspaceSnapshot(
                    "accounts", "products", "invoices", "transactions", "dailyClosings", "stockMovements", "stockAdjustments"));
                if (_closing || PageHost == null || !ReferenceEquals(PageHost.Content, view)) return;
                var localOwner = _session != null && _session.IsLocal;
                var cloudOwner = _session != null && _session.IsOwner && !_session.IsSubUser;
                var canPerform = localOwner || cloudOwner || HasPermission("perform_annual_closing");
                var canViewClosing = localOwner || cloudOwner || HasPermission("view_annual_closing") || canPerform;
                var canViewArchive = localOwner || cloudOwner || HasPermission("view_annual_archive");
                var canExport = _session != null && _session.Can("export_share_pdf");
                view.SetData(snapshot.Store,
                    snapshot.Collections["accounts"], snapshot.Collections["invoices"],
                    snapshot.Collections["transactions"], snapshot.Collections["dailyClosings"],
                    snapshot.Collections["products"], snapshot.Collections["stockMovements"],
                    snapshot.Collections["stockAdjustments"], canPerform, canViewClosing,
                    canViewArchive, canExport);
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational(
                    "تعذر تحميل الإغلاق والأرشيف السنوي", ex,
                    "تعذر قراءة بيانات الإغلاق السنوي من قاعدة البيانات المحلية. لم يتم تعديل أي سجل.");
            }
        }

        private async Task PerformAnnualClosingAsync()
        {
            var isOwner = _session != null && _session.IsOwner && !_session.IsSubUser;
            if (!isOwner && !HasPermission("perform_annual_closing"))
            {
                MessageBox.Show("تنفيذ الإغلاق السنوي يتطلب صلاحية المالك أو perform_annual_closing.", "صلاحيات الإغلاق السنوي", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            // Android grants authorized sub-users access through perform_annual_closing;
            // the owner-only sensitive-action PIN remains mandatory for the actual owner.
            if (isOwner && !RequireSensitiveActionPin("الإغلاق السنوي")) return;
            try
            {
                var preparation = await Task.Run(() =>
                {
                    var annualWs = _workspace.ReadWorkspaceSnapshot("invoices", "transactions", "dailyClosings");
                    var storeSnapshot = annualWs.Store;
                    var annualRows = storeSnapshot["annualClosings"] as JArray;
                    if (annualRows == null && storeSnapshot["annualClosings"] != null && storeSnapshot["annualClosings"].Type == JTokenType.String)
                    {
                        var rawAnnual = storeSnapshot["annualClosings"].ToString();
                        if (!String.IsNullOrWhiteSpace(rawAnnual))
                            annualRows = JArray.Parse(rawAnnual);
                    }
                    var invoiceRows = new JArray(annualWs.Collections["invoices"]);
                    var transactionRows = new JArray(annualWs.Collections["transactions"]);
                    var closingRows = new JArray(annualWs.Collections["dailyClosings"]);
                    var nextYear = AnnualClosingEngine.NextEligibleYear(storeSnapshot, annualRows ?? new JArray(), invoiceRows, transactionRows, closingRows, DateTime.Today);
                    return Tuple.Create(nextYear, storeSnapshot);
                });
                var year = preparation.Item1;
                var estimate = await _workspace.PreviewAnnualClosingAsync(year, DateTime.Today);
                if (estimate == null || !estimate.CanClose)
                {
                    MessageBox.Show(estimate == null ? "تعذر إعداد معاينة الإغلاق السنوي." : estimate.BlockReason, "الإغلاق السنوي غير متاح", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var confirmation = new AnnualClosingConfirmWindow(estimate) { Owner = this };
                if (confirmation.ShowDialog() != true) return;
                var record = await _workspace.PerformAnnualClosingAsync(year, confirmation.TypedYear, _session.Name, _session.IsOwner && !_session.IsSubUser);
                LoadRows();
                MessageBox.Show("تم إغلاق السنة " + year.ToString(CultureInfo.InvariantCulture) + " وحفظ سجل الإقفال وترحيل الأرصدة وقفل حركات الفترة محلياً.", "تم الإغلاق السنوي", MessageBoxButton.OK, MessageBoxImage.Information);
                var annualCenter = PageHost == null ? null : PageHost.Content as AnnualClosingCenterView;
                if (annualCenter != null) await LoadAnnualClosingCenterAsync(annualCenter);
                await TrySyncAsync(false);
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تنفيذ الإغلاق السنوي", ex, "تعذر تنفيذ الإغلاق السنوي. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى.");
            }
        }

        private async Task ConfigureProductsFilterOptionsAsync(ProductsView view)
        {
            if (view == null) return;
            var data = await Task.Run(() => new { Store = ReadStore(), Warehouses = _workspace.ReadCollection("warehouses") });
            if (!ReferenceEquals(PageHost.Content, view)) return;
            var deletedCategories = new HashSet<string>((data.Store["deletedProductCategoriesV37"] as JArray ?? new JArray()).Select(x => x.ToString()), StringComparer.OrdinalIgnoreCase);
            var categories = (data.Store["productCategories"] as JArray ?? new JArray("عام"))
                .Select(x => x.ToString()).Where(x => !deletedCategories.Contains(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var warehouses = data.Warehouses.Where(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived"))
                .Select(w => new KeyValuePair<string, string>((string)w["id"] ?? String.Empty, (string)w["name"] ?? (string)w["id"] ?? String.Empty)).ToList();
            view.SetFilterOptions(categories, warehouses);
        }

        private async Task RestoreArchiveItemAsync(ArchiveRecord item, Action refreshArchive)
        {
            try
            {
                if (item == null) throw new ArgumentNullException("item");
                var currentRow = FindArchiveEntityRow(item);
                if (currentRow == null || !MoneyMath.B(currentRow, "isArchived") || MoneyMath.B(currentRow, "isDeleted") || !CanRestoreArchiveEntity(item.EntityType, currentRow))
                    throw new UnauthorizedAccessException("تغيرت حالة السجل أو لم تعد تملك صلاحية استعادته.");
                switch (item.EntityType)
                {
                    case "account": await _workspace.RestoreAccountAsync(item.Id); break;
                    case "invoice": await _workspace.RestoreArchivedInvoiceAsync(item.Id); break;
                    case "product": await _workspace.RestoreProductAsync(item.Id); break;
                    case "transaction": await _workspace.RestoreArchivedManualTransactionAsync(item.Id); break;
                    case "daily_journal": await _workspace.RestoreDailyJournalEntryAsync(item.Id); break;
                    case "daily_closing": await _workspace.RestoreDailyClosingAsync(item.Id); break;
                    case "service_order": await _workspace.RestoreServiceOrderAsync(item.Id, _session == null ? String.Empty : _session.Name); break;
                    default: throw new InvalidOperationException("لا توجد آلية استعادة آمنة لهذا النوع.");
                }
                if (refreshArchive != null) refreshArchive();
                SafeFireAndForget(TrySyncAsync(false), "مزامنة استعادة الأرشيف");
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذرت استعادة السجل", ex, "لم يتغيّر السجل. راجع سبب الاستعادة وتأكد من عدم وجود قيد مرتبط."); }
        }

        private async Task HardDeleteArchiveItemAsync(ArchiveRecord item, bool manageEntity, bool isOwner, Action refreshArchive)
        {
            try
            {
                await _workspace.HardDeleteArchivedEntityAsync(item.EntityType, item.Id,
                    HasPermission("manage_trash_archive"), manageEntity, isOwner,
                    _session == null ? String.Empty : _session.Name);
                if (refreshArchive != null) refreshArchive();
                SafeFireAndForget(TrySyncAsync(false), "مزامنة الحذف النهائي للأرشيف");
                MessageBox.Show("تم الحذف النهائي بعد اجتياز فحوص الارتباطات.", "الأرشيف", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر الحذف النهائي", ex,
                    "لم يتم حذف السجل. قد يكون مرتبطاً بحركة أو فاتورة أو مخزون أو يوم مغلق، أو لا تملك الصلاحية المطلوبة.");
            }
        }

        private async void UpdateStatusPage(StatusView view)
        {
            if (view == null) return;
            var generation = System.Threading.Interlocked.Increment(ref _statusLoadGeneration);
            var cloud = _session.IsLocal ? "محلي • لا اتصال سحابي" : "سحابي • " + (_sync.IsOnline ? "متصل" : "غير متصل");
            var device = _sessions == null ? "غير مسجل في السحابة" : _sessions.CurrentDeviceId;
            try
            {
                var statusData = await Task.Run(() => new Tuple<Dictionary<string, int>, string>(
                    _sync.GetCollectionCounts(new[] { "accounts", "products", "invoices", "transactions", "warehouses", "quotations", "dailyJournalEntries", "dailyClosings" }),
                    _local.GetQuarantineSummary(3)));
                if (generation != System.Threading.Volatile.Read(ref _statusLoadGeneration) || !ReferenceEquals(PageHost.Content, view)) return;
                var total = statusData.Item1.Values.Sum();
                var quarantine = String.IsNullOrWhiteSpace(statusData.Item2) ? String.Empty : " • الحجر: " + Rashidi.Accountant.Windows.Services.ErrorReporter.Sanitize(statusData.Item2);
                view.SetStatus(cloud + " • الغرفة: " + (_session.OwnerRoomKey ?? "local_trial"), device, total + " سجل • " + _sync.PendingCount + " معلق" + quarantine);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تحميل حالة قاعدة البيانات", ex, "تعذر تحميل عدد السجلات. يمكنك متابعة العمل وسيعاد تحديث الحالة عند فتح الصفحة مجدداً."); }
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

        private async Task<bool> SaveSettingsAsync(SettingsView view)
        {
            try
            {
                if (view == null) return false;
                var canSaveSection = HasPermission("access_settings") ||
                    (view.SelectedSection == "notifications" && HasPermission("view_notifications")) ||
                    (view.SelectedSection == "whatsapp" && HasPermission("edit_whatsapp_templates"));
                if (!canSaveSection) throw new InvalidOperationException("لا تملك صلاحية حفظ هذا القسم من الإعدادات.");
                var patch = view.BuildStorePatch();
                var requestedCategories = patch["productCategories"] as JArray;
                if (requestedCategories != null) patch.Remove("productCategories");
                if (view.SelectedSection == "personal" && String.IsNullOrWhiteSpace((string)patch["name"]))
                    throw new InvalidOperationException("اسم المحل إلزامي.");
                if (patch["taxRate"] != null && (double)patch["taxRate"] < 0d || patch["taxRate"] != null && (double)patch["taxRate"] > 100d)
                    throw new InvalidOperationException("نسبة الضريبة يجب أن تكون بين 0 و100.");
                var localSettings = view.BuildLocalSettings();
                if (requestedCategories != null)
                    await Task.Run(() => ApplySettingsProductCategoryChanges(requestedCategories));
                foreach (var setting in localSettings)
                {
                    view.SetLocalValue(setting.Key, setting.Value);
                    if (setting.Key == "geminiApiKey") _local.SetMeta("settings.geminiApiKey", ProtectSetting(setting.Value));
                    else if (setting.Key == "darkMode") { _local.SetMeta("ui.darkTheme", setting.Value); _darkTheme = setting.Value == "1"; }
                    else
                    {
                        _local.SetMeta("settings." + setting.Key, setting.Value);
                        if (setting.Key == "themeColor") _themeColor = setting.Value;
                        else if (setting.Key == "fontSize") _fontSizePreference = setting.Value;
                        else if (setting.Key == "uiDensity") _uiDensityPreference = setting.Value;
                        else if (setting.Key == "smallScreenMode") _smallScreenMode = setting.Value == "1";
                    }
                }
                if (patch["darkMode"] != null) { _darkTheme = patch["darkMode"].Value<bool>(); _local.SetMeta("ui.darkTheme", _darkTheme ? "1" : "0"); }
                if (patch["themeColor"] != null) { _themeColor = patch["themeColor"].ToString(); _local.SetMeta("settings.themeColor", _themeColor); }
                if (patch["fontSize"] != null) { _fontSizePreference = patch["fontSize"].ToString(); _local.SetMeta("settings.fontSize", _fontSizePreference); }
                if (patch["uiDensity"] != null) { _uiDensityPreference = patch["uiDensity"].ToString(); _local.SetMeta("settings.uiDensity", _uiDensityPreference); }
                if (patch["smallScreenMode"] != null) { _smallScreenMode = patch["smallScreenMode"].Value<bool>(); _local.SetMeta("settings.smallScreenMode", _smallScreenMode ? "1" : "0"); }
                if (patch["uiCardStyle"] != null) _local.SetMeta("settings.uiCardStyle", patch["uiCardStyle"].ToString());
                if (patch.HasValues) await Task.Run(() => _sync.QueueStorePatch(patch));
                var savedStore = await Task.Run(() => ReadStore());
                view.SetDarkTheme(_darkTheme);
                ApplyCurrentTheme();
                view.AcceptSavedSnapshot(savedStore);
                view.SetStatus(patch.HasValues
                    ? "تم حفظ إعدادات «" + view.SelectedSection + "» محلياً وإضافة بيانات المتجر إلى طابور المزامنة."
                    : "تم حفظ إعدادات «" + view.SelectedSection + "» على هذا الجهاز.");
                return true;
            }
            catch (Exception ex) { if (view != null) view.SetStatus("تعذر حفظ الإعدادات: " + ex.Message); return false; }
        }

        private bool SaveSettings(SettingsView view)
        {
            try
            {
                if (view == null) return false;
                var canSaveSection = HasPermission("access_settings") ||
                    (view.SelectedSection == "notifications" && HasPermission("view_notifications")) ||
                    (view.SelectedSection == "whatsapp" && HasPermission("edit_whatsapp_templates"));
                if (!canSaveSection) throw new InvalidOperationException("لا تملك صلاحية حفظ هذا القسم من الإعدادات.");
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
                view.AcceptSavedSnapshot(ReadStore());
                view.SetStatus(patch.HasValues
                    ? "تم حفظ إعدادات «" + view.SelectedSection + "» محلياً وإضافة بيانات المتجر إلى طابور المزامنة."
                    : "تم حفظ إعدادات «" + view.SelectedSection + "» على هذا الجهاز.");
                return true;
            }
            catch (Exception ex) { if (view != null) view.SetStatus("تعذر حفظ إعدادات القسم: " + ex.Message); return false; }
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

        private List<Tuple<string, string, string>> BuildAiProviderChain(JObject settings, string preferredProvider, string preferredModel)
        {
            var chain = new List<Tuple<string, string, string>>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            Action<string, string> addKey = (hintProvider, rawKey) =>
            {
                var k = (rawKey ?? String.Empty).Trim();
                if (k.Length == 0 || !seenKeys.Add(k)) return;
                var detected = AiProviderService.DetectProvider(hintProvider, k);
                var modelHint = String.Equals(detected, AiProviderService.DetectProvider(preferredProvider, k), StringComparison.OrdinalIgnoreCase)
                    ? preferredModel : String.Empty;
                chain.Add(Tuple.Create(detected, AiProviderService.ResolveModelForProvider(detected, modelHint), k));
            };

            addKey(preferredProvider, ReadProtectedSetting("settings.geminiApiKey"));
            if (settings != null)
            {
                addKey(preferredProvider, (string)settings["geminiApiKey"]);
                addKey(preferredProvider, (string)settings["apiKey"]);
                addKey(preferredProvider, (string)settings["api_key"]);
                addKey("groq", (string)settings["groqApiKey"]);
                addKey("openrouter", (string)settings["openRouterApiKey"]);
            }

            var normPreferred = String.IsNullOrWhiteSpace(preferredProvider) ? String.Empty : preferredProvider.Trim().ToLowerInvariant();
            return chain
                .OrderByDescending(x => normPreferred.Length > 0 && String.Equals(x.Item1, normPreferred, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        private string ReadEffectiveAiApiKey(JObject settings)
        {
            var localKey = (ReadProtectedSetting("settings.geminiApiKey") ?? String.Empty).Trim();
            if (localKey.Length > 0) return localKey;
            if (settings == null) return String.Empty;
            string[] candidates = { "geminiApiKey", "apiKey", "api_key", "openRouterApiKey", "groqApiKey" };
            foreach (var name in candidates)
            {
                var token = settings[name];
                var value = token == null || token.Type == JTokenType.Null ? String.Empty : token.ToString().Trim();
                if (value.Length > 0) return value;
            }
            return String.Empty;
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
                    var clearKickedDevices = MoneyMath.B(user, "clearKickedDevices");
                    user.Remove("clearKickedDevices");
                    await _sessions.UpdateSubUserAsync(_session, user, clearKickedDevices);
                    await TrySyncAsync(true);
                };
                var initial = _sync.GetCollection("users").Values.Select(raw => { try { return JObject.Parse(raw); } catch { return null; } }).Where(x => x != null).ToList();
                var window = new UsersPermissionsWindow(initial, create, update, reload) { Owner = this };
                window.ShowDialog();
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("إدارة المستخدمين", ex, "تعذّرت العملية: إدارة المستخدمين. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void RunLocalDiagnostics()
        {
            try
            {
                var result = await Task.Run(() => new
                {
                    Integrity = _local.IntegrityCheck(),
                    Path = _local.DatabasePath,
                    Size = _local.DatabaseSizeBytes,
                    Counts = _sync.GetCollectionCounts(new[] { "accounts", "transactions", "invoices", "products", "serviceOrders", "printingCopyRecordsV31" }),
                    Pending = _sync.PendingCount
                });
                var text = "نتيجة فحص SQLite: " + result.Integrity + Environment.NewLine +
                    "مسار القاعدة: " + result.Path + Environment.NewLine +
                    "الحجم: " + (result.Size / 1048576d).ToString("N2", CultureInfo.InvariantCulture) + " MB" + Environment.NewLine +
                    "السجلات: " + result.Counts.Values.Sum() + Environment.NewLine + "العمليات المعلقة: " + result.Pending;
                MessageBox.Show(text, "تشخيص محلي", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر فحص قاعدة البيانات", ex, "تعذر فحص قاعدة البيانات. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        public void NavigateFromHostedView(string section) { Navigate(section); }

        private bool HasPermission(string key)
        {
            return _session != null && _session.Can(key);
        }

        private bool HasAnyPermission(params string[] keys)
        {
            if (keys == null) return false;
            return keys.Any(HasPermission);
        }

        private string NotificationReadMetaKey()
        {
            var scope = _session == null ? "local" : (!String.IsNullOrWhiteSpace(_session.Uid) ? _session.Uid : (_session.Email ?? "local"));
            var safe = System.Text.RegularExpressions.Regex.Replace(scope, @"[^A-Za-z0-9_-]", "_");
            return "notifications.read." + safe;
        }

        private HashSet<string> ReadLocallyReadNotificationIds()
        {
            try
            {
                var raw = _local.GetMeta(NotificationReadMetaKey());
                var array = String.IsNullOrWhiteSpace(raw) ? new JArray() : JArray.Parse(raw);
                return new HashSet<string>(array.Select(x => x.ToString()), StringComparer.Ordinal);
            }
            catch { return new HashSet<string>(StringComparer.Ordinal); }
        }

        private bool IsNotificationVisibleToCurrentUser(JObject item)
        {
            if (item == null) return false;
            var type = ((string)item["type"] ?? String.Empty).Trim().ToLowerInvariant();
            var isOwner = _session != null && (_session.IsLocal || (_session.IsOwner && !_session.IsSubUser));
            var canAccounts = isOwner || HasAnyPermission("view_accounts", "manage_accounts");
            var canDaily = isOwner || HasAnyPermission("view_daily_journal", "manage_daily_journal");
            var canProducts = isOwner || HasAnyPermission("view_products", "manage_products");
            var canSmartRecap = isOwner || HasPermission("view_smart_recap");
            switch (type)
            {
                case "low_stock": return canProducts;
                case "debt_limit": case "debt_limit_exceeded": return canAccounts;
                case "daily_journal": case "journal_overdue": case "daily_journal_overdue": case "overdue_journal": return canDaily;
                case "smart_weekly_recap":
                {
                    var st = ReadStore() ?? new JObject();
                    var enabled = MoneyMath.B(st, "smartRecapEnabled") &&
                                  MoneyMath.B(st, "smartRecapWeeklyEnabled") &&
                                  MoneyMath.B(st, "smartRecapNotifyEnabled");
                    return canSmartRecap && enabled;
                }
                case "smart_monthly_recap":
                {
                    var st = ReadStore() ?? new JObject();
                    var enabled = MoneyMath.B(st, "smartRecapEnabled") &&
                                  MoneyMath.B(st, "smartRecapMonthlyEnabled") &&
                                  MoneyMath.B(st, "smartRecapNotifyEnabled");
                    return canSmartRecap && enabled;
                }
                case "security_device": case "new_device_login": case "permissions_changed": return isOwner;
                case "chat_message": return true;
                default: return isOwner;
            }
        }

        private List<JObject> GetVisibleNotifications()
        {
            var locallyRead = ReadLocallyReadNotificationIds();
            var logged = ReadObjects("notifications_outbox")
                .Where(IsNotificationVisibleToCurrentUser)
                .Select(x => (JObject)x.DeepClone())
                .ToList();
            var result = new List<JObject>(logged);
            result.AddRange(BuildComputedActiveNotifications(logged, locallyRead));
            return result
                .OrderByDescending(x => MoneyMath.D(x, "createdAt"))
                .Take(500)
                .Select(x =>
                {
                    var id = (string)x["id"] ?? "";
                    x["desktopIsRead"] = MoneyBool(x, "isRead") || locallyRead.Contains(id);
                    return x;
                })
                .ToList();
        }

        /// <summary>
        /// Mirrors Android's active notification rows. These are calculated from current
        /// accounting records and are deliberately not uploaded as permanent log entries.
        /// </summary>
        private List<JObject> BuildComputedActiveNotifications(IList<JObject> logged, ISet<string> locallyRead)
        {
            var rows = new List<JObject>();
            var accounts = ReadObjects("accounts");
            var transactions = ReadObjects("transactions");
            var invoices = ReadObjects("invoices");
            var journal = ReadObjects("dailyJournalEntries");
            var products = ReadObjects("products");
            var store = ReadStore() ?? new JObject();
            var owner = _session != null && (!_session.IsSubUser || _session.IsOwner);
            var canAccounts = owner || HasAnyPermission("view_accounts", "manage_accounts");
            var canDaily = owner || HasAnyPermission("view_daily_journal", "manage_daily_journal");
            var canProducts = owner || HasAnyPermission("view_products", "manage_products");
            var accountBalances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, transactions, false, invoices, store,
                (store == null ? null : store["annualClosings"] as JArray)?.OfType<JObject>());
            var loggedRows = logged ?? new List<JObject>();

            Func<JObject, bool> isEffectivelyPaid = entry =>
            {
                if (entry == null) return false;
                if (MoneyMath.B(entry, "isPaid") || String.Equals((string)entry["status"], "paid", StringComparison.OrdinalIgnoreCase)) return true;
                var amount = Math.Max(0d, MoneyMath.D(entry, "amount"));
                var paid = Math.Max(0d, MoneyMath.D(entry, "paidAmount"));
                return amount > 0d && paid >= amount - 0.005d;
            };
            Func<JObject, string> targetId = item =>
                (string)item?["targetId"] ?? (string)item?["entityId"] ?? (string)item?["accountId"] ?? (string)item?["productId"] ?? (string)item?["partyId"] ?? String.Empty;
            Func<string, string, bool> hasActiveLog = (type, id) => loggedRows.Any(item =>
                String.Equals((string)item["type"], type, StringComparison.OrdinalIgnoreCase) &&
                String.Equals(targetId(item), id, StringComparison.Ordinal) &&
                String.Equals((string)item["conditionStatus"], "active", StringComparison.OrdinalIgnoreCase));
            Func<JObject, long> stamp = item =>
            {
                var value = MoneyMath.D(item, "updatedAt");
                if (value <= 0) value = MoneyMath.D(item, "createdAt");
                if (value <= 0) value = MoneyMath.D(item, "timestamp");
                return value <= 0 ? 0L : (long)value;
            };
            Action<string, string, string, string, long> add = (id, type, title, body, timestamp) =>
            {
                rows.Add(new JObject
                {
                    ["id"] = id, ["type"] = type, ["title"] = title, ["body"] = body,
                    ["createdAt"] = timestamp, ["targetId"] = id.Substring(id.IndexOf('-') + 1),
                    ["isRead"] = false, ["activeTransient"] = true,
                    ["desktopIsRead"] = locallyRead != null && locallyRead.Contains(id)
                });
            };

            if (canAccounts)
            {
                foreach (var customer in accounts.Where(a =>
                    (String.Equals((string)a["category"], "customer", StringComparison.OrdinalIgnoreCase) || String.Equals((string)a["category"], "customers", StringComparison.OrdinalIgnoreCase)) &&
                    !String.Equals((string)a["id"], "ACC-CUST-CASH", StringComparison.Ordinal) &&
                    !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") &&
                    (a["active"] == null || MoneyMath.B(a, "active")) &&
                    MoneyMath.B(a, "creditLimitEnabled") && MoneyMath.D(a, "creditLimit") > 0d))
                {
                    var id = (string)customer["id"] ?? String.Empty;
                    double rawBalance;
                    if (id.Length == 0 || !accountBalances.TryGetValue(id, out rawBalance)) continue;
                    // Customer raw balance < 0 means "عليه" in the Android account engine.
                    var debt = rawBalance < -0.005d ? Math.Abs(rawBalance) : 0d;
                    var limit = MoneyMath.D(customer, "creditLimit");
                    if (debt <= limit + 0.005d || hasActiveLog("debt_limit", id) || hasActiveLog("debt_limit_exceeded", id)) continue;
                    var lastInvoice = invoices.Where(x => String.Equals((string)x["partyId"], id, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && String.IsNullOrWhiteSpace((string)x["annualClosingId"])).Select(stamp).DefaultIfEmpty(0L).Max();
                    var lastTransaction = transactions.Where(x => String.Equals((string)x["partyId"], id, StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && String.IsNullOrWhiteSpace((string)x["annualClosingId"])).Select(stamp).DefaultIfEmpty(0L).Max();
                    add("active-debt-" + id, "debt_limit", "⚠️ " + ((string)customer["name"] ?? "عميل") + " تجاوز سقف الدين",
                        "الرصيد عليه: " + debt.ToString("N2", CultureInfo.InvariantCulture) + " • الحد: " + limit.ToString("N2", CultureInfo.InvariantCulture),
                        Math.Max(lastInvoice, lastTransaction));
                    rows[rows.Count - 1]["targetId"] = id;
                }
            }

            if (canDaily)
            {
                foreach (var entry in journal.Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && !isEffectivelyPaid(x)))
                {
                    var id = (string)entry["id"] ?? String.Empty;
                    if (id.Length == 0) continue;
                    var amount = MoneyMath.D(entry, "remainingAmount");
                    if (amount <= 0.005d) amount = MoneyMath.D(entry, "amount");
                    var timestamp = (long)MoneyMath.D(entry, "createdAtTimestamp");
                    if (timestamp <= 0) timestamp = (long)MoneyMath.D(entry, "updatedAtTimestamp");
                    if (timestamp <= 0) timestamp = (long)MoneyMath.D(entry, "updatedAt");
                    if (timestamp <= 0) timestamp = stamp(entry);
                    if (timestamp <= 0)
                    {
                        DateTime parsed;
                        if (DateTime.TryParse((string)entry["date"] ?? String.Empty, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out parsed))
                            timestamp = new DateTimeOffset(parsed).ToUnixTimeMilliseconds();
                    }
                    var title = (string)entry["name"] ?? "قيد يومية";
                    var details = (string)entry["details"] ?? (string)entry["notes"] ?? String.Empty;
                    rows.Add(new JObject
                    {
                        ["id"] = "active-journal-" + id, ["type"] = "daily_journal",
                        ["title"] = "" + title + " — " + amount.ToString("N2", CultureInfo.InvariantCulture),
                        ["body"] = ((string)entry["date"] ?? String.Empty) + " • " + details,
                        ["createdAt"] = timestamp, ["targetId"] = id, ["isRead"] = false,
                        ["activeTransient"] = true, ["desktopIsRead"] = locallyRead != null && locallyRead.Contains("active-journal-" + id)
                    });
                }
            }

            if (canProducts)
            {
                var minimumDefault = Math.Max(0d, MoneyMath.D(store, "defaultMinStock"));
                foreach (var product in products.Where(x => !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived")))
                {
                    var id = (string)product["id"] ?? String.Empty;
                    if (id.Length == 0) continue;
                    var available = CompositeProductEngine.AvailableQuantity(product, products.ToList(), "ALL");
                    var minimum = MoneyMath.D(product, "minStock") > 0d ? MoneyMath.D(product, "minStock") : minimumDefault;
                    if (available > minimum + 0.000001d || hasActiveLog("low_stock", id)) continue;
                    var unit = (string)product["unit"] ?? "";
                    var timestamp = stamp(product);
                    rows.Add(new JObject
                    {
                        ["id"] = "active-stock-" + id, ["type"] = "low_stock",
                        ["title"] = "نقص مخزون: " + ((string)product["name"] ?? "صنف"),
                        ["body"] = "المتبقي: " + available.ToString("N2", CultureInfo.InvariantCulture) + " " + unit,
                        ["createdAt"] = timestamp, ["targetId"] = id, ["isRead"] = false,
                        ["activeTransient"] = true, ["desktopIsRead"] = locallyRead != null && locallyRead.Contains("active-stock-" + id)
                    });
                }
            }
            return rows;
        }

        private static bool MoneyBool(JObject value, string key)
        {
            if (value == null || value[key] == null) return false;
            return value[key].Type == JTokenType.Boolean ? value[key].Value<bool>() : String.Equals(value[key].ToString(), "true", StringComparison.OrdinalIgnoreCase) || value[key].ToString() == "1";
        }

        private void UpdateNotificationButton()
        {
            if (btnNotifications == null) return;
            var allowed = CanOpenSection("notifications");
            btnNotifications.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
            if (!allowed) return;
            // Do not scan accounts, transactions and products from a button refresh.
            var unread = _notificationCache.Count(x => !MoneyBool(x, "desktopIsRead") && !MoneyBool(x, "isRead"));
            btnNotifications.Content = unread > 0 ? "الإشعارات (" + unread.ToString(CultureInfo.InvariantCulture) + ")" : "الإشعارات";
            btnNotifications.ToolTip = unread > 0 ? "لديك " + unread + " إشعار غير مقروء" : "مركز الإشعارات والتنبيهات";
        }

        private void OpenNotifications_Click(object sender, RoutedEventArgs e) { OpenNotificationsCenter(); }

        private async void OpenNotificationsCenter()
        {
            if (!CanOpenSection("notifications"))
            {
                MessageBox.Show("لا تملك صلاحية عرض مركز الإشعارات.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning);
                UpdateNotificationButton();
                return;
            }
            if (!_notificationCacheReady)
            {
                try
                {
                    var initialSnapshot = await Task.Run(() => GetVisibleNotifications());
                    if (_closing) return;
                    _notificationCache = initialSnapshot ?? new List<JObject>();
                    _notificationCacheReady = true;
                    UpdateNotificationButton();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning("Notification cache build failed: " + ex.Message);
                    _notificationCache = new List<JObject>();
                    _notificationCacheReady = false;
                }
            }
            var canClearNotificationLog = _session != null && _session.IsOwner && !_session.IsSubUser;
            var windowRows = _notificationCache.Select(x => (JObject)x.DeepClone()).ToList();
            var window = new NotificationsCenterWindow(windowRows, canClearNotificationLog) { Owner = this };
            window.ClearLogRequested += () =>
            {
                if (!canClearNotificationLog) return;
                var mutations = _sync.GetCollection("notifications_outbox").Keys
                    .Select(id => LocalMutation.Delete("notifications_outbox", id)).ToList();
                if (mutations.Count > 0)
                {
                    try { _sync.CommitBatch(mutations); }
                    catch (Exception ex) { ErrorReporter.ReportOperational("مسح سجل الإشعارات", ex, "تعذر مسح سجل الإشعارات."); return; }
                }
                var preservedTransientIds = ReadLocallyReadNotificationIds()
                    .Where(id => id.StartsWith("active-debt-", StringComparison.Ordinal) ||
                        id.StartsWith("active-journal-", StringComparison.Ordinal) ||
                        id.StartsWith("active-stock-", StringComparison.Ordinal))
                    .ToList();
                _local.SetMeta(NotificationReadMetaKey(), new JArray(preservedTransientIds).ToString(Newtonsoft.Json.Formatting.None));
                _notificationCache = _notificationCache.Where(x => MoneyBool(x, "activeTransient")).ToList();
                UpdateNotificationButton();
                SafeFireAndForget(TrySyncAsync(false), "مسح سجل الإشعارات ومزامنته");
            };
            window.MarkReadRequested += ids =>
            {
                var requested = (ids ?? new List<string>()).Where(x => !String.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.Ordinal).ToList();
                // Active debt/journal/stock alerts are derived from live accounting data and
                // are not durable notification log rows. Their read marker is local to this
                // profile on every platform role, just like Android's transient alert prefs.
                var transientIds = requested.Where(id => id.StartsWith("active-debt-", StringComparison.Ordinal) ||
                    id.StartsWith("active-journal-", StringComparison.Ordinal) || id.StartsWith("active-stock-", StringComparison.Ordinal)).ToList();
                if (transientIds.Count > 0)
                {
                    var saved = ReadLocallyReadNotificationIds();
                    foreach (var id in transientIds) saved.Add(id);
                    _local.SetMeta(NotificationReadMetaKey(), new JArray(saved).ToString(Newtonsoft.Json.Formatting.None));
                }
                if (_session.IsOwner && !_session.IsSubUser)
                {
                    // Durable owner notifications share their read marker with every device.
                    var mutations = new List<LocalMutation>();
                    foreach (var id in requested.Except(transientIds, StringComparer.Ordinal))
                    {
                        var raw = _local.GetNode("notifications_outbox", id);
                        if (String.IsNullOrWhiteSpace(raw)) continue;
                        try
                        {
                            var notification = JObject.Parse(raw);
                            if (MoneyBool(notification, "isRead")) continue;
                            notification["id"] = id;
                            notification["isRead"] = true;
                            notification["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            if (String.IsNullOrWhiteSpace((string)notification["createdByUid"])) notification["createdByUid"] = _session.Uid ?? String.Empty;
                            mutations.Add(LocalMutation.Upsert("notifications_outbox", id, notification));
                        }
                        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Malformed notification skipped: " + ex.Message); }
                    }
                    if (mutations.Count > 0)
                    {
                        try
                        {
                            _sync.CommitBatch(mutations);
                            SafeFireAndForget(TrySyncAsync(false), "مزامنة حالة قراءة الإشعارات");
                        }
                        catch (Exception ex) { ErrorReporter.ReportOperational("تحديث حالة قراءة الإشعارات", ex, "تعذر حفظ حالة قراءة الإشعارات."); }
                    }
                }
                else
                {
                    var saved = ReadLocallyReadNotificationIds();
                    foreach (var id in requested) saved.Add(id);
                    _local.SetMeta(NotificationReadMetaKey(), new JArray(saved).ToString(Newtonsoft.Json.Formatting.None));
                }
                var requestedSet = new HashSet<string>(requested, StringComparer.Ordinal);
                foreach (var cached in _notificationCache)
                {
                    if (!requestedSet.Contains((string)cached["id"] ?? String.Empty)) continue;
                    cached["desktopIsRead"] = true;
                    cached["isRead"] = true;
                }
                UpdateNotificationButton();
            };
            window.NotificationActivated += item =>
            {
                var type = ((string)item["type"] ?? String.Empty).ToLowerInvariant();
                if (type == "low_stock") Navigate("products");
                else if (type == "debt_limit" || type == "debt_limit_exceeded") Navigate("accounts");
                else if (type == "daily_journal" || type == "journal_overdue" || type == "daily_journal_overdue" || type == "overdue_journal") Navigate("dailyJournalEntries");
                else if (type == "chat_message")
                {
                    _pendingChatConvType = ((string)item["convType"] ?? String.Empty).Trim();
                    _pendingChatConvId = ((string)item["convId"] ?? (string)item["groupId"] ?? String.Empty).Trim();
                    // Incoming DM notifications identify the peer by senderChatId. recipientChatId
                    // points to the receiving account itself and must never be opened as the peer.
                    _pendingChatPeerId = ((string)item["peerChatId"] ?? (string)item["senderChatId"] ?? String.Empty).Trim();
                    Navigate("teamChat");
                }
                else if (type == "smart_weekly_recap" || type == "smart_monthly_recap") Navigate("statistics");
            };
            window.ShowDialog();
            UpdateNotificationButton();
        }

        private bool CanViewTransaction(JObject tx)
        {
            if (tx == null || MoneyMath.B(tx, "isDeleted") || MoneyMath.B(tx, "isArchived")) return false;
            var type = (string)tx["type"] ?? String.Empty;
            if (HasPermission("view_reports")) return true;
            if (type == "sale_return" || type == "sales_return" || type == "return_sale")
                return HasAnyPermission("manage_returns", "view_sales");
            if (type == "purchase_return" || type == "purchases_return" || type == "return_purchase")
                return HasAnyPermission("manage_returns", "view_purchases");
            if (type == "sale_invoice" || type == "sale" || type == "add_debt")
                return HasPermission("view_sales");
            if (type == "purchase_invoice" || type == "purchase")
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

        private static bool IsReturnTransactionRecord(JObject tx)
        {
            if (tx == null) return false;
            var type = ((string)tx["type"] ?? String.Empty).Trim().ToLowerInvariant();
            var id = (string)tx["id"] ?? String.Empty;
            return type == "sale_return" || type == "sales_return" || type == "return_sale" ||
                type == "purchase_return" || type == "purchases_return" || type == "return_purchase" ||
                id.StartsWith("TX-RET-", StringComparison.OrdinalIgnoreCase);
        }

        private static string ReturnMovementGroupKey(string invoiceId, JToken updatedAt)
        {
            if (String.IsNullOrWhiteSpace(invoiceId) || updatedAt == null || updatedAt.Type == JTokenType.Null) return String.Empty;
            var stamp = updatedAt.Type == JTokenType.String ? updatedAt.Value<string>() : updatedAt.ToString(Formatting.None);
            return invoiceId + "\u001f" + stamp;
        }

        private static void AddReturnMovement(IDictionary<string, List<JObject>> target, string key, JObject movement)
        {
            if (target == null || String.IsNullOrWhiteSpace(key) || movement == null) return;
            List<JObject> list;
            if (!target.TryGetValue(key, out list)) target[key] = list = new List<JObject>();
            list.Add(movement);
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
                case "sale_return": case "sales_return": case "return_sale": return "مرتجع مبيعات";
                case "purchase_return": case "purchases_return": case "return_purchase": return "مرتجع مشتريات";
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
            if (String.Equals((string)tx["type"], "manual_journal", StringComparison.OrdinalIgnoreCase)) return HasPermission("manage_accounts");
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

        private async Task LoadDashboardAsync()
        {
            DashboardPanel.Visibility = Visibility.Collapsed; StatisticsPanel.Visibility = Visibility.Collapsed; DataPanel.Visibility = Visibility.Visible;
            WorkspaceToolbar.Visibility = Visibility.Collapsed; WorkspaceFilters.Visibility = Visibility.Collapsed;
            var dashboard = PageHost.Content as DashboardView;
            if (dashboard == null) return;
            if (_dashboardLoadCancellation != null) { try { _dashboardLoadCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            var cancellation = new System.Threading.CancellationTokenSource();
            _dashboardLoadCancellation = cancellation;
            var generation = ++_dashboardLoadGeneration;
            var canManageClosing = HasPermission("manage_daily_closing");
            var canViewProfit = HasPermission("view_dashboard_profit");
            var userLabel = String.IsNullOrWhiteSpace(_session.Name) ? "المستخدم" : _session.Name + " • " + _session.RoleLabel;
            try
            {
                var result = await Task.Run(() => BuildDashboardSnapshot(cancellation.Token), cancellation.Token);
                if (_closing || cancellation.IsCancellationRequested || generation != _dashboardLoadGeneration || !Object.ReferenceEquals(PageHost.Content, dashboard)) return;
                txtStoreName.Text = result.StoreName;
                if (txtUser != null) txtUser.Text = userLabel;
                dashboard.SetMetrics("عدد الحسابات النشطة: " + result.ActiveAccounts,
                    "عدد فواتير اليوم: " + result.SalesCount,
                    "عدد فواتير الشراء اليوم: " + result.PurchasesCount,
                    "إجمالي الأصناف: " + result.ProductCount,
                    "تذكيرات اليومية اليوم: " + result.DailyJournalCount,
                    "الحركات المالية اليوم: " + result.TodayTransactions,
                    result.TodayClosing ? "تم إغلاق صندوق اليوم" : "لم يتم إغلاق صندوق اليوم بعد");
                Dispatcher.BeginInvoke(new Action(CheckScheduledDebtReminder), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                ShowMainCashBalance(dashboard);
                dashboard.SetClosingAvailable(!result.TodayClosing, canManageClosing);
                dashboard.SetTodayProfit(result.TodayNetProfit, result.ShowTodayProfit, canViewProfit);
            }
            catch (OperationCanceledException cancelError) { System.Diagnostics.Trace.TraceInformation("Background operation cancelled: " + cancelError.Message); }
            catch (Exception ex)
            {
                if (!_closing && generation == _dashboardLoadGeneration)
                    txtPending.Text = "تعذر قراءة مؤشرات الرئيسية: " + ex.Message;
            }
            finally
            {
                if (Object.ReferenceEquals(_dashboardLoadCancellation, cancellation)) _dashboardLoadCancellation = null;
                cancellation.Dispose();
            }
        }

        private DashboardLoadResult BuildDashboardSnapshot(System.Threading.CancellationToken token)
        {
            var store = ReadStore() ?? new JObject();
            var accounts = ReadObjects("accounts", token);
            var activeAccounts = accounts.Count(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")));
            token.ThrowIfCancellationRequested();
            var transactions = ReadObjects("transactions", token);
            var today = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var allInvoices = ReadObjects("invoices", token);
            var allActiveInvoices = allInvoices.Where(i => !MoneyMath.B(i, "isDeleted") && !MoneyMath.B(i, "isArchived") && !String.Equals((string)i["status"], "deleted", StringComparison.OrdinalIgnoreCase)).ToList();
            var invoicesToday = allActiveInvoices.Where(i => ServiceDailyInvoiceEngine.NormalizeDateStrict(i["date"]?.ToString()) == today).ToList();
            var saleCount = invoicesToday.Count(i => i["kind"]?.ToString() == "sale" && !MoneyMath.B(i, "isWholesaleSaleV31"));
            var purchaseCount = invoicesToday.Count(i => i["kind"]?.ToString() == "purchase");
            var products = ReadObjects("products", token);
            var journalCount = ReadObjects("dailyJournalEntries", token).Count(j => ServiceDailyInvoiceEngine.NormalizeDateStrict(j["date"]?.ToString()) == today && !MoneyMath.B(j, "isDeleted") && !MoneyMath.B(j, "isArchived"));
            var todayClosing = ReadObjects("dailyClosings", token).Any(c => ServiceDailyInvoiceEngine.NormalizeDateStrict(c["date"]?.ToString()) == today && !MoneyMath.B(c, "isDeleted") && !MoneyMath.B(c, "isArchived"));
            token.ThrowIfCancellationRequested();
            var profit = ReportsEngine.Build("profit_loss", today, today,
                accounts,
                transactions, allInvoices, products,
                ReadObjects("stockMovements", token), ReadObjects("serviceOrders", token), ReadObjects("printingCopyRecordsV31", token),
                store, ReadObjects("dailyClosings", token), ReadObjects("dailyJournalEntries", token));
            var netProfit = profit == null || profit.MetricValues == null || profit.MetricValues.Length == 0 ? "0.00" : profit.MetricValues[0];
            return new DashboardLoadResult
            {
                StoreName = String.IsNullOrWhiteSpace(store["name"]?.ToString()) ? "محاسب الراشدي" : store["name"].ToString(),
                ActiveAccounts = activeAccounts, SalesCount = saleCount, PurchasesCount = purchaseCount, ProductCount = products.Count(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived")),
                DailyJournalCount = journalCount, TodayTransactions = transactions.Count(t => ServiceDailyInvoiceEngine.NormalizeDateStrict(t["date"]?.ToString()) == today && !MoneyMath.B(t, "isDeleted") && !MoneyMath.B(t, "isArchived")),
                TodayClosing = todayClosing, TodayNetProfit = netProfit, ShowTodayProfit = store["showTodayProfitOnDashboard"] == null || MoneyMath.B(store, "showTodayProfitOnDashboard")
            };
        }

        private async Task LoadStatisticsAsync()
        {
            StatisticsPanel.Visibility = Visibility.Collapsed;
            DashboardPanel.Visibility = Visibility.Collapsed;
            DataPanel.Visibility = Visibility.Visible;
            WorkspaceToolbar.Visibility = Visibility.Collapsed; WorkspaceFilters.Visibility = Visibility.Collapsed;
            var statsView = PageHost.Content as StatisticsView;
            if (statsView == null) return;
            if (_statisticsLoadCancellation != null) { try { _statisticsLoadCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            var cancellation = new System.Threading.CancellationTokenSource();
            _statisticsLoadCancellation = cancellation;
            var generation = ++_statisticsLoadGeneration;
            var today = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var isAllEmpty = String.IsNullOrWhiteSpace(statsView.FromDate) && String.IsNullOrWhiteSpace(statsView.ToDate);
            var from = isAllEmpty ? "2000-01-01" : (String.IsNullOrWhiteSpace(statsView.FromDate) ? today : statsView.FromDate);
            var to = isAllEmpty ? "2099-12-31" : (String.IsNullOrWhiteSpace(statsView.ToDate) ? today : statsView.ToDate);
            if (String.CompareOrdinal(from, to) > 0) { var swap = from; from = to; to = swap; }
            var canViewSmartRecap = HasPermission("view_smart_recap");
            try
            {
                var result = await Task.Run(() => BuildStatisticsSnapshot(from, to, cancellation.Token), cancellation.Token);
                if (_closing || cancellation.IsCancellationRequested || generation != _statisticsLoadGeneration || !Object.ReferenceEquals(PageHost.Content, statsView)) return;
                metricsList.ItemsSource = result.Metrics;
                txtSmartRecap.Text = result.RecapText;
                if (smartRecapPanel != null) smartRecapPanel.Visibility = canViewSmartRecap ? Visibility.Visible : Visibility.Collapsed;
                statsView.SetMetrics(result.Sales, result.TodayProfit, result.Purchases, result.Expenses, result.Liquidity, result.InventoryValue,
                    "مبالغ لنا لدى العملاء " + result.CustomerDebt + " • مبالغ علينا للموردين " + result.SupplierDue + " • سيولة " + result.Liquidity + " • تكلفة المخزون " + result.InventoryValue + (canViewSmartRecap ? " • " + result.RecapText : ""));
                statsView.RecordsGrid.ItemsSource = result.RecordRows;
                statsView.SetFinancials(result.NSales, result.NCost, result.NGross, result.NExpenses, result.NNet, result.NMainCash,
                    HasPermission("view_report_profit") && HasPermission("view_product_cost"), HasPermission("manage_cashboxes"));
            }
            catch (OperationCanceledException cancelError) { System.Diagnostics.Trace.TraceInformation("Background operation cancelled: " + cancelError.Message); }
            catch (Exception ex)
            {
                if (!_closing && generation == _statisticsLoadGeneration && Object.ReferenceEquals(PageHost.Content, statsView))
                {
                    metricsList.ItemsSource = new List<MetricItem>();
                    txtSmartRecap.Text = "تعذر حساب مؤشرات اليوم من البيانات الحالية: " + ex.Message;
                    if (smartRecapPanel != null) smartRecapPanel.Visibility = canViewSmartRecap ? Visibility.Visible : Visibility.Collapsed;
                    statsView.SetMetrics("—", "—", "—", "—", "—", "—", canViewSmartRecap ? txtSmartRecap.Text : "تعذر حساب المؤشرات الحالية.");
                }
            }
            finally
            {
                if (Object.ReferenceEquals(_statisticsLoadCancellation, cancellation)) _statisticsLoadCancellation = null;
                cancellation.Dispose();
            }
        }

        private static double StatisticsEffectiveInvoiceSubtotal(JObject invoice)
        {
            var subtotal = MoneyMath.D(invoice, "subtotal");
            if (subtotal > 0d) return subtotal;
            var items = invoice == null ? null : invoice["items"] as JArray;
            var total = (items ?? new JArray()).OfType<JObject>().Sum(x => Math.Max(0d,
                MoneyMath.D(x, "qty") * MoneyMath.D(x, "price") - MoneyMath.D(x, "discount")));
            return total > 0d ? total : Math.Max(0d, MoneyMath.D(invoice, "total"));
        }

        private static double StatisticsSaleReturnRevenue(JObject transaction)
        {
            var lines = transaction == null ? null : transaction["lines"] as JArray;
            var amount = (lines ?? new JArray()).OfType<JObject>()
                .Where(x => (string)x["accountId"] == "ACC-REV-RET" || (string)x["accountId"] == "ACC-REV-SALES")
                .Sum(x => MoneyMath.D(x, "debit"));
            return amount > 0d ? amount : Math.Max(0d, MoneyMath.D(transaction, "amount"));
        }

        private static double StatisticsSaleReturnCost(JObject transaction)
        {
            var lines = transaction == null ? null : transaction["lines"] as JArray;
            var rows = (lines ?? new JArray()).OfType<JObject>().ToList();
            var cogsCredit = rows.Where(x => String.Equals((string)x["accountId"], "ACC-COST-COGS", StringComparison.Ordinal))
                .Sum(x => MoneyMath.D(x, "credit"));
            if (cogsCredit > 0.005d) return cogsCredit;
            // Android 1.3.80 falls back to the inventory debit when older return
            // vouchers have no explicit COGS line.
            return rows.Where(x => String.Equals((string)x["accountId"], "ACC-ASSET-INV", StringComparison.Ordinal))
                .Sum(x => MoneyMath.D(x, "debit"));
        }

        private static double StatisticsPurchaseReturnValue(JObject transaction)
        {
            var lines = transaction == null ? null : transaction["lines"] as JArray;
            var amount = (lines ?? new JArray()).OfType<JObject>().Where(x => (string)x["accountId"] == "ACC-ASSET-INV")
                .Sum(x => MoneyMath.D(x, "credit"));
            return amount > 0d ? amount : Math.Max(0d, MoneyMath.D(transaction, "amount"));
        }

        private static double StatisticsLegacyReturnedRevenue(JObject invoice)
        {
            var netSubtotal = Math.Max(0d, StatisticsEffectiveInvoiceSubtotal(invoice) - Math.Max(0d, MoneyMath.D(invoice, "discount")) -
                (MoneyMath.B(invoice, "taxIncluded") ? Math.Max(0d, MoneyMath.D(invoice, "tax")) : 0d));
            if (String.Equals((string)invoice["status"], "returned", StringComparison.OrdinalIgnoreCase)) return netSubtotal;
            var returned = invoice["returnedQuantities"] as JObject;
            if (returned == null || !returned.Properties().Any()) return 0d;
            var subtotal = StatisticsEffectiveInvoiceSubtotal(invoice);
            if (subtotal <= 0.000001d) return 0d;
            var ratio = netSubtotal / subtotal;
            var items = (invoice["items"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            var totalQtyByProduct = items.GroupBy(x => (string)x["productId"] ?? (string)x["name"] ?? String.Empty, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Sum(x => MoneyMath.D(x, "qty")), StringComparer.Ordinal);
            double result = 0d;
            foreach (var item in items)
            {
                var id = (string)item["productId"] ?? (string)item["name"] ?? String.Empty;
                double totalQty; totalQtyByProduct.TryGetValue(id, out totalQty);
                var qty = MoneyMath.D(item, "qty");
                var returnedQty = returned[id] == null ? 0d : Math.Max(0d, MoneyMath.Safe(returned[id]));
                var allocated = totalQty > 0.000001d ? returnedQty * qty / totalQty : 0d;
                var lineNet = MoneyMath.D(item, "total");
                if (lineNet <= 0d) lineNet = Math.Max(0d, qty * MoneyMath.D(item, "price") - MoneyMath.D(item, "discount"));
                var unitNet = qty > 0.000001d ? lineNet / qty : MoneyMath.D(item, "price");
                result += allocated * unitNet * ratio;
            }
            return Math.Min(netSubtotal, Math.Max(0d, result));
        }

        private static double StatisticsLegacyReturnedCost(JObject invoice)
        {
            if (String.Equals((string)invoice["status"], "returned", StringComparison.OrdinalIgnoreCase)) return Math.Max(0d, MoneyMath.D(invoice, "totalCost"));
            var returned = invoice["returnedQuantities"] as JObject;
            if (returned == null || !returned.Properties().Any()) return 0d;
            var items = (invoice["items"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            var totalQtyByProduct = items.GroupBy(x => (string)x["productId"] ?? (string)x["name"] ?? String.Empty, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Sum(x => MoneyMath.D(x, "qty")), StringComparer.Ordinal);
            double result = 0d;
            foreach (var item in items)
            {
                var id = (string)item["productId"] ?? (string)item["name"] ?? String.Empty;
                double totalQty; totalQtyByProduct.TryGetValue(id, out totalQty);
                var qty = MoneyMath.D(item, "qty");
                var returnedQty = returned[id] == null ? 0d : Math.Max(0d, MoneyMath.Safe(returned[id]));
                var allocated = totalQty > 0.000001d ? returnedQty * qty / totalQty : 0d;
                result += allocated * Math.Max(0d, MoneyMath.D(item, "cost"));
            }
            return Math.Min(Math.Max(0d, MoneyMath.D(invoice, "totalCost")), Math.Max(0d, result));
        }

        private StatisticsLoadResult BuildStatisticsSnapshot(string statsFrom, string statsTo, System.Threading.CancellationToken token)
        {
            var accounts = ReadObjects("accounts", token);
            var invoices = ReadObjects("invoices", token);
            var products = ReadObjects("products", token);
            var transactions = ReadObjects("transactions", token);
            token.ThrowIfCancellationRequested();
            var store = ReadStore() ?? new JObject();
            var balances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, transactions, false, invoices, store,
                (store["annualClosings"] as JArray)?.OfType<JObject>());
            Func<string, double> sumCategory = cat => accounts.Where(a => a["category"]?.ToString() == cat && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"))
                .Sum(a => { double v; return balances.TryGetValue(a["id"]?.ToString() ?? "", out v) ? v : 0d; });
            var periodLabel = statsFrom == statsTo ? statsFrom : statsFrom + " إلى " + statsTo;
            Func<string, bool> inPeriod = date => PassDateRange(date, statsFrom, statsTo);
            var inactiveInvoiceIds = new HashSet<string>(invoices.Where(i => MoneyMath.B(i, "isDeleted") || MoneyMath.B(i, "isArchived") ||
                String.Equals((string)i["status"], "deleted", StringComparison.OrdinalIgnoreCase))
                .Select(i => (string)i["id"] ?? String.Empty).Where(id => id.Length > 0), StringComparer.Ordinal);
            var activeTransactions = transactions.Where(t => !MoneyMath.B(t, "isDeleted") && !MoneyMath.B(t, "isArchived") &&
                String.IsNullOrWhiteSpace((string)t["annualClosingId"]) &&
                (String.IsNullOrWhiteSpace((string)t["invoiceId"]) || !inactiveInvoiceIds.Contains((string)t["invoiceId"]))).ToList();
            var activeInvoices = invoices.Where(i => !MoneyMath.B(i, "isDeleted") && !MoneyMath.B(i, "isArchived") &&
                !String.Equals((string)i["status"], "deleted", StringComparison.OrdinalIgnoreCase)).ToList();
            var dayInvoices = activeInvoices.Where(i => inPeriod(i["date"]?.ToString())).ToList();
            var saleInvoices = dayInvoices.Where(i => String.Equals((string)i["kind"], "sale", StringComparison.OrdinalIgnoreCase)).ToList();
            var purchaseInvoices = dayInvoices.Where(i => String.Equals((string)i["kind"], "purchase", StringComparison.OrdinalIgnoreCase)).ToList();
            var saleReturnTransactions = activeTransactions.Where(t => inPeriod((string)t["date"]) &&
                (String.Equals((string)t["type"], "sale_return", StringComparison.OrdinalIgnoreCase) || String.Equals((string)t["type"], "sales_return", StringComparison.OrdinalIgnoreCase))).ToList();
            var purchaseReturnTransactions = activeTransactions.Where(t => inPeriod((string)t["date"]) &&
                String.Equals((string)t["type"], "purchase_return", StringComparison.OrdinalIgnoreCase)).ToList();
            var linkedSaleReturnIds = new HashSet<string>(activeTransactions.Where(t => String.Equals((string)t["type"], "sale_return", StringComparison.OrdinalIgnoreCase) ||
                String.Equals((string)t["type"], "sales_return", StringComparison.OrdinalIgnoreCase)).Select(t => (string)t["invoiceId"] ?? String.Empty)
                .Where(id => id.Length > 0), StringComparer.Ordinal);
            var linkedPurchaseReturnIds = new HashSet<string>(activeTransactions.Where(t => String.Equals((string)t["type"], "purchase_return", StringComparison.OrdinalIgnoreCase))
                .Select(t => (string)t["invoiceId"] ?? String.Empty).Where(id => id.Length > 0), StringComparer.Ordinal);
            var salesGross = saleInvoices.Sum(StatisticsEffectiveInvoiceSubtotal);
            var salesDiscounts = saleInvoices.Sum(i => Math.Max(0d, MoneyMath.D(i, "discount")));
            var includedSalesTax = saleInvoices.Where(i => MoneyMath.B(i, "taxIncluded")).Sum(i => Math.Max(0d, MoneyMath.D(i, "tax")));
            var grossSalesExTax = saleInvoices.Sum(i => Math.Max(0d, StatisticsEffectiveInvoiceSubtotal(i) - Math.Max(0d, MoneyMath.D(i, "discount")) -
                (MoneyMath.B(i, "taxIncluded") ? Math.Max(0d, MoneyMath.D(i, "tax")) : 0d)));
            var salesReturnsFromTransactions = saleReturnTransactions.Sum(StatisticsSaleReturnRevenue);
            var salesReturnsFallback = saleInvoices.Where(i => !linkedSaleReturnIds.Contains((string)i["id"] ?? String.Empty)).Sum(StatisticsLegacyReturnedRevenue);
            var salesReturns = salesReturnsFromTransactions + salesReturnsFallback;
            var sales = Math.Max(0d, grossSalesExTax - salesReturns);
            var grossPurchasesExTax = purchaseInvoices.Sum(i => Math.Max(0d, StatisticsEffectiveInvoiceSubtotal(i) - Math.Max(0d, MoneyMath.D(i, "discount")) -
                (MoneyMath.B(i, "taxIncluded") ? Math.Max(0d, MoneyMath.D(i, "tax")) : 0d)));
            var purchaseReturnsFromTransactions = purchaseReturnTransactions.Sum(StatisticsPurchaseReturnValue);
            var purchaseReturnsFallback = purchaseInvoices.Where(i => !linkedPurchaseReturnIds.Contains((string)i["id"] ?? String.Empty)).Sum(StatisticsLegacyReturnedRevenue);
            var purchases = Math.Max(0d, grossPurchasesExTax - purchaseReturnsFromTransactions - purchaseReturnsFallback);
            var expenses = activeTransactions.Where(t => inPeriod(t["date"]?.ToString()) &&
                (t["type"]?.ToString() == "expense" || t["type"]?.ToString() == "daily_expense")).Sum(t => MoneyMath.D(t, "amount"));
            var customerDebt = accounts.Where(a => String.Equals(a["category"]?.ToString(), "customer", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(a["category"]?.ToString(), "customers", StringComparison.OrdinalIgnoreCase))
                .Sum(a => { double v; balances.TryGetValue(a["id"]?.ToString() ?? "", out v); return Math.Max(0d, -v); });
            var supplierDue = accounts.Where(a => String.Equals(a["category"]?.ToString(), "supplier", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(a["category"]?.ToString(), "suppliers", StringComparison.OrdinalIgnoreCase))
                .Sum(a => { double v; balances.TryGetValue(a["id"]?.ToString() ?? "", out v); return Math.Max(0d, v); });
            var inventory = products.Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived") && !MoneyMath.B(p, "isComposite"))
                .Sum(p => MoneyMath.D(p, "currentQty") * DoubleEntryAndBalanceEngine.ResolveProductUnitCost(p, store));
            var linkedSaleReturnsAllDates = activeTransactions.Where(t => String.Equals((string)t["type"], "sale_return", StringComparison.OrdinalIgnoreCase) ||
                String.Equals((string)t["type"], "sales_return", StringComparison.OrdinalIgnoreCase)).ToList();
            var linkedReturnIdsAllDates = new HashSet<string>(linkedSaleReturnsAllDates.Select(t => (string)t["invoiceId"] ?? String.Empty)
                .Where(id => id.Length > 0), StringComparer.Ordinal);
            var grossCogs = saleInvoices.Sum(i => linkedReturnIdsAllDates.Contains((string)i["id"] ?? String.Empty) ? Math.Max(0d, MoneyMath.D(i, "totalCost")) :
                String.Equals((string)i["status"], "returned", StringComparison.OrdinalIgnoreCase) ? 0d :
                Math.Max(0d, MoneyMath.D(i, "totalCost") - StatisticsLegacyReturnedCost(i)));
            var salesReturnCogs = saleReturnTransactions.Sum(StatisticsSaleReturnCost);
            var grossProfitMargin = sales - Math.Max(0d, grossCogs - salesReturnCogs);
            var statsDailyClosings = ReadObjects("dailyClosings", token);
            var statsStockMovements = ReadObjects("stockMovements", token);
            var pnlReport = ReportsEngine.Build("profit_loss", statsFrom, statsTo, accounts, transactions, invoices, products,
                statsStockMovements, new List<JObject>(), new List<JObject>(), store, statsDailyClosings, new List<JObject>());
            double parsedNetProfit;
            var profit = pnlReport != null && pnlReport.MetricValues != null && pnlReport.MetricValues.Length > 0 && MoneyMath.TryParseDoubleInput(pnlReport.MetricValues[0], out parsedNetProfit)
                ? parsedNetProfit
                : (grossProfitMargin - expenses);
            var liquidity = sumCategory("cashbox") + sumCategory("bank") + sumCategory("wallet");
            var capitalReport = ReportsEngine.Build("capital_net_rep", statsFrom, statsTo, accounts, transactions, invoices, products,
                statsStockMovements, new List<JObject>(), new List<JObject>(), store, statsDailyClosings, new List<JObject>());
            double parsedNetCapital;
            var capital = capitalReport != null && capitalReport.MetricValues != null && capitalReport.MetricValues.Length > 2 && MoneyMath.TryParseDoubleInput(capitalReport.MetricValues[2], out parsedNetCapital)
                ? parsedNetCapital
                : (liquidity + inventory + customerDebt - supplierDue);
            var recap = SmartRecapEngine.Build(new JArray(invoices), true, DateTime.Today, new JArray(transactions));
            var recapText = "الفترة: " + recap.From.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + " إلى " + recap.To.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + " • المبيعات " + F(recap.Sales) + " • المشتريات " + F(recap.Purchases) + " • هامش المبيعات قبل المصاريف " + F(recap.GrossMargin) + " • عدد الفواتير " + recap.InvoiceCount + ". ملخص مبسط وليس بديلاً عن الملخص الذكي الأسبوعي/الشهري المرجعي.";
            return new StatisticsLoadResult
            {
                NSales = sales, NCost = Math.Max(0d, grossCogs - salesReturnCogs), NGross = grossProfitMargin, NExpenses = expenses, NNet = profit,
                NLiquidity = liquidity, NMainCash = balances.ContainsKey("ACC-CASH-MAIN") ? balances["ACC-CASH-MAIN"] : 0d,
                NCashboxes = sumCategory("cashbox"), NBanks = sumCategory("bank"), NWallets = sumCategory("wallet"),
                NInventory = inventory, NCustomerDebt = customerDebt, NSupplierDue = supplierDue,
                NSupplierAdvances = accounts.Where(a => a["category"]?.ToString() == "supplier" && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"))
                    .Sum(a => { double v; balances.TryGetValue(a["id"]?.ToString() ?? "", out v); return Math.Max(0d, -v); }),
                Sales = F(sales), TodayProfit = F(profit), Purchases = F(purchases), Expenses = F(expenses), Liquidity = F(liquidity), InventoryValue = F(inventory), CustomerDebt = F(customerDebt), SupplierDue = F(supplierDue), RecapText = recapText,
                Metrics = new List<MetricItem> {
                    new MetricItem("النقدية والبنوك والمحافظ", F(liquidity), "الأرصدة الحالية للصناديق والبنوك والمحافظ"),
                    new MetricItem("مبيعات الفترة", F(sales), periodLabel), new MetricItem("مشتريات الفترة", F(purchases), periodLabel),
                    new MetricItem("مصروفات الفترة", F(expenses), "من المعاملات المسجلة ضمن الفترة المحددة"),
                    new MetricItem("صافي ربح الفترة", F(profit), "مطابق لتقرير الأرباح والخسائر (شامل الإيرادات الأخرى والمصروفات)"),
                    new MetricItem("مبالغ لنا لدى العملاء", F(customerDebt), "مبالغ مستحقة لنا على حسابات العملاء"),
                    new MetricItem("مبالغ علينا للموردين", F(supplierDue), "مبالغ مستحقة للموردين"),
                    new MetricItem("قيمة المخزون بالتكلفة", F(inventory), "الكمية الحالية × تكلفة الوحدة"),
                    new MetricItem("صافي المركز المالي / رأس المال", F(capital), "مطابق لتقرير رأس المال وصافي المركز المالي")
                },
                RecordRows = new List<CloudRow> {
                    new CloudRow { Name = "النقدية والبنوك والمحافظ", Total = F(liquidity), Status = "أرصدة حالية" },
                    new CloudRow { Name = "مبالغ لنا لدى العملاء", Total = F(customerDebt), Status = "مستحق لنا" },
                    new CloudRow { Name = "مبالغ علينا للموردين", Total = F(supplierDue), Status = "مستحق لهم" },
                    new CloudRow { Name = "قيمة المخزون بالتكلفة", Total = F(inventory), Status = "قيمة دفترية" },
                    new CloudRow { Name = "صافي المركز المالي / رأس المال", Total = F(capital), Status = "صافي الأصول ناقص الالتزامات" }
                }
            };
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
            if (_reportCancellation != null) { try { _reportCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
            var reportCancellation = new System.Threading.CancellationTokenSource();
            _reportCancellation = reportCancellation;
            var token = reportCancellation.Token;
            var runToken = ++_reportRunToken;
            _lastReportFromDate = from;
            _lastReportToDate = to;
            var movementReport = reportKey == "stock_movement_rep";
            view.ShowMovementPicker(movementReport);
            if (movementReport)
                view.SetMovementProducts(ReadObjects("products").Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived"))
                    .OrderBy(p => (string)p["name"]).Select(p => new KeyValuePair<string, string>((string)p["id"] ?? "", (string)p["name"] ?? "")).ToList());
            var movementProductId = movementReport ? view.MovementProductId : null;
            view.SetReportResult(view.SelectedReportTitle, "جارٍ احتساب التقرير من بيانات قاعدة البيانات المحلية...", new[] { "الحالة" }, new[] { "جارٍ الحساب" });
            try
            {
                // قراءة SQLite وتحليل JSON والتجميع كلها خارج خيط WPF؛ لا نقرأ مجموعة كبيرة على واجهة المستخدم.
                var result = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var accountRows = ReadObjects("accounts", token);
                    var transactionRows = ReadObjects("transactions", token);
                    var invoiceRows = ReadObjects("invoices", token);
                    var productRows = ReadObjects("products", token);
                    var movementRows = ReadObjects("stockMovements", token);
                    var serviceRows = ReadObjects("serviceOrders", token);
                    var printingRows = ReadObjects("printingCopyRecordsV31", token);
                    var closingRows = ReadObjects("dailyClosings", token);
                    var dailyJournalRows = ReadObjects("dailyJournalEntries", token);
                    token.ThrowIfCancellationRequested();
                    var store = ReadStore();
                    return ReportsEngine.Build(reportKey, from, to, accountRows, transactionRows, invoiceRows, productRows, movementRows,
                        serviceRows, printingRows, store, closingRows, dailyJournalRows, movementProductId);
                }, token);

                if (runToken != _reportRunToken || PageHost.Content != view || view.SelectedReportKey != reportKey) return;
                _activeReportKey = reportKey;
                _lastReportResult = result;
                view.SetRows(result.Rows);
                view.SetReportResult(view.SelectedReportTitle, result.Explanation, result.MetricLabels, result.MetricValues);
                txtSectionSubtitle.Text = "التقرير " + view.SelectedReportTitle + " • الفترة من " + from + " إلى " + to + " • " + result.Rows.Count + " سجل";
            }
            catch (OperationCanceledException cancelError) { System.Diagnostics.Trace.TraceInformation("Background operation cancelled: " + cancelError.Message); }
            catch (Exception ex)
            {
                if (runToken != _reportRunToken || PageHost.Content != view) return;
                _lastReportResult = null;
                view.SetRows(new List<CloudRow>());
                view.SetReportResult("تعذر إنشاء التقرير", ex.Message, new[] { "الحالة" }, new[] { "فشل الحساب" });
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر إنشاء التقرير", ex, "تعذر إنشاء التقرير. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى.");
            }
            finally
            {
                if (Object.ReferenceEquals(_reportCancellation, reportCancellation)) _reportCancellation = null;
                reportCancellation.Dispose();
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
            List<string> headers;
            List<IList<string>> rows;
            BuildReportPdfTable(view.SelectedReportKey, rowsToExport, out headers, out rows);

            var metrics = new List<string>();
            if (String.IsNullOrWhiteSpace(view.CurrentSearchText) && _lastReportResult.MetricLabels != null)
                for (var i = 0; i < _lastReportResult.MetricLabels.Length; i++)
                    metrics.Add(_lastReportResult.MetricLabels[i] + ": " + (_lastReportResult.MetricValues != null && i < _lastReportResult.MetricValues.Length ? _lastReportResult.MetricValues[i] : "—"));
            var summary = String.Join("    •    ", metrics);
            if (!String.IsNullOrWhiteSpace(view.CurrentSearchText))
                summary = "نتائج البحث عن: " + view.CurrentSearchText + " • عدد السجلات المعروضة: " + rowsToExport.Count.ToString("N0", CultureInfo.InvariantCulture) + " • لم تُعرض إجماليات الفترة الكاملة لأن التصدير يقتصر على نتائج البحث.";
            else if (String.IsNullOrWhiteSpace(summary)) summary = "عدد السجلات: " + rowsToExport.Count.ToString("N0", CultureInfo.InvariantCulture);
            else summary += "    •    عدد السجلات المعروضة: " + rowsToExport.Count.ToString("N0", CultureInfo.InvariantCulture);
            var key = String.IsNullOrWhiteSpace(view.SelectedReportKey) ? "report" : view.SelectedReportKey;
            var title = view.SelectedReportTitle;
            var subtitle = (view.FromDate == "2000-01-01" && view.ToDate == "2099-12-31")
                ? "كل الفترات"
                : "الفترة من " + view.FromDate + " إلى " + view.ToDate;
            var store = ReadStore() ?? new JObject();
            PdfDocumentPreviewWindow.ShowPreview(this, title, subtitle, summary, headers, rows,
                key + "-" + view.FromDate + "-" + view.ToDate + ".pdf", path =>
                {
                    PdfExportService.ExportGridReport(path, First(store, "name", "storeName"), First(store, "address"), First(store, "phone"),
                        title, subtitle, summary, _session.Name, headers, rows, store);
                    VerifyPdfFile(path);
                }, store);
        }

        /// <summary>Builds the report-specific Arabic table exactly as the Android 18-report catalogue defines it.</summary>
        private static void BuildReportPdfTable(string reportKey, IList<CloudRow> sourceRows,
            out List<string> headers, out List<IList<string>> outputRows)
        {
            var rows = (sourceRows ?? new List<CloudRow>()).Where(x => x != null).ToList();
            Func<string, string> clean = value => String.IsNullOrWhiteSpace(value) ? "-" : value;
            Func<CloudRow, int, string> number = (row, index) => row != null && row.RowNumber == "★" ? "★" : (index + 1).ToString("N0", CultureInfo.InvariantCulture);
            var builtHeaders = new List<string>();
            var builtRows = new List<IList<string>>();
            Action<string[], Func<CloudRow, int, IList<string>>> build = (columnHeaders, selector) =>
            {
                builtHeaders = columnHeaders.ToList();
                for (var i = 0; i < rows.Count; i++) builtRows.Add(selector(rows[i], i));
            };
            switch (reportKey ?? String.Empty)
            {
                case "capital_net_rep":
                    build(new[] { "م", "البيان", "لنا (أصول)", "علينا (التزامات)" }, (r, i) => new List<string> { number(r, i), clean(r.Name), clean(r.Subtotal), clean(r.PaidAmount) }); break;
                case "profit_loss":
                    build(new[] { "بند قائمة الدخل", "التصنيف", "المبلغ" }, (r, i) => new List<string> { clean(r.Name), clean(r.Type), clean(r.Total) }); break;
                case "sales_rep": case "purchases_rep":
                    build(new[] { "م", "رقم الفاتورة", "التاريخ", reportKey == "sales_rep" ? "العميل" : "المورد", "الدفع", "الإجمالي", "المرتجع", "الصافي", "المدفوع", "المتبقي آجل" },
                        (r, i) => new List<string> { number(r, i), clean(r.Reference), clean(r.Date), clean(r.Name), PaymentMethodArabic(r.PaymentMethod),
                            clean(String.IsNullOrWhiteSpace(r.GrossAmount) ? r.Subtotal : r.GrossAmount), clean(r.ReturnedAmount), clean(r.Total), clean(r.PaidAmount), clean(r.RemainingAmount) }); break;
                case "customers": case "suppliers":
                    build(new[] { "م", "الاسم", "الهاتف", "إجمالي الفواتير", "المسدد", "الرصيد الصافي" },
                        (r, i) => new List<string> { number(r, i), clean(r.Name), clean(r.Phone), clean(r.GrossAmount), clean(r.PaidAmount), clean(r.Total) }); break;
                case "warehouse_statement_rep":
                    build(new[] { "م", "الكود", "الصنف", "الكمية", "التكلفة", "قيمة الشراء", "قيمة البيع" },
                        (r, i) => new List<string> { number(r, i), clean(String.IsNullOrWhiteSpace(r.Code) ? r.Reference : r.Code), clean(r.Name), clean(r.Quantity), clean(r.Cost), clean(r.Subtotal), clean(r.PaidAmount) }); break;
                case "products_perf":
                    build(new[] { "م", "الصنف", "الكمية المباعة", "قيمة المبيعات", "صافي الربح", "قيمة المخزون" },
                        (r, i) => new List<string> { number(r, i), clean(r.Name), clean(r.NetQuantity), clean(r.Subtotal), clean(r.Total), clean(r.InventoryValue) }); break;
                case "stock_movement_rep":
                    build(new[] { "الصنف", "الافتتاحي", "الوارد", "المنصرف", "الرصيد" },
                        (r, i) => new List<string> { clean(r.Name), clean(r.MinStock), clean(r.NetQuantity), clean(r.ReturnedQuantity), clean(r.Quantity) }); break;
                case "sales_by_product_rep": case "purchases_by_product_rep":
                    build(new[] { "م", "الصنف", "الوحدة", "الكمية الصافية", reportKey == "sales_by_product_rep" ? "قيمة المبيعات" : "قيمة المشتريات", "المرتجع", "قيمة المرتجع" },
                        (r, i) => new List<string> { number(r, i), clean(r.Name), clean(r.UnitName), clean(r.NetQuantity), clean(r.Subtotal), clean(r.ReturnedQuantity), clean(r.ReturnedAmount) }); break;
                case "low_stock":
                    build(new[] { "م", "الصنف", "الحالي", "الحد الأدنى", "سعر الشراء", "تكلفة التوريد المقترحة", "الحالة" },
                        (r, i) => new List<string> { number(r, i), clean(r.Name), clean(r.Quantity), clean(r.MinStock), clean(r.Cost), clean(r.RemainingAmount), clean(r.Status) }); break;
                case "cashboxes_banks_rep":
                    build(new[] { "م", "الحساب", "النوع", "إجمالي الوارد (عليه)", "إجمالي الصادر (له)", "الرصيد الحالي" },
                        (r, i) => new List<string> { number(r, i), clean(r.Name), clean(r.Type), clean(r.PaidAmount), clean(r.RemainingAmount), clean(r.Total) }); break;
                case "expenses_rep":
                    build(new[] { "م", "حساب المصروف", "النوع", "عدد الحركات", "الإجمالي" },
                        (r, i) => new List<string> { number(r, i), clean(r.Name), clean(r.Type), clean(r.ItemCount), clean(r.Total) }); break;
                case "daily_journal_rep":
                    build(new[] { "م", "التاريخ", "الاسم", "التفاصيل", "الحالة", "المبلغ" },
                        (r, i) => new List<string> { number(r, i), clean(r.Date), clean(r.Name), clean(r.Details), clean(r.Status), clean(r.Total) }); break;
                case "cashflow_rep":
                    build(new[] { "م", "التاريخ", "البيان", "الاتجاه", "المبلغ" },
                        (r, i) => new List<string> { number(r, i), clean(r.Date), clean(r.Name), clean(r.Type), clean(r.Total) }); break;
                case "debt_aging":
                    build(new[] { "م", "العميل", "الهاتف", "أقدم فاتورة", "فئة التأخر", "المتبقي عليه" },
                        (r, i) => new List<string> { number(r, i), clean(r.Name), clean(r.Phone), clean(r.Date), clean(r.PaymentMethod), clean(r.Total) }); break;
                case "daily_summary_rep":
                    build(new[] { "م", "التاريخ", "النوع", "البيان والتفاصيل", "المبلغ" },
                        (r, i) => new List<string> { number(r, i), clean(r.Date), clean(r.Type), clean(r.Name), clean(r.Total) }); break;
                case "balance_sheet":
                    build(new[] { "م", "الكود", "اسم الحساب", "إجمالي عليه", "إجمالي له", "الرصيد الصافي" },
                        (r, i) => new List<string> { number(r, i), clean(r.Reference), clean(r.Name), clean(r.DebitTotal), clean(r.CreditTotal), clean(r.Total) }); break;
                default:
                    builtHeaders = new List<string> { "م", "المرجع", "التاريخ", "البيان", "النوع", "المبلغ" };
                    for (var i = 0; i < rows.Count; i++) builtRows.Add(new List<string> { number(rows[i], i), clean(rows[i].Reference), clean(rows[i].Date), clean(rows[i].Name), clean(rows[i].Type), clean(rows[i].Total) }); break;
            }
            headers = builtHeaders;
            outputRows = builtRows;
        }

        private static string PaymentMethodArabic(string value)
        {
            switch ((value ?? String.Empty).Trim().ToLowerInvariant())
            {
                case "cash": return "نقدي";
                case "credit": return "آجل";
                case "mixed": return "مختلط";
                default: return String.IsNullOrWhiteSpace(value) ? "-" : value;
            }
        }

        private static void VerifyPdfFile(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 1024) throw new InvalidDataException("ملف PDF الناتج غير مكتمل أو فارغ.");
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var signature = new byte[8];
                if (stream.Read(signature, 0, signature.Length) != signature.Length || Encoding.ASCII.GetString(signature, 0, 8) != "%PDF-1.5")
                    throw new InvalidDataException("توقيع ملف PDF غير صحيح.");
            }
        }

        private JObject ReadStore()
        {
            return _workspace.ReadStore();
        }
        private IEnumerable<JObject> ReadObjects(string collection)
        {
            return _sync.GetCollection(collection).Values.Select(raw =>
            {
                try { return JObject.Parse(raw); }
                catch (Newtonsoft.Json.JsonException parseError)
                {
                    System.Diagnostics.Trace.TraceWarning("Malformed cached " + collection + " record was skipped: " + parseError.Message);
                    return null;
                }
            }).Where(x => x != null);
        }
        private List<JObject> ReadObjects(string collection, System.Threading.CancellationToken cancellationToken)
        {
            var rawRecords = _sync.GetCollection(collection);
            var result = new List<JObject>(rawRecords.Count);
            var index = 0;
            foreach (var record in rawRecords.Values)
            {
                if ((index++ & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                try { result.Add(JObject.Parse(record)); } catch (Newtonsoft.Json.JsonException parseError) { System.Diagnostics.Trace.TraceWarning("Malformed cached row in " + collection + " was skipped: " + parseError.Message); }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return result;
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

        private async void LoadRows()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(LoadRows));
                return;
            }
            if (dataGrid == null) return;

            if (_rowsLoadCancellation != null)
            {
                try { _rowsLoadCancellation.Cancel(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
            }
            var cancellation = new System.Threading.CancellationTokenSource();
            _rowsLoadCancellation = cancellation;
            var generation = ++_rowsLoadGeneration;
            var request = new RowLoadRequest
            {
                Collection = _collection,
                Section = _section,
                Query = (txtSearch.Text ?? String.Empty).Trim(),
                FromDate = WorkspaceDateText(dpDateFrom),
                ToDate = WorkspaceDateText(dpDateTo),
                ProductsArchivedMode = _productsArchivedMode,
                AccountCategoryFilter = _accountCategoryFilter,
                AccountBalanceFilter = _accountBalanceFilter,
                AccountSortFilter = _accountSortFilter,
                InvoicePaymentFilter = _invoicePaymentFilter,
                InvoiceStatusFilter = _invoiceStatusFilter,
                ServiceStatusFilter = _serviceStatusFilter,
                DailyJournalStatusFilter = _dailyJournalStatusFilter
            };

            // Clear once. The worker below builds a complete immutable row snapshot off the UI thread.
            _rows.ReplaceAll(null);
            if (txtPending != null) txtPending.Text = "جارٍ تحميل السجلات المحلية...";
            try
            {
                var result = await Task.Run(() => BuildRowsSnapshot(request, cancellation.Token), cancellation.Token);
                if (generation != _rowsLoadGeneration || cancellation.IsCancellationRequested || _closing) return;
                ApplyLoadedRows(result, request);
            }
            catch (OperationCanceledException cancelError) { System.Diagnostics.Trace.TraceInformation("Background operation cancelled: " + cancelError.Message); }
            catch (Exception ex)
            {
                if (generation == _rowsLoadGeneration && !_closing)
                {
                    if (txtPending != null) txtPending.Text = "تعذر تحميل السجلات";
                    Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تحميل بيانات القسم", ex,
                        "تعذر تحميل البيانات المحلية. لم يتم تغيير أي سجل؛ تحقق من سلامة قاعدة البيانات ثم أعد فتح القسم.");
                }
            }
            finally
            {
                if (Object.ReferenceEquals(_rowsLoadCancellation, cancellation)) _rowsLoadCancellation = null;
                cancellation.Dispose();
            }
        }

        private RowLoadResult BuildRowsSnapshot(RowLoadRequest request, System.Threading.CancellationToken cancellationToken)
        {
            var builtRows = new List<CloudRow>();
            IEnumerable<KeyValuePair<string, string>> records;
            if (request.Collection == "annualClosings")
            {
                var store = ReadStore(); JToken token = store["annualClosings"];
                if (token != null && token.Type == JTokenType.String) { try { token = JToken.Parse(token.ToString()); } catch { token = null; } }
                records = (token as JArray ?? new JArray()).OfType<JObject>().Select((o, i) => new KeyValuePair<string, string>(o["id"]?.ToString() ?? "ANNUAL-" + i, o.ToString(Formatting.None))).ToList();
            }
            else if (request.Collection == "store") records = new[] { new KeyValuePair<string, string>("__root__", _sync.GetNode("store", "__root__") ?? "{}") };
            else records = _sync.GetCollection(request.Collection);
            var query = request.Query;
            var fromDate = request.FromDate;
            var toDate = request.ToDate;
            var typeTag = request.Collection == "accounts" ? request.AccountCategoryFilter : "all";
            var archivedAccountsMode = request.Collection == "accounts" && String.Equals(typeTag, "archived", StringComparison.OrdinalIgnoreCase);
            var accountList = request.Collection == "accounts" ? ReadObjects("accounts", cancellationToken).ToList() : null;
            var transactionAccountNames = (request.Collection == "transactions")
                ? ReadObjects("accounts", cancellationToken).Where(a => !MoneyMath.B(a, "isDeleted"))
                    .GroupBy(a => (string)a["id"] ?? String.Empty, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => (string)g.First()["name"] ?? g.Key, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            var transactionInvoices = (request.Collection == "transactions")
                ? ReadObjects("invoices", cancellationToken).Where(i => !String.IsNullOrWhiteSpace((string)i["id"]))
                    .GroupBy(i => (string)i["id"], StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal)
                : new Dictionary<string, JObject>(StringComparer.Ordinal);
            var activeClosingIds = (request.Collection == "transactions")
                ? new HashSet<string>(ReadObjects("dailyClosings", cancellationToken).Where(c => !MoneyMath.B(c, "isDeleted") && !MoneyMath.B(c, "isArchived")).Select(c => (string)c["id"] ?? String.Empty), StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            var returnMovementsByTransactionId = new Dictionary<string, List<JObject>>(StringComparer.Ordinal);
            var returnMovementsByInvoiceAndTimestamp = new Dictionary<string, List<JObject>>(StringComparer.Ordinal);
            var returnProductNames = new Dictionary<string, string>(StringComparer.Ordinal);
            if (request.Collection == "transactions" && request.Section == "returns")
            {
                // Parse only return movements (not the full stock-movement collection) to keep
                // the read-only history usable on Windows 7 / 2 GB machines.
                var returnProductIds = new HashSet<string>(StringComparer.Ordinal);
                var rawMovements = _sync.GetCollection("stockMovements");
                var movementIndex = 0;
                foreach (var movementRecord in rawMovements)
                {
                    if ((movementIndex++ & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var rawMovement = movementRecord.Value ?? String.Empty;
                    if (rawMovement.IndexOf("MOV-RET-", StringComparison.OrdinalIgnoreCase) < 0 &&
                        rawMovement.IndexOf("مرتجع", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    JObject movement;
                    try { movement = JObject.Parse(rawMovement); }
                    catch (Newtonsoft.Json.JsonException parseError) { System.Diagnostics.Trace.TraceWarning("Malformed return stock movement was skipped: " + parseError.Message); continue; }
                    if (MoneyMath.B(movement, "isDeleted") || MoneyMath.B(movement, "isArchived")) continue;
                    var movementId = (string)movement["id"] ?? movementRecord.Key;
                    var movementType = (string)movement["type"] ?? String.Empty;
                    if (!movementId.StartsWith("MOV-RET-", StringComparison.OrdinalIgnoreCase) && movementType.IndexOf("مرتجع", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var returnTransactionId = (string)movement["returnTransactionId"] ?? String.Empty;
                    if (returnTransactionId.Length > 0) AddReturnMovement(returnMovementsByTransactionId, returnTransactionId, movement);
                    var invoiceId = (string)movement["docRef"] ?? String.Empty;
                    var movementKey = ReturnMovementGroupKey(invoiceId, movement["updatedAt"]);
                    if (movementKey.Length > 0) AddReturnMovement(returnMovementsByInvoiceAndTimestamp, movementKey, movement);
                    var productId = (string)movement["productId"] ?? String.Empty;
                    if (productId.Length > 0) returnProductIds.Add(productId);
                }
                if (returnProductIds.Count > 0)
                {
                    var rawProducts = _sync.GetCollection("products");
                    var productIndex = 0;
                    foreach (var productRecord in rawProducts)
                    {
                        if ((productIndex++ & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                        var rawProduct = productRecord.Value ?? String.Empty;
                        if (!rawProduct.Contains("\"id\"") || !rawProduct.Contains("\"name\"")) continue;
                        JObject product;
                        try { product = JObject.Parse(rawProduct); }
                        catch (Newtonsoft.Json.JsonException parseError) { System.Diagnostics.Trace.TraceWarning("Malformed return product lookup was skipped: " + parseError.Message); continue; }
                        var productId = (string)product["id"] ?? productRecord.Key;
                        if (!returnProductIds.Contains(productId) || MoneyMath.B(product, "isDeleted")) continue;
                        if (!returnProductNames.ContainsKey(productId)) returnProductNames[productId] = (string)product["name"] ?? productId;
                        if (returnProductNames.Count == returnProductIds.Count) break;
                    }
                }
            }
            var invoicePartyNames = (request.Collection == "invoices" || request.Collection == "quotations") ? ReadObjects("accounts", cancellationToken).Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived"))
                .GroupBy(a => (string)a["id"] ?? String.Empty, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (string)g.First()["name"] ?? g.Key, StringComparer.Ordinal) : null;
            var accountInvoices = request.Collection == "accounts" ? ReadObjects("invoices", cancellationToken)
                .Where(i => !String.IsNullOrWhiteSpace((string)i["id"]))
                .GroupBy(i => (string)i["id"], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal) : null;
            var allAccountTransactions = request.Collection == "accounts" ? ReadObjects("transactions", cancellationToken)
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
            var accountStoreSnapshot = request.Collection == "accounts" ? (ReadStore() ?? new JObject()) : null;
            Dictionary<string, double> balances = null;
            if (accountList != null) balances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accountList, accountBalanceTransactions,
                archivedAccountsMode, accountInvoices.Values, accountStoreSnapshot,
                (accountStoreSnapshot == null ? null : accountStoreSnapshot["annualClosings"] as JArray)?.OfType<JObject>());
            var transactionCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var lastActivityByAccount = new Dictionary<string, long>(StringComparer.Ordinal);
            var customAccountCategoryNames = request.Collection == "accounts"
                ? (ReadStore()["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>()
                    .Where(x => !MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isDeleted"))
                    .GroupBy(x => (string)x["id"] ?? "", StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => (string)g.First()["name"] ?? g.Key, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            var productStoreSnapshot = request.Collection == "products" ? ReadStore() : new JObject();
            var defaultWarehouseId = (string)productStoreSnapshot["defaultWarehouseId"] ?? "WH-MAIN";
            var productWarehouseNames = request.Collection == "products"
                ? ReadObjects("warehouses", cancellationToken).Where(w => !String.IsNullOrWhiteSpace((string)w["id"]))
                    .GroupBy(w => (string)w["id"], StringComparer.Ordinal)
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
            var productContext = new List<JObject>();
            var productContextIds = new HashSet<string>(StringComparer.Ordinal);
            var productComponentIds = new HashSet<string>(StringComparer.Ordinal);
            var productRecordLookup = records as IDictionary<string, string>;
            var processedRecordCount = 0;
            foreach (var kv in records)
            {
                if ((processedRecordCount++ & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                JObject o; try { o = JObject.Parse(kv.Value); } catch { continue; }
                if (request.Collection == "products" && MoneyMath.B(o, "isComposite"))
                {
                    if (productContextIds.Add(kv.Key)) productContext.Add(o);
                    foreach (var component in (o["compositeComponents"] as JArray ?? new JArray()).OfType<JObject>())
                    {
                        var componentId = (string)component["productId"] ?? String.Empty;
                        if (componentId.Length > 0) productComponentIds.Add(componentId);
                    }
                }
                if (MoneyMath.B(o, "isDeleted") && request.Collection != "products") continue;
                if (request.Collection == "transactions")
                {
                    if (!CanViewTransaction(o)) continue;
                    if (request.Section == "returns" && !IsReturnTransactionRecord(o)) continue;
                    var linkedInvoiceId = (string)o["invoiceId"] ?? String.Empty;
                    JObject linkedInvoice;
                    if (linkedInvoiceId.Length > 0 && transactionInvoices.TryGetValue(linkedInvoiceId, out linkedInvoice) &&
                        (request.Section != "returns" && (MoneyMath.B(linkedInvoice, "isDeleted") || MoneyMath.B(linkedInvoice, "isArchived")))) continue;
                    var linkedClosingId = (string)o["dailyClosingId"] ?? String.Empty;
                    if (linkedClosingId.Length > 0 && !activeClosingIds.Contains(linkedClosingId)) continue;
                }
                if (request.Collection == "accounts")
                {
                    var isArchivedAccount = MoneyMath.B(o, "isArchived");
                    if (archivedAccountsMode != isArchivedAccount) continue;
                    if (!archivedAccountsMode && o["active"] != null && !MoneyMath.B(o, "active")) continue;
                }
                else if (request.Collection == "products")
                {
                    var productInArchive = MoneyMath.B(o, "isDeleted") || MoneyMath.B(o, "isArchived");
                    if (productInArchive != (request.Section == "products" && request.ProductsArchivedMode)) continue;
                }
                else if (MoneyMath.B(o, "isArchived") && !(request.Collection == "serviceOrders" && request.ServiceStatusFilter == "archived")) continue;
                if (request.Collection == "serviceOrders")
                {
                    var isArchivedOrder = MoneyMath.B(o, "isArchived");
                    if (request.ServiceStatusFilter == "archived" && !isArchivedOrder) continue;
                    if (request.ServiceStatusFilter != "archived" && isArchivedOrder) continue;
                    if (request.ServiceStatusFilter != "all" && request.ServiceStatusFilter != "search" && request.ServiceStatusFilter != "archived" && !String.Equals(o["status"]?.ToString(), request.ServiceStatusFilter, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (request.Section == "sales" && (NormalizeInvoiceKind(o) != "sale" || MoneyMath.B(o, "isWholesaleSaleV31"))) continue;
                if (request.Section == "wholesale" && (NormalizeInvoiceKind(o) != "sale" || !MoneyMath.B(o, "isWholesaleSaleV31"))) continue;
                if (request.Section == "purchases" && NormalizeInvoiceKind(o) != "purchase") continue;
                if (request.Section == "returnable")
                {
                    var originalKind = NormalizeInvoiceKind(o);
                    if (originalKind != "sale" && originalKind != "purchase") continue;
                    if (String.Equals(o["status"]?.ToString(), "returned", StringComparison.OrdinalIgnoreCase)) continue;
                    if (MoneyMath.B(o, "isProgrammingAndPrintingDailyInvoiceV31")) continue;
                }
                if (request.Collection == "invoices" && request.InvoicePaymentFilter != "all" && !String.Equals((string)o["paymentMethod"] ?? "cash", request.InvoicePaymentFilter, StringComparison.OrdinalIgnoreCase)) continue;
                if (request.Collection == "invoices" && request.InvoiceStatusFilter == "unpaid" && MoneyMath.D(o, "remainingAmount") <= 0.005d) continue;
                if (request.Collection == "invoices" && request.InvoiceStatusFilter == "paid" && MoneyMath.D(o, "remainingAmount") > 0.005d) continue;
                var row = new CloudRow { Id = kv.Key, Reference = First(o, "number", "invoiceNumber", "docRef", "code"), Name = First(o, "partyName", "customerName", "supplierName", "name", "title", "description", "custName", "storeName", "email"), Date = First(o, "date", "createdAt"), Type = First(o, "kind", "type", "category", "roleLabel"), Quantity = First(o, "currentQty", "qty", "quantity", "paperCount"), Total = First(o, "total", "amount", "price", "salePrice"), Status = First(o, "status", "active", "conditionStatus"), Barcode = First(o, "barcode", "barCode"), Phone = First(o, "phone", "whatsapp", "custPhone"), RawJson = kv.Value };
                if (request.Collection == "stockAdjustments")
                {
                    var diffQty = MoneyMath.D(o, "diffQty");
                    var impactVal = MoneyMath.D(o, "totalImpact");
                    var reasonText = First(o, "reason", "notes");
                    var kindText = diffQty > 0.000001d ? "زيادة جرد" : diffQty < -0.000001d ? "تالف / عجز" : "تسوية";
                    row.Name = First(o, "productName", "name", "productId");
                    row.Reference = First(o, "warehouseName", "warehouseId");
                    row.Date = First(o, "date", "createdAt");
                    row.Type = String.IsNullOrWhiteSpace(reasonText) ? kindText : (kindText + " • " + reasonText);
                    row.Quantity = (diffQty > 0 ? "+" : "") + diffQty.ToString("0.###", CultureInfo.InvariantCulture);
                    row.Total = F(impactVal);
                    row.Status = diffQty > 0.000001d ? "زيادة" : "خصم";
                }
                if (request.Collection == "devices")
                {
                    var deviceId = (string)o["deviceId"] ?? (string)o["id"] ?? kv.Key;
                    var isOnline = MoneyMath.B(o, "online");
                    var isKicked = MoneyMath.B(o, "forceLogout");
                    row.Name = First(o, "deviceName", "userName", "platform");
                    row.Reference = deviceId;
                    row.Type = (MoneyMath.B(o, "isOwner") ? "المالك" : "مستخدم فرعي") + " • " + First(o, "platform");
                    row.Phone = First(o, "userEmail");
                    row.Status = isKicked ? "موقوف" : isOnline ? "متصل" : "غير متصل";
                    row.Date = FormatTimestampOrDate(First(o, "lastSeen", "lastSeenAt", "updatedAt"));
                    row.Details = "آخر اتصال: " + row.Date + " • الجهاز: " + deviceId + " • المستخدم: " + First(o, "userName", "userEmail");
                }
                if (request.Collection == "annualClosings")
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
                if (request.Collection == "products")
                {
                    row.Name = First(o, "name");
                    row.Code = First(o, "code");
                    row.Reference = row.Code;
                    row.IsComposite = MoneyMath.B(o, "isComposite");
                    row.Barcode = First(o, "barcode");
                    row.Category = String.IsNullOrWhiteSpace(First(o, "category")) ? "عام" : First(o, "category");
                    row.SearchIndex = String.Join(" ", row.Name, row.Code, row.Barcode, row.Category, row.Reference);
                    row.Unit = String.IsNullOrWhiteSpace(First(o, "unit")) ? "حبة" : First(o, "unit");
                    row.QuantityValue = MoneyMath.D(o, "currentQty");
                    row.CurrentQtyValue = row.QuantityValue;
                    row.Quantity = F(row.QuantityValue);
                    var costValue = MoneyMath.D(o, "avgCost");
                    if (costValue <= 0d) costValue = MoneyMath.D(o, "purchasePrice");
                    row.CostValue = HasPermission("view_product_cost") ? costValue : 0d;
                    row.Cost = HasPermission("view_product_cost") ? F(costValue) : String.Empty;
                    row.SalePriceValue = MoneyMath.D(o, "salePrice");
                    row.SalePrice = F(row.SalePriceValue);
                    row.WholesalePrice = F(MoneyMath.D(o, "wholesalePrice"));
                    row.MinStock = F(MoneyMath.D(o, "minStock"));
                    row.WarehouseId = defaultWarehouseId;
                    row.Warehouse = productWarehouseNames.ContainsKey(defaultWarehouseId) ? productWarehouseNames[defaultWarehouseId] : "المخزن الرئيسي";
                    var warehouseMap = o["warehouseQty"] as JObject;
                    row.HasWarehouseQtyMap = warehouseMap != null && warehouseMap.Properties().Any();
                    row.WarehouseQuantities = row.HasWarehouseQtyMap
                        ? warehouseMap.Properties().ToDictionary(x => x.Name, x => MoneyMath.Safe(x.Value), StringComparer.Ordinal)
                        : null;
                    var mappedWarehouseIds = row.WarehouseQuantities == null ? null : row.WarehouseQuantities.Keys.ToList();
                    row.OccupiedWarehouseIds = mappedWarehouseIds == null || mappedWarehouseIds.Count == 0 ? null : mappedWarehouseIds;
                    if (mappedWarehouseIds != null && mappedWarehouseIds.Count == 1)
                    {
                        row.WarehouseId = mappedWarehouseIds[0];
                        string warehouseName;
                        row.Warehouse = productWarehouseNames.TryGetValue(row.WarehouseId, out warehouseName) ? warehouseName : row.WarehouseId;
                    }
                    if (MoneyMath.B(o, "isDeleted")) row.Status = "محذوف";
                    else if (MoneyMath.B(o, "isArchived")) row.Status = "مؤرشف";
                    else if (MoneyMath.B(o, "isComposite")) row.Status = "صنف مركب";
                    else if (row.QuantityValue <= 0.000001d) row.Status = "نفد المخزون";
                    else if (row.QuantityValue <= MoneyMath.D(o, "minStock")) row.Status = "منخفض المخزون";
                    else row.Status = "متوفر";
                    row.Total = row.SalePrice;
                }
                if (request.Collection == "invoices")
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
                if (request.Collection == "quotations")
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
                if (request.Collection == "accounts")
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
                    if (!archivedAccountsMode && request.AccountBalanceFilter != "all" && !AccountMatchesBalanceFilter(o, accountBalance, request.AccountBalanceFilter)) continue;
                    builtRows.Add(row);
                    continue;
                }
                if (request.Collection == "serviceOrders")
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
                else if (request.Collection == "printingCopyRecordsV31")
                {
                    row.Reference = First(o, "dailyInvoiceId"); row.Date = First(o, "date"); row.Time = First(o, "time");
                    row.Name = First(o, "notes"); row.Quantity = First(o, "paperCount"); row.Total = F(MoneyMath.D(o, "price"));
                    row.Status = "عملية طباعة"; row.InvoiceReference = First(o, "dailyInvoiceId");
                }
                if (request.Collection == "transactions")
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
                    if (request.Section == "returns")
                    {
                        var returnTransactionId = (string)o["id"] ?? kv.Key;
                        var sourceInvoiceId = (string)o["invoiceId"] ?? String.Empty;
                        JObject sourceInvoice = null;
                        if (sourceInvoiceId.Length > 0) transactionInvoices.TryGetValue(sourceInvoiceId, out sourceInvoice);
                        var partyId = (string)o["partyId"] ?? (sourceInvoice == null ? String.Empty : (string)sourceInvoice["partyId"] ?? String.Empty);
                        string partyName;
                        row.Name = transactionAccountNames.TryGetValue(partyId, out partyName) ? partyName :
                            sourceInvoice == null ? First(o, "partyName", "customerName", "supplierName", "description") :
                            First(sourceInvoice, "partyName", "customerName", "supplierName", "name");
                        row.Reference = First(o, "docRef", "number", "id");
                        row.Date = First(o, "date", "createdAt", "updatedAt");
                        row.Time = First(o, "time");
                        row.Type = TransactionTypeLabel(o);
                        // A return's stored amount is the refund/settlement value. Do not fall
                        // back to summing journal debits, which can also include COGS reversals.
                        row.Total = HasJsonValue(o, "amount") ? F(MoneyMath.D(o, "amount")) : "—";
                        row.PaymentMethod = String.Empty;
                        row.PaidAmount = String.Empty;
                        row.RemainingAmount = String.Empty;
                        row.InvoiceReference = sourceInvoice == null ? sourceInvoiceId : First(sourceInvoice, "number", "invoiceNumber", "id");
                        row.User = First(o, "user", "createdBy", "updatedBy");

                        var returnedItems = (o["returnItems"] as JArray ?? new JArray()).OfType<JObject>().ToList();
                        var movementRows = new List<JObject>();
                        List<JObject> matchedMovements;
                        if (returnMovementsByTransactionId.TryGetValue(returnTransactionId, out matchedMovements))
                            movementRows.AddRange(matchedMovements);
                        if (movementRows.Count == 0)
                        {
                            var movementKey = ReturnMovementGroupKey(sourceInvoiceId, o["updatedAt"]);
                            if (movementKey.Length > 0 && returnMovementsByInvoiceAndTimestamp.TryGetValue(movementKey, out matchedMovements))
                                movementRows.AddRange(matchedMovements);
                        }
                        if (returnedItems.Count > 0)
                        {
                            row.ItemCount = returnedItems.Count.ToString("N0", CultureInfo.InvariantCulture);
                            row.Details = String.Join(" • ", returnedItems.Select(item =>
                            {
                                var itemName = First(item, "name", "productName", "productId");
                                var itemQty = MoneyMath.D(item, "qty");
                                return itemName + (itemQty > 0.000001d ? " × " + F(itemQty) : String.Empty);
                            }).Where(value => !String.IsNullOrWhiteSpace(value)));
                        }
                        else if (movementRows.Count > 0)
                        {
                            row.ItemCount = movementRows.Count.ToString("N0", CultureInfo.InvariantCulture);
                            row.Details = String.Join(" • ", movementRows.Select(movement =>
                            {
                                var productId = (string)movement["productId"] ?? String.Empty;
                                string productName;
                                if (!returnProductNames.TryGetValue(productId, out productName)) productName = productId;
                                var qty = Math.Abs(MoneyMath.D(movement, "qtyChange"));
                                return productName + (qty > 0.000001d ? " × " + F(qty) : String.Empty);
                            }).Where(value => !String.IsNullOrWhiteSpace(value)));
                        }
                        else
                        {
                            row.ItemCount = "—";
                            row.Details = "تفاصيل الأصناف غير متاحة في سجل هذه الحركة";
                        }
                        var returnDescription = First(o, "description", "typeLabel");
                        row.Status = returnDescription.IndexOf("كامل", StringComparison.OrdinalIgnoreCase) >= 0 ? "مرتجع كامل" :
                            returnDescription.IndexOf("جزئي", StringComparison.OrdinalIgnoreCase) >= 0 ? "مرتجع جزئي" : "منفذ";
                    }
                }
                else if (request.Collection == "dailyJournalEntries")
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
                    if (request.DailyJournalStatusFilter == "unpaid" && row.Status != "غير مسدد") continue;
                    if (request.DailyJournalStatusFilter == "partially_paid" && row.Status != "مسدد جزئياً") continue;
                    if (request.DailyJournalStatusFilter == "paid" && row.Status != "مسدد") continue;
                }
                else if (request.Collection == "dailyClosings")
                {
                    row.Reference = First(o, "number", "id"); row.Date = First(o, "date"); row.Time = First(o, "time");
                    row.Name = First(o, "cashboxName", "cashboxId"); row.Details = First(o, "notes"); row.Type = "إغلاق يومي";
                    row.OpeningBalance = F(MoneyMath.D(o, "openingCashBalance"));
                    var hasWindowsBookBalance = HasJsonValue(o, "bookBalance") || HasJsonValue(o, "systemCashBalance");
                    var expectedCash = HasJsonValue(o, "bookBalance") ? MoneyMath.D(o, "bookBalance")
                        : HasJsonValue(o, "systemCashBalance") ? MoneyMath.D(o, "systemCashBalance")
                        : MoneyMath.D(o, "expectedCashInDrawer");
                    row.Total = F(expectedCash) + (hasWindowsBookBalance ? String.Empty : " • صافي نقد اليوم");
                    var actualCash = HasJsonValue(o, "actualCashBalance") ? MoneyMath.D(o, "actualCashBalance") : MoneyMath.D(o, "actualCashCounted");
                    row.ActualBalance = F(actualCash);
                    var diff = HasJsonValue(o, "difference") ? MoneyMath.D(o, "difference")
                        : (HasJsonValue(o, "surplusAmount") || HasJsonValue(o, "deficitAmount")) ? MoneyMath.D(o, "surplusAmount") - MoneyMath.D(o, "deficitAmount")
                        : HasJsonValue(o, "differenceAmount") ? (actualCash >= expectedCash ? MoneyMath.D(o, "differenceAmount") : -MoneyMath.D(o, "differenceAmount"))
                        : HasJsonValue(o, "settlementDelta") ? MoneyMath.D(o, "settlementDelta")
                        : (hasWindowsBookBalance ? actualCash - expectedCash : 0d);
                    row.Difference = F(diff);
                    var receipts = HasJsonValue(o, "totalReceipts") ? MoneyMath.D(o, "totalReceipts")
                        : MoneyMath.D(o, "cashSalesTotal") + (HasJsonValue(o, "customerPaymentsIn") ? MoneyMath.D(o, "customerPaymentsIn") : MoneyMath.D(o, "customerReceiptsTotal"));
                    var payments = HasJsonValue(o, "totalPayments") ? MoneyMath.D(o, "totalPayments")
                        : MoneyMath.D(o, "cashPurchases") + MoneyMath.D(o, "debts") + MoneyMath.D(o, "cashReturnsTotal") + MoneyMath.D(o, "supplierPaymentsTotal") + MoneyMath.D(o, "dailyExpensesTotal") + MoneyMath.D(o, "operationalExpensesTotal");
                    row.Receipts = F(receipts); row.Payments = F(payments);
                    row.User = First(o, "createdBy", "user");
                    row.Status = MoneyMath.B(o, "isArchived") ? "مؤرشف" : "مغلق";
                }
                if (balances != null && accountList != null) { double bal; if (balances.TryGetValue(kv.Key, out bal)) row.Total = F(bal) + " • " + DoubleEntryAndBalanceEngine.BalanceStatus(bal); }
                if (request.Collection == "accounts" && typeTag != "all")
                {
                    var actualType = o["category"] == null ? "" : o["category"].ToString();
                    if (typeTag == "capital_drawings")
                    {
                        if (actualType != "capital" && actualType != "drawings") continue;
                    }
                    else if (!String.Equals(actualType, typeTag, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (!PassDateRange(row.Date, fromDate, toDate)) continue;
                if (query.Length > 0 &&
                    !ContainsIgnoreCase(row.Id, query) && !ContainsIgnoreCase(row.Name, query) &&
                    !ContainsIgnoreCase(row.Reference, query) && !ContainsIgnoreCase(row.InvoiceReference, query) &&
                    !ContainsIgnoreCase(row.Date, query) && !ContainsIgnoreCase(row.Time, query) && !ContainsIgnoreCase(row.Type, query) &&
                    !ContainsIgnoreCase(row.Details, query) && !ContainsIgnoreCase(row.Quantity, query) && !ContainsIgnoreCase(row.Total, query) &&
                    !ContainsIgnoreCase(row.Status, query) && !ContainsIgnoreCase(kv.Value, query)) continue;
                builtRows.Add(row);
            }
            if (request.Collection == "products" && productRecordLookup != null && productComponentIds.Count > 0)
            {
                foreach (var componentId in productComponentIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (productContextIds.Contains(componentId)) continue;
                    string componentJson;
                    if (!productRecordLookup.TryGetValue(componentId, out componentJson)) continue;
                    try
                    {
                        var component = JObject.Parse(componentJson);
                        if (!MoneyMath.B(component, "isComposite") && !MoneyMath.B(component, "isDeleted") && !MoneyMath.B(component, "isArchived"))
                        {
                            productContextIds.Add(componentId);
                            productContext.Add(component);
                        }
                    }
                    catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                }
            }
            if (request.Collection == "accounts" && request.AccountSortFilter != "default") builtRows = SortAccountRows(builtRows, request.AccountSortFilter);
            if (request.Collection == "invoices" || request.Collection == "quotations")
            {
                // Invoice and quotation lists are always newest-first, independent of tab,
                // filters or whether the source date is an ISO date or an epoch timestamp.
                builtRows = builtRows.OrderByDescending(InvoiceActivityTimestamp)
                    .ThenByDescending(r => r.Time ?? String.Empty, StringComparer.Ordinal)
                    .ThenByDescending(r => r.Reference ?? String.Empty, StringComparer.Ordinal).ToList();
            }
            else if (request.Collection == "transactions" || request.Collection == "dailyJournalEntries" || request.Collection == "dailyClosings")
            {
                builtRows = builtRows.OrderByDescending(r => r.Date ?? String.Empty, StringComparer.Ordinal)
                    .ThenByDescending(r => r.Time ?? String.Empty, StringComparer.Ordinal).ToList();
            }
            cancellationToken.ThrowIfCancellationRequested();
            var displayTotal = builtRows.Sum(r => ParseFirstNumber(r.Total));
            var journalTotal = request.Collection == "dailyJournalEntries" ? builtRows.Sum(r => ParseFirstNumber(r.Total)) : 0d;
            var journalPaid = request.Collection == "dailyJournalEntries" ? builtRows.Sum(r => ParseFirstNumber(r.PaidAmount)) : 0d;
            var journalRemaining = request.Collection == "dailyJournalEntries" ? builtRows.Sum(r => ParseFirstNumber(r.RemainingAmount)) : 0d;
            var debitTotal = request.Collection == "transactions" ? builtRows.Sum(r => ParseFirstNumber(r.DebitTotal)) : 0d;
            var creditTotal = request.Collection == "transactions" ? builtRows.Sum(r => ParseFirstNumber(r.CreditTotal)) : 0d;
            var closingReceipts = request.Collection == "dailyClosings" ? builtRows.Sum(r => ParseFirstNumber(r.Receipts)) : 0d;
            var closingPayments = request.Collection == "dailyClosings" ? builtRows.Sum(r => ParseFirstNumber(r.Payments)) : 0d;
            var closingDifference = request.Collection == "dailyClosings" ? builtRows.Sum(r => ParseFirstNumber(r.Difference)) : 0d;
            var invoiceTotal = request.Collection == "invoices" || request.Section == "returns" ? builtRows.Sum(r => ParseFirstNumber(r.Total)) : 0d;
            var invoicePaid = request.Collection == "invoices" ? builtRows.Sum(r => ParseFirstNumber(r.PaidAmount)) : 0d;
            var invoiceRemaining = request.Collection == "invoices" ? builtRows.Sum(r => ParseFirstNumber(r.RemainingAmount)) : 0d;
            var serviceTotal = request.Collection == "serviceOrders" ? builtRows.Sum(r => ParseFirstNumber(r.Total)) : 0d;
            var printingTotal = 0d; var printingQuantity = 0; var printingTodayTotal = 0d; var printingTodayQuantity = 0; var printingTodayCount = 0;
            if (request.Collection == "printingCopyRecordsV31")
            {
                var todayKey = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                foreach (var row in builtRows)
                {
                    int count; Int32.TryParse(row.Quantity, NumberStyles.Any, CultureInfo.InvariantCulture, out count);
                    var value = ParseFirstNumber(row.Total);
                    printingTotal += value; printingQuantity += count;
                    if (String.Equals(row.Date, todayKey, StringComparison.Ordinal)) { printingTodayTotal += value; printingTodayQuantity += count; printingTodayCount++; }
                }
            }
            var accountsOverview = request.Collection == "accounts" && accountList != null
                ? BuildAccountsOverviewSnapshot(accountList, balances, accountBalanceTransactions, archivedAccountsMode, builtRows, request.AccountCategoryFilter)
                : null;
            cancellationToken.ThrowIfCancellationRequested();
            return new RowLoadResult
            {
                Rows = builtRows,
                ProductContext = productContext,
                AccountsOverview = accountsOverview,
                DisplayTotal = displayTotal,
                JournalTotal = journalTotal,
                JournalPaid = journalPaid,
                JournalRemaining = journalRemaining,
                DebitTotal = debitTotal,
                CreditTotal = creditTotal,
                ClosingReceipts = closingReceipts,
                ClosingPayments = closingPayments,
                ClosingDifference = closingDifference,
                InvoiceTotal = invoiceTotal,
                InvoicePaid = invoicePaid,
                InvoiceRemaining = invoiceRemaining,
                ServiceTotal = serviceTotal,
                PrintingTotal = printingTotal,
                PrintingQuantity = printingQuantity,
                PrintingTodayTotal = printingTodayTotal,
                PrintingTodayQuantity = printingTodayQuantity,
                PrintingTodayCount = printingTodayCount
            };
        }

        private void ApplyLoadedRows(RowLoadResult result, RowLoadRequest request)
        {
            if (result == null || request == null || request.Collection != _collection || request.Section != _section) return;
            _rows.ReplaceAll(result.Rows);
            if (request.Collection == "accounts" && result.AccountsOverview != null)
                ApplyAccountsOverview(PageHost.Content as AccountsView, result.AccountsOverview);
            var productsPage = PageHost.Content as ProductsView;
            if (productsPage != null)
            {
                productsPage.SetProductContext(result.ProductContext);
                productsPage.RefreshFilters();
                if (request.Collection == "products" && !String.IsNullOrWhiteSpace(request.Query))
                {
                    var barcodeHit = result.Rows.FirstOrDefault(r => !String.IsNullOrWhiteSpace(r.Barcode) && r.Barcode.StartsWith(request.Query, StringComparison.OrdinalIgnoreCase));
                    if (barcodeHit != null)
                    {
                        productsPage.RecordsGrid.SelectedItem = barcodeHit;
                        productsPage.RecordsGrid.ScrollIntoView(barcodeHit);
                        try { Console.Beep(2600, 70); } catch { SystemSounds.Beep.Play(); }
                    }
                }
            }
            var journalPage = PageHost.Content as JournalView;
            if (journalPage != null && _collection == "dailyJournalEntries")
                journalPage.SetSummary("عدد التذكيرات: " + _rows.Count + " • الإجمالي: " + F(result.JournalTotal) + " • المدفوع: " + F(result.JournalPaid) + " • المتبقي: " + F(result.JournalRemaining));
            var dailyTransactionsPage = PageHost.Content as DailyTransactionsView;
            if (dailyTransactionsPage != null && _collection == "transactions")
            {
                dailyTransactionsPage.SetSummary("عدد الحركات: " + _rows.Count + " • إجمالي الجانب الأول: " + F(result.DebitTotal) + " • إجمالي الجانب المقابل: " + F(result.CreditTotal) + " • فرق التوازن: " + F(result.DebitTotal - result.CreditTotal));
            }
            var dailyClosingsPage = PageHost.Content as DailyClosingsView;
            if (dailyClosingsPage != null && _collection == "dailyClosings")
                dailyClosingsPage.SetSummary("عدد الإغلاقات: " + _rows.Count + " • المقبوضات: " + F(result.ClosingReceipts) + " • المدفوعات: " + F(result.ClosingPayments) + " • صافي فروق الجرد: " + F(result.ClosingDifference));
            var displayTotal = result.DisplayTotal;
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
                invoiceSummaryPage.SetSummary(_rows.Count, result.InvoiceTotal, result.InvoicePaid, result.InvoiceRemaining);
            }
            if (_section == "reports")
            {
                txtSectionSubtitle.Text = "فواتير محلية: " + _rows.Count + " • إجمالي الفواتير المعروضة: " + F(result.DisplayTotal);
            }
            var servicePageMetrics = PageHost.Content as ServiceOrdersView;
            if (servicePageMetrics != null) servicePageMetrics.SetSummary(_rows.Count, result.ServiceTotal);
            var printingPageMetrics = PageHost.Content as PrintingCopyingView;
            if (printingPageMetrics != null)
            {
                printingPageMetrics.SetMetrics(result.PrintingTodayTotal, result.PrintingTodayQuantity, result.PrintingTodayCount, result.PrintingTotal, result.PrintingQuantity);
            }
            txtPending.Text = "سجلات: " + _rows.Count + " • في انتظار المزامنة: " + _sync.PendingCount;
            var selectedRowForActions = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
            var selectedNodeForActions = selectedRowForActions == null ? null : TryParseRow(selectedRowForActions);
            btnEdit.IsEnabled = selectedNodeForActions != null &&
                (_collection == "invoices" ? CanEditInvoiceRecord(selectedNodeForActions) :
                 _collection == "quotations" ? (HasPermission("create_sales") || HasPermission("edit_delete_sales")) && !String.Equals((string)selectedNodeForActions["status"], "converted", StringComparison.OrdinalIgnoreCase) :
                 _collection == "accounts" ? CanManageAccountRecord((string)selectedNodeForActions["category"]) :
                 _collection == "products" ? (_section != "stockAdjustment" && HasPermission("manage_products")) :
                 _collection == "dailyJournalEntries" ? HasPermission("manage_daily_journal") :
                 _collection == "transactions" && _section == "transactions"
                     ? (CanEditTransaction(selectedNodeForActions) || !String.IsNullOrWhiteSpace((string)selectedNodeForActions["invoiceId"]))
                     :
                 _collection == "serviceOrders" || _collection == "printingCopyRecordsV31" ? HasPermission("manage_service_orders") : false);
            btnDelete.IsEnabled = selectedNodeForActions != null &&
                (_collection == "invoices" ? CanDeleteInvoiceRecord(selectedNodeForActions) :
                 _collection == "quotations" ? (HasPermission("create_sales") || HasPermission("edit_delete_sales")) && !MoneyMath.B(selectedNodeForActions, "isDeleted") && !String.Equals((string)selectedNodeForActions["status"], "converted", StringComparison.OrdinalIgnoreCase) :
                 _collection == "accounts" ? CanManageAccountRecord((string)selectedNodeForActions["category"]) :
                 _collection == "dailyJournalEntries" ? HasPermission("manage_daily_journal") :
                 _collection == "transactions" && _section == "transactions"
                     ? CanEditTransaction(selectedNodeForActions)
                     :
                 _collection == "serviceOrders" || _collection == "printingCopyRecordsV31" ? HasPermission("manage_service_orders") : false);
        }
        private async void OpenQuickDailyExpense(string presetNote)
        {
            try
            {
            if (!HasPermission("manage_expenses"))
            {
                MessageBox.Show("لا تملك صلاحية تسجيل المصروفات اليومية.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var account = await Task.Run(() =>
            {
                var accountsSnapshot = _workspace.ReadCollection("accounts");
                return accountsSnapshot.FirstOrDefault(a => String.Equals((string)a["id"], "ACC-EXP-DAILY", StringComparison.Ordinal) && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")))
                    ?? accountsSnapshot.FirstOrDefault(a => String.Equals((string)a["category"], "daily_expense", StringComparison.Ordinal) && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")));
            });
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
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر فتح المصروف اليومي", ex, "تعذر إكمال العملية بأمان. تحقق من البيانات والاتصال ثم أعد المحاولة.");
            }
        }

        private async void OpenAccountRow(CloudRow row)
        {
            if (row == null) return;
            JObject account = null;
            try
            {
                account = await Task.Run(() => _workspace.ReadCollection("accounts").FirstOrDefault(x =>
                    String.Equals((string)x["id"], row.Id, StringComparison.Ordinal) &&
                    !MoneyMath.B(x, "isDeleted")));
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

        private async Task HandleAccountActionAsync(string action)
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
                if (!CanAddAccountTransaction(category, (string)account["nature"])) { MessageBox.Show("لا تملك صلاحية تسجيل سند لهذا الحساب."); return; }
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
                try { await _workspace.ArchiveAccountAsync(accountId); LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة أرشفة الحساب"); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر أرشفة الحساب", ex, "تعذر أرشفة الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (action == "restore")
            {
                if (!CanManageAccountRecord(category)) { MessageBox.Show("لا تملك صلاحية استعادة هذا الحساب."); return; }
                try { await _workspace.RestoreAccountAsync(accountId); _accountCategoryFilter = "all"; LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة استعادة الحساب"); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر استعادة الحساب", ex, "تعذر استعادة الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (action == "delete")
            {
                if (!CanManageAccountRecord(category)) { MessageBox.Show("لا تملك صلاحية حذف هذا الحساب."); return; }
                if (MessageBox.Show("الحساب: " + row.Name + "\nالرقم: " + row.Reference + "\nالرصيد الحالي: " + (row.Total ?? "—") + "\nلن يُحذف إلا إذا كان بلا حركات أو فواتير ورصيده صفري. سيبقى الحذف منطقياً فقط. هل تريد المتابعة؟", "حذف حساب", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try { await _workspace.DeleteUnusedAccountAsync(accountId); LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة حذف الحساب"); }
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
                _accountDetailWindow = detail;
                _accountStatementPage = host;
                PageHost.Content = host;
                AnimateWorkspaceEntry(PageHost);
                ApplyDensityRecursive(PageHost);
                if (_darkTheme) ApplyThemeRecursive(PageHost);
                ShowBackBar("كشف الحساب: " + (account["name"] == null ? "" : account["name"].ToString()));
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح كشف الحساب", ex, "تعذر فتح كشف الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void OpenInvoicePreviewFromLedger(string invoiceId, Window owner)
        {
            try
            {
            if (String.IsNullOrWhiteSpace(invoiceId)) return;
            var data = await Task.Run(() => new
            {
                Invoice = _workspace.ReadCollection("invoices").FirstOrDefault(x => String.Equals((string)x["id"], invoiceId, StringComparison.Ordinal)),
                Store = ReadStore()
            });
            var invoice = data.Invoice;
            if (invoice == null || MoneyMath.B(invoice, "isDeleted")) { MessageBox.Show("الفاتورة المرتبطة غير موجودة أو محذوفة."); return; }
            var kind = (string)invoice["kind"] ?? "";
            var canView = kind == "purchase" ? HasPermission("view_purchases") || HasPermission("view_reports") :
                kind == "sale" || kind == "sale_return" ? HasPermission("view_sales") || HasPermission("view_reports") : HasPermission("view_reports");
            if (!canView) { MessageBox.Show("لا تملك صلاحية عرض تفاصيل هذه الفاتورة."); return; }
            try
            {
                var preview = new InvoiceDetailsWindow(invoice, data.Store, _session.Name, HasPermission("export_share_pdf")) { Owner = owner ?? this };
                preview.ShowDialog();
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح معاينة الفاتورة", ex, "تعذر فتح معاينة الفاتورة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر فتح معاينة الفاتورة من كشف الحساب", ex, "تعذر إكمال العملية بأمان. تحقق من البيانات والاتصال ثم أعد المحاولة.");
            }
        }

        private void OpenInvoiceForAccount(JObject account, Window owner)
        {
            if (account == null) return;
            var category = (string)account["category"] ?? "";
            var kind = (category == "supplier" || category == "suppliers") ? "purchase" : (category == "customer" || category == "customers") ? "sale" : "";
            if (kind.Length == 0) { MessageBox.Show("إنشاء فاتورة من كشف الحساب متاح للعملاء والموردين فقط."); return; }
            var requiredPermission = kind == "purchase" ? "create_purchases" : "create_sales";
            if (!HasPermission(requiredPermission)) { MessageBox.Show(kind == "purchase" ? "لا تملك صلاحية إنشاء فاتورة مشتريات." : "لا تملك صلاحية إنشاء فاتورة مبيعات."); return; }
            if (MoneyMath.B(account, "isDeleted") || MoneyMath.B(account, "isArchived")) { MessageBox.Show("الحساب محذوف أو مؤرشف؛ استعده قبل إنشاء فاتورة جديدة."); return; }
            try
            {
                var editor = new InvoiceEditorWindow(_workspace, kind, null, _session.Name, false, (string)account["id"], HasPermission("export_share_pdf"), HasPermission("create_sales") || HasPermission("edit_delete_sales"), HasPermission("create_purchases") || HasPermission("edit_delete_purchases"), HasPermission("manage_returns"), HasPermission("manage_wholesale_sales"), HasPermission("manage_products"), HasPermission("view_product_cost")) { Owner = owner ?? this };
                if (editor.ShowDialog() == true)
                {
                    LoadRows();
                    SafeFireAndForget(TrySyncAsync(false), "مزامنة فاتورة الحساب");
                }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر إنشاء الفاتورة", ex, "تعذر إنشاء الفاتورة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private static List<CloudRow> SortAccountRows(IEnumerable<CloudRow> source, string sortTag)
        {
            var rows = (source ?? Enumerable.Empty<CloudRow>()).ToList();
            if (rows.Count < 2) return rows;
            if (sortTag == "name") return rows.OrderBy(row => row.Name ?? String.Empty, StringComparer.CurrentCultureIgnoreCase).ToList();
            if (sortTag == "debt_desc") return rows.OrderByDescending(AccountDebtSortValue).ToList();
            if (sortTag == "transactions_desc") return rows.OrderByDescending(row => ParseInteger(row.Quantity)).ToList();
            if (sortTag == "recent") return rows.OrderByDescending(row => row.LastActivityAt).ToList();
            return rows;
        }

        private static double AccountDebtSortValue(CloudRow row)
        {
            if (row == null) return 0d;
            var balance = ParseFirstNumber(row.Total);
            JObject account = null;
            try { if (!String.IsNullOrWhiteSpace(row.RawJson)) account = JObject.Parse(row.RawJson); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
            var category = account == null ? String.Empty : (string)account["category"] ?? String.Empty;
            if (String.Equals(category, "customer", StringComparison.OrdinalIgnoreCase) || String.Equals(category, "customers", StringComparison.OrdinalIgnoreCase))
                return Math.Max(0d, -balance);
            if (String.Equals(category, "supplier", StringComparison.OrdinalIgnoreCase) || String.Equals(category, "suppliers", StringComparison.OrdinalIgnoreCase))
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

        private AccountsOverviewResult BuildAccountsOverviewSnapshot(
            IList<JObject> accounts,
            IDictionary<string, double> balances,
            IList<JObject> transactions,
            bool archivedMode,
            IList<CloudRow> rows,
            string selectedCategory)
        {
            var result = new AccountsOverviewResult();
            var sourceAccounts = accounts ?? new List<JObject>();
            var sourceTransactions = transactions ?? new List<JObject>();
            var active = sourceAccounts.Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active"))).ToList();
            var trialAccounts = sourceAccounts.Where(a => !MoneyMath.B(a, "isDeleted")).ToList();
            var activeTransactions = sourceTransactions.Where(t => !MoneyMath.B(t, "isArchived")).ToList();
            var activeBalances = !archivedMode && balances != null
                ? new Dictionary<string, double>(balances, StringComparer.Ordinal)
                : DoubleEntryAndBalanceEngine.ComputeAccountBalances(sourceAccounts, activeTransactions, false);
            double lahuTotal = 0d, alayhTotal = 0d, trialDebit = 0d, trialCredit = 0d;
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
            result.ActiveCount = active.Count;
            result.CanSeeTrial = HasPermission("view_reports") || HasPermission("view_capital_report") || HasPermission("manage_accounts");
            result.LahuTotal = lahuTotal;
            result.AlayhTotal = alayhTotal;
            result.TrialDifference = trialDebit - trialCredit;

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
                var subset = categoryId == "all"
                    ? active.Where(a => CanViewAccountCategory((string)a["category"])).ToList()
                    : active.Where(a => AccountMatchesCategory(a, categoryId)).ToList();
                var permitted = CanViewAccountCategory(categoryId);
                var balanceText = SummarizeAccountBalances(categoryId, subset, activeBalances, result.TrialDifference);
                summaries.Add(new AccountCategoryCardData { Id = categoryId, Count = subset.Count, IsRestricted = !permitted, BalanceText = balanceText, Description = categoryId == "all" ? "كل الحسابات النشطة" : titles[categoryId] + " • " + subset.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " حساب" });
            }
            var store = ReadStore();
            var customCategories = (store["customAccountCategories"] as JArray ?? new JArray()).OfType<JObject>()
                .Where(x => !MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isDeleted")).ToList();
            foreach (var custom in customCategories)
            {
                var id = (string)custom["id"] ?? String.Empty;
                if (id.Length == 0) continue;
                var subset = active.Where(a => String.Equals((string)a["category"], id, StringComparison.Ordinal)).ToList();
                var balanceText = SummarizeCustomAccountBalances(subset, activeBalances, (string)custom["nature"] ?? "debit");
                summaries.Add(new AccountCategoryCardData { Id = id, Count = subset.Count, IsRestricted = !CanViewAccountCategory(id), BalanceText = balanceText, Description = (string)custom["name"] + " • تصنيف مخصص" });
            }
            result.CustomCategories = customCategories;
            result.CategorySummaries = summaries;

            // One pass through transaction lines, instead of scanning the full transaction
            // history once for every expense account.
            var expenseIds = new HashSet<string>(active
                .Where(a => String.Equals((string)a["category"], "expense", StringComparison.OrdinalIgnoreCase))
                .Select(a => (string)a["id"] ?? String.Empty).Where(id => id.Length > 0), StringComparer.Ordinal);
            var expenseAmounts = new Dictionary<string, double>(StringComparer.Ordinal);
            var monthPrefix = DateTime.Today.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            foreach (var tx in sourceTransactions)
            {
                if (MoneyMath.B(tx, "isDeleted") || MoneyMath.B(tx, "isArchived") || !((string)tx["date"] ?? String.Empty).StartsWith(monthPrefix, StringComparison.Ordinal)) continue;
                foreach (var line in (tx["lines"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    var accountId = (string)line["accountId"] ?? String.Empty;
                    if (!expenseIds.Contains(accountId)) continue;
                    double value;
                    expenseAmounts.TryGetValue(accountId, out value);
                    expenseAmounts[accountId] = value + MoneyMath.D(line, "debit") - MoneyMath.D(line, "credit");
                }
            }
            result.ExpenseBreakdown = new List<KeyValuePair<string, double>>();
            foreach (var expenseAccount in active.Where(a => String.Equals((string)a["category"], "expense", StringComparison.OrdinalIgnoreCase)))
            {
                var expenseId = (string)expenseAccount["id"] ?? String.Empty;
                double amount;
                if (expenseAmounts.TryGetValue(expenseId, out amount) && amount > 0.005d)
                    result.ExpenseBreakdown.Add(new KeyValuePair<string, double>((string)expenseAccount["name"] ?? expenseId, amount));
            }

            selectedCategory = String.IsNullOrWhiteSpace(selectedCategory) ? "all" : selectedCategory;
            var customTitle = customCategories.FirstOrDefault(x => String.Equals((string)x["id"], selectedCategory, StringComparison.Ordinal));
            result.SelectedCategory = selectedCategory;
            result.SelectedTitle = titles.ContainsKey(selectedCategory) ? titles[selectedCategory] : customTitle == null ? selectedCategory : (string)customTitle["name"];
            result.ArchivedMode = archivedMode;

            var displayedIds = new HashSet<string>((rows ?? new List<CloudRow>()).Select(r => r.Id), StringComparer.Ordinal);
            double displayedLahu = 0d, displayedAlayh = 0d, displayedTrialDebit = 0d, displayedTrialCredit = 0d;
            foreach (var account in sourceAccounts.Where(a => displayedIds.Contains((string)a["id"] ?? String.Empty)))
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
            result.DisplayedCount = rows == null ? 0 : rows.Count;
            result.DisplayedLahu = displayedLahu;
            result.DisplayedAlayh = displayedAlayh;
            result.DisplayedTrialDifference = displayedTrialDebit - displayedTrialCredit;
            return result;
        }

        private void ApplyAccountsOverview(AccountsView page, AccountsOverviewResult result)
        {
            if (page == null || result == null) return;
            page.SetOverview(result.ActiveCount.ToString("N0", CultureInfo.InvariantCulture),
                result.CanSeeTrial ? F(result.LahuTotal) : "محمي",
                result.CanSeeTrial ? F(result.AlayhTotal) : "محمي",
                result.CanSeeTrial ? F(result.TrialDifference) : "محمي");
            page.SetCustomCategories(result.CustomCategories ?? new List<JObject>());
            page.SetCategorySummaries(result.CategorySummaries ?? new List<AccountCategoryCardData>());
            page.SetExpenseBreakdown(result.ExpenseBreakdown ?? new List<KeyValuePair<string, double>>());
            page.SetSelectedCategory(result.SelectedCategory, result.SelectedTitle, result.ArchivedMode,
                result.SelectedCategory != "all" || result.ArchivedMode);
            page.SetTableSummary(result.DisplayedCount, F(result.DisplayedLahu), F(result.DisplayedAlayh), F(result.DisplayedTrialDifference), result.ArchivedMode);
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
            if (category == "customer" || category == "customers") return "عليهم: " + F(owed) + " • لهم: " + F(credit);
            if (category == "supplier" || category == "suppliers") return "علينا: " + F(credit) + " • لنا: " + F(owed);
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
            if (category == "customer" || category == "customers") return HasAnyPermission("view_customers", "manage_customers", "view_accounts", "manage_accounts");
            if (category == "supplier" || category == "suppliers") return HasAnyPermission("view_suppliers", "manage_suppliers", "view_accounts", "manage_accounts");
            if (category == "all") return HasAnyPermission("view_accounts", "manage_accounts", "view_customers", "manage_customers", "view_suppliers", "manage_suppliers");
            return HasPermission("view_accounts") || HasPermission("manage_accounts");
        }

        private static JObject TryParseRow(CloudRow row)
        {
            if (row == null || String.IsNullOrWhiteSpace(row.RawJson)) return null;
            try { return JObject.Parse(row.RawJson); } catch { return null; }
        }

        private bool CanAddAccountTransaction(string category, string nature)
        {
            category = (category ?? String.Empty).Trim().ToLowerInvariant();
            // مطابقة الأندرويد (recordPartyLahuAlayhTransaction).
            if (category == "cashbox" || category == "bank" || category == "wallet") return HasPermission("manage_cashboxes") && HasPermission("add_payments");
            if (category == "capital" || category == "drawings" || category == "capital_drawings") return (_session != null && (_session.IsLocal || (_session.IsOwner && !_session.IsSubUser)));
            if (category == "expense" || category == "daily_expense") return HasPermission("manage_expenses");
            if (category == "customer" || category == "customers" || category == "supplier" || category == "suppliers") return HasPermission("add_payments");
            return (_session != null && (_session.IsLocal || (_session.IsOwner && !_session.IsSubUser))) || (!String.Equals(nature, "credit", StringComparison.OrdinalIgnoreCase) && HasPermission("add_payments") && HasPermission("manage_accounts"));
        }

        private bool CanManageAccountRecord(string category)
        {
            category = (category ?? String.Empty).Trim().ToLowerInvariant();
            if (category == "cashbox" || category == "bank" || category == "wallet") return HasPermission("manage_cashboxes");
            if (category == "customer" || category == "customers") return HasAnyPermission("manage_customers", "manage_accounts");
            if (category == "supplier" || category == "suppliers") return HasAnyPermission("manage_suppliers", "manage_accounts");
            return HasPermission("manage_accounts");
        }

        private bool CanCreateAccountInSelectedCategory()
        {
            var category = (_accountCategoryFilter ?? "all").Trim().ToLowerInvariant();
            if (category == "cashbox" || category == "bank" || category == "wallet") return HasPermission("manage_cashboxes");
            if (category == "customer" || category == "customers") return HasAnyPermission("manage_customers", "manage_accounts");
            if (category == "supplier" || category == "suppliers") return HasAnyPermission("manage_suppliers", "manage_accounts");
            return HasPermission("manage_accounts");
        }

        private async void CreateAccountFromAccountsView()
        {
            try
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
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر إنشاء الحساب من شاشة الحسابات", ex, "تعذر إكمال العملية بأمان. تحقق من البيانات والاتصال ثم أعد المحاولة.");
            }
        }

        private static bool AccountMatchesCategory(JObject account, string category)
        {
            var actual = account == null ? "" : (string)account["category"] ?? "";
            if (category == "capital_drawings") return actual == "capital" || actual == "drawings";
            if (category == "revenue") return actual.StartsWith("revenue", StringComparison.OrdinalIgnoreCase);
            if (category == "customer") return actual == "customer" || actual == "customers";
            if (category == "supplier") return actual == "supplier" || actual == "suppliers";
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
                case "supplier": case "suppliers": return "مورد";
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

        private static bool HasJsonValue(JObject obj, string key)
        {
            if (obj == null || String.IsNullOrEmpty(key)) return false;
            var token = obj[key];
            return token != null && token.Type != JTokenType.Null;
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
                catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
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

        private static bool ContainsIgnoreCase(string value, string query)
        {
            return !String.IsNullOrEmpty(value) && !String.IsNullOrEmpty(query) &&
                value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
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
                catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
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

        private async void GlobalSearch_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var isOwner = _session != null && (_session.IsLocal || (_session.IsOwner && !_session.IsSubUser));
                var accountSearchAllowed = isOwner ||
                    HasAnyPermission("view_customers", "manage_customers", "view_accounts", "manage_accounts",
                        "view_suppliers", "manage_suppliers", "view_statements");
                var productSearchAllowed = isOwner || HasAnyPermission("view_products", "manage_products", "stock_adjustment");
                var salesSearchAllowed = isOwner || HasAnyPermission("view_sales", "create_sales", "edit_delete_sales");
                var purchaseSearchAllowed = isOwner || HasAnyPermission("view_purchases", "create_purchases", "edit_delete_purchases");
                if (!accountSearchAllowed && !productSearchAllowed && !salesSearchAllowed && !purchaseSearchAllowed)
                {
                    MessageBox.Show("لا توجد لديك صلاحية لبحث العملاء أو الأصناف أو الفواتير.", "البحث الشامل", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                // Read the three collections and store root in one SQLite snapshot so a search
                // opened during sync cannot combine rows from different local revisions.
                var snapshot = await Task.Run(() => _workspace.ReadWorkspaceSnapshot("accounts", "products", "invoices"));
                var accounts = accountSearchAllowed
                    ? snapshot.Collections["accounts"].Where(CanSearchGlobalAccount).ToList()
                    : new List<JObject>();
                var products = productSearchAllowed
                    ? snapshot.Collections["products"].Where(p => p != null && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived")).ToList()
                    : new List<JObject>();
                var invoices = snapshot.Collections["invoices"].Where(invoice =>
                {
                    if (invoice == null || MoneyMath.B(invoice, "isDeleted") || MoneyMath.B(invoice, "isArchived") ||
                        !String.IsNullOrWhiteSpace((string)invoice["annualClosingId"])) return false;
                    var kind = NormalizeInvoiceKind(invoice);
                    return ((kind == "sale" || kind == "sale_return") && salesSearchAllowed) ||
                           (kind == "purchase" && purchaseSearchAllowed);
                }).ToList();

                var index = await Task.Run(() => GlobalSearchWindow.BuildIndex(accounts, products, invoices));
                var window = new GlobalSearchWindow(index) { Owner = this };
                if (window.ShowDialog() == true && window.SelectedHit != null)
                    await OpenGlobalSearchHitAsync(window.SelectedHit);
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر فتح البحث الشامل", ex,
                    "تعذر إكمال البحث الشامل. لم يتم تغيير أي بيانات؛ تحقق من قاعدة البيانات المحلية ثم أعد المحاولة.");
            }
        }

        private bool CanSearchGlobalAccount(JObject account)
        {
            if (account == null || MoneyMath.B(account, "isDeleted") || MoneyMath.B(account, "isArchived")) return false;
            if (account["active"] != null && !MoneyMath.B(account, "active")) return false;
            var category = ((string)account["category"] ?? String.Empty).Trim().ToLowerInvariant();
            var owner = _session != null && (_session.IsLocal || (_session.IsOwner && !_session.IsSubUser));
            if (owner) return true;
            if (category == "customer" || category == "customers")
                return HasAnyPermission("view_accounts", "manage_accounts", "view_customers", "manage_customers");
            if (category == "supplier" || category == "suppliers")
                return HasAnyPermission("view_accounts", "manage_accounts", "view_suppliers", "manage_suppliers");
            if (category == "cashbox" || category == "bank" || category == "wallet") return HasPermission("manage_cashboxes");
            if (category == "capital_drawings" || category == "capital" || category == "drawings") return HasPermission("view_capital_report");
            if (category == "expense" || category == "daily_expense") return HasPermission("manage_expenses") || HasPermission("view_reports");
            if (category.StartsWith("revenue", StringComparison.Ordinal)) return HasPermission("view_sales") || HasPermission("view_reports");
            if (category == "cogs" || category == "liability") return HasPermission("view_reports");
            if (category == "inventory") return HasPermission("view_reports") || HasPermission("manage_products") || HasPermission("view_purchases");
            return HasPermission("view_statements") || HasAnyPermission("view_accounts", "manage_accounts");
        }

        private async Task OpenGlobalSearchHitAsync(GlobalSearchWindow.SearchHit hit)
        {
            if (hit == null || hit.Record == null) return;
            if (hit.Kind == "account")
            {
                var category = (string)hit.Record["category"] ?? String.Empty;
                if (_session != null && _session.IsSubUser && !HasPermission("view_statements"))
                {
                    // Customer/supplier visibility does not itself grant statement details.
                    // Keep the result useful without widening the existing statement permission.
                    Navigate("accounts");
                    var accountsPage = PageHost.Content as AccountsView;
                    if (accountsPage != null) accountsPage.SetSearchText((string)hit.Record["name"] ?? String.Empty);
                }
                else OpenAccountDetail(hit.Record);
                return;
            }

            if (hit.Kind == "product")
            {
                Navigate("products");
                var productPage = PageHost.Content as ProductsView;
                if (productPage != null) productPage.SetSearchText((string)hit.Record["name"] ?? String.Empty);
                return;
            }

            if (hit.Kind == "invoice")
            {
                var invoice = hit.Record;
                var kind = NormalizeInvoiceKind(invoice);
                if (CanEditInvoiceRecord(invoice))
                {
                    try
                    {
                        var editor = new InvoiceEditorWindow(_workspace, kind, invoice, _session == null ? String.Empty : _session.Name,
                            false, null, HasPermission("export_share_pdf"),
                            HasPermission("create_sales") || HasPermission("edit_delete_sales"),
                            HasPermission("create_purchases") || HasPermission("edit_delete_purchases"),
                            HasPermission("manage_returns"), HasPermission("manage_wholesale_sales"),
                            HasPermission("manage_products"), HasPermission("view_product_cost")) { Owner = this };
                        if (editor.ShowDialog() == true)
                        {
                            LoadRows();
                            await TrySyncAsync(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح محرر الفاتورة", ex,
                            "تعذر فتح الفاتورة. لم يتغير أي سجل؛ تحقق من صلاحياتك وحالة الفاتورة.");
                    }
                    return;
                }

                // Read-only/create-only users are taken to the relevant invoice list, not
                // into an editor they are not authorized to use.
                var target = kind == "purchase" ? "purchases" : "sales";
                Navigate(target);
                txtSearch.Text = First(invoice, "number", "id");
                if (_searchDebounceTimer != null) _searchDebounceTimer.Stop();
                LoadRows();
            }
        }

        private void Search_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_collection.Length == 0 || DataPanel.Visibility != Visibility.Visible) return;
            if (_searchDebounceTimer == null)
            {
                _searchDebounceTimer = new DispatcherTimer(DispatcherPriority.Background);
                _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(240);
                _searchDebounceTimer.Tick += (s, args) =>
                {
                    _searchDebounceTimer.Stop();
                    if (_collection.Length > 0 && DataPanel.Visibility == Visibility.Visible) LoadRows();
                };
            }
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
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
            try
            {
            if (!btnNew.IsEnabled) return;
            if (_collection == "invoices")
            {
                if (_section == "returnable")
                {
                    await ProcessReturnForSelectedInvoiceAsync();
                    return;
                }
                var kind = _section == "purchases" ? "purchase" : "sale";
                var canCreateInv = kind == "purchase" ? HasAnyPermission("create_purchases", "edit_delete_purchases") : (_section == "wholesale" ? HasPermission("manage_wholesale_sales") : HasAnyPermission("create_sales", "edit_delete_sales"));
                if (!canCreateInv) { MessageBox.Show("لا تملك صلاحية إنشاء هذا النوع من الفواتير.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
                var editor = new InvoiceEditorWindow(_workspace, kind, null, _session.Name, _section == "wholesale", null, HasPermission("export_share_pdf"), HasPermission("create_sales") || HasPermission("edit_delete_sales"), HasPermission("create_purchases") || HasPermission("edit_delete_purchases"), HasPermission("manage_returns"), HasPermission("manage_wholesale_sales"), HasPermission("manage_products"), HasPermission("view_product_cost")) { Owner = this };
                if (editor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                return;
            }
            if (_collection == "accounts")
            {
                if (!CanCreateAccountInSelectedCategory()) { MessageBox.Show("لا تملك صلاحية إضافة الحسابات في هذا التصنيف.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
                var initialCategory = _accountCategoryFilter == "all" ? null : _accountCategoryFilter == "capital_drawings" ? "capital" : _accountCategoryFilter;
                var accountEditor = new AccountEditorWindow(_workspace, null, initialCategory) { Owner = this };
                if (accountEditor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                return;
            }
            if (_collection == "dailyJournalEntries")
            {
                if (!HasPermission("manage_daily_journal")) { MessageBox.Show("لا تملك صلاحية إضافة قيود اليومية.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
                var journalEditor = new DailyJournalEditorWindow(_workspace, null) { Owner = this };
                if (journalEditor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                return;
            }
            if (_collection == "transactions" && _section == "transactions")
            {
                if (!HasPermission("manage_accounts")) { MessageBox.Show("لا تملك صلاحية إنشاء القيود المحاسبية اليدوية.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
                var manualEditor = new ManualJournalWindow(_workspace, _session, null) { Owner = this };
                if (manualEditor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                return;
            }
            if (_collection == "quotations")
            {
                if (!(HasPermission("create_sales") || HasPermission("edit_delete_sales"))) { MessageBox.Show("لا تملك صلاحية إنشاء عروض الأسعار.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
                var quotationEditor = new QuotationEditorWindow(_workspace, null, _session.Name, HasPermission("export_share_pdf")) { Owner = this };
                if (quotationEditor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                return;
            }
            if (_collection == "products")
            {
                if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية إدارة المنتجات."); return; }
                try
                {
                    var lookup = await Task.Run(() => new
                    {
                        Store = _workspace.ReadStore(),
                        Warehouses = _workspace.ReadCollection("warehouses"),
                        Products = _workspace.ReadCollection("products")
                    });
                    var editor = new ProductEditorWindow(lookup.Store, lookup.Warehouses, lookup.Products, HasPermission("view_product_cost")) { Owner = this };
                    if (editor.ShowDialog() == true)
                    {
                        await _workspace.SaveProductAsync(editor.Product, editor.SelectedWarehouseId, editor.RequestedQuantity,
                            HasPermission("manage_accounts"), HasPermission("stock_adjustment"), editor.PostOpeningStockJournal, _session.Name);
                        LoadRows();
                        await TrySyncAsync(false);
                    }
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ الصنف", ex, "تعذر حفظ الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            }
        
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تنفيذ أمر الإنشاء", ex, "تعذر إكمال العملية بأمان. تحقق من البيانات والاتصال ثم أعد المحاولة.");
            }
        }
        private async Task ProcessReturnForSelectedInvoiceAsync()
        {
            var selected = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
            if (selected == null || _collection != "invoices" || _section != "returnable")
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
                await _workspace.CommitInvoiceReturnAsync(invoice, returnWindow.RequestedQuantities, _session.Name);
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
            var storeForQuote = ReadStore() ?? new JObject();
            var taxNote = MoneyMath.B(storeForQuote, "taxEnabled")
                ? "وتُحتسب ضريبة المتجر المفعّلة تلقائياً على الفاتورة (مع نقل خصم رأس العرض إن وُجد)"
                : "والضريبة على رأس الفاتورة صفر (مع نقل خصم رأس العرض إن وُجد)";
            if (MessageBox.Show("سيتم إنشاء فاتورة مبيعات فعلية بنفس الأصناف والأسعار وخصومات البنود، وترحيل المخزون والقيود، ثم وضع علامة (تم التحويل) على عرض السعر.\nملاحظة: طريقة الدفع الافتراضية نقدي، " + taxNote + ".\nهل تريد المتابعة؟", "تحويل عرض السعر إلى فاتورة", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try
            {
                var invoice = await _workspace.ConvertQuotationToInvoiceAsync((string)quotation["id"], _session.Name);
                LoadRows();
                await TrySyncAsync(false);
                MessageBox.Show("تم تحويل العرض إلى الفاتورة " + (string)invoice["number"] + " بنجاح.", "تم التحويل", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر تحويل عرض السعر", ex, "تعذر تحويل عرض السعر. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void OpenUnifiedTransactionDetails()
        {
            try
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
            var account = await Task.Run(() => _workspace.ReadCollection("accounts").FirstOrDefault(a => String.Equals((string)a["id"], accountId, StringComparison.Ordinal)));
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
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر فتح تفاصيل الحركة", ex, "تعذر إكمال العملية بأمان. تحقق من البيانات والاتصال ثم أعد المحاولة.");
            }
        }

        private void OpenSelectedReturnDetails()
        {
            var row = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
            if (row == null) return;
            JObject tx;
            try { tx = JObject.Parse(row.RawJson ?? "{}"); }
            catch { MessageBox.Show("تعذر قراءة تفاصيل المرتجع المحدد.", "تفاصيل المرتجع", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (!IsReturnTransactionRecord(tx)) return;
            var itemText = (tx["returnItems"] as JArray ?? new JArray()).OfType<JObject>().Select(item =>
            {
                var name = First(item, "name", "productName", "productId");
                var qty = MoneyMath.D(item, "qty");
                return "• " + name + (qty > 0.000001d ? " × " + F(qty) : String.Empty) + " — قيمة: " + F(MoneyMath.D(item, "netAmount"));
            }).ToList();
            if (itemText.Count == 0 && !String.IsNullOrWhiteSpace(row.Details)) itemText.Add(row.Details);
            var journalLines = (tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Select(line =>
                "• " + ((string)line["accountId"] ?? String.Empty) + " | الجانب الأول: " + F(MoneyMath.D(line, "debit")) +
                " | الجانب المقابل: " + F(MoneyMath.D(line, "credit")) + " | " + ((string)line["memo"] ?? String.Empty)).ToList();
            var message = "مرجع المرتجع: " + First(tx, "docRef", "id") + Environment.NewLine +
                "النوع: " + TransactionTypeLabel(tx) + Environment.NewLine +
                "التاريخ: " + First(tx, "date") + " " + First(tx, "time") + Environment.NewLine +
                "الطرف: " + (row.Name ?? String.Empty) + Environment.NewLine +
                "الفاتورة الأصلية: " + (String.IsNullOrWhiteSpace(row.InvoiceReference) ? First(tx, "invoiceId") : row.InvoiceReference) + Environment.NewLine +
                "الحالة: " + row.Status + Environment.NewLine +
                "قيمة المرتجع: " + F(MoneyMath.D(tx, "amount")) + Environment.NewLine +
                "المستخدم: " + First(tx, "user", "createdBy") + Environment.NewLine + Environment.NewLine +
                "الأصناف المرتجعة:" + Environment.NewLine +
                (itemText.Count == 0 ? "لا تتوفر تفاصيل أصناف لهذه الحركة." : String.Join(Environment.NewLine, itemText)) +
                Environment.NewLine + Environment.NewLine + "القيد المحاسبي:" + Environment.NewLine +
                (journalLines.Count == 0 ? "لا تتوفر تفاصيل القيد في هذا السجل." : String.Join(Environment.NewLine, journalLines));
            MessageBox.Show(message, "تفاصيل المرتجع المنفذ", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void OpenSelectedDailyClosingDetails()
        {
            var row = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow;
            if (row == null) return;
            JObject close;
            try { close = JObject.Parse(row.RawJson ?? "{}"); }
            catch { MessageBox.Show("تعذر قراءة محضر الإغلاق."); return; }
            var detailRows = BuildDailyClosingReportRows(close, HasPermission("manage_additional_balance"));
            ShowClosingDetailsWindow("تفاصيل الإغلاق اليومي", "محضر " + row.Reference + " • " + row.Date + " • " + row.Name,
                detailRows, () => ExportDailyClosingPdf(row));
        }

        private List<IList<string>> BuildDailyClosingReportRows(JObject close, bool canViewAdditionalBalance)
        {
            var result = new List<IList<string>>();
            var closingSettings = ReadStore() ?? new JObject();
            Action<string, string, string> add = (section, label, value) => result.Add(new List<string> { section, label, value ?? "—" });
            // Android V1.3.76 stores expectedCashInDrawer as the day's net cash movement,
            // while this Windows cash-count workflow stores the ledger closing balance.
            // Never mix those meanings when opening a migrated closing record.
            var androidCustomerReceipts = HasJsonValue(close, "customerPaymentsIn")
                ? MoneyMath.D(close, "customerPaymentsIn") : MoneyMath.D(close, "customerReceiptsTotal");
            var receipts = !HasJsonValue(close, "totalReceipts")
                ? MoneyMath.D(close, "cashSalesTotal") + androidCustomerReceipts
                : MoneyMath.D(close, "totalReceipts");
            var payments = !HasJsonValue(close, "totalPayments")
                ? MoneyMath.D(close, "cashPurchases") + MoneyMath.D(close, "debts") + MoneyMath.D(close, "cashReturnsTotal") + MoneyMath.D(close, "supplierPaymentsTotal") + MoneyMath.D(close, "dailyExpensesTotal") + MoneyMath.D(close, "operationalExpensesTotal")
                : MoneyMath.D(close, "totalPayments");
            var hasWindowsBookBalance = HasJsonValue(close, "bookBalance") || HasJsonValue(close, "systemCashBalance");
            var bookBalance = HasJsonValue(close, "bookBalance") ? MoneyMath.D(close, "bookBalance") : MoneyMath.D(close, "systemCashBalance");
            var actualBalance = !HasJsonValue(close, "actualCashBalance") ? MoneyMath.D(close, "actualCashCounted") : MoneyMath.D(close, "actualCashBalance");
            var expectedForDiff = hasWindowsBookBalance
                ? bookBalance
                : (HasJsonValue(close, "expectedCashInDrawer") ? MoneyMath.D(close, "expectedCashInDrawer") : 0d);
            var difference = HasJsonValue(close, "difference") ? MoneyMath.D(close, "difference") :
                (HasJsonValue(close, "surplusAmount") || HasJsonValue(close, "deficitAmount")
                    ? MoneyMath.D(close, "surplusAmount") - MoneyMath.D(close, "deficitAmount")
                    : HasJsonValue(close, "differenceAmount") ? (actualBalance >= expectedForDiff ? MoneyMath.D(close, "differenceAmount") : -MoneyMath.D(close, "differenceAmount"))
                    : HasJsonValue(close, "settlementDelta") ? MoneyMath.D(close, "settlementDelta")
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
            else if (HasJsonValue(close, "expectedCashInDrawer")) add("حساب أندرويد اليومي", "صافي النقد المتوقع لليوم (ليس رصيداً ختامياً)", F(MoneyMath.D(close, "expectedCashInDrawer")));
            if (HasJsonValue(close, "actualCashBalance") || HasJsonValue(close, "actualCashCounted")) add("أرصدة الإغلاق", "الجرد الفعلي", F(actualBalance));
            if (HasJsonValue(close, "difference") || HasJsonValue(close, "differenceAmount") || HasJsonValue(close, "surplusAmount") || HasJsonValue(close, "deficitAmount") || hasWindowsBookBalance)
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
                new[] { "creditTelecomTotal", "اتصالات آجلة غير نقدية" }, new[] { "expectedCashInDrawer", "صافي النقد المتوقع لليوم" },
                new[] { "nonCashCreditDebtsToday", "المديونيات الآجلة غير النقدية" }, new[] { "customPositiveTotal", "الحقول المخصصة الإضافية" },
                new[] { "customNegativeTotal", "الحقول المخصصة الخصمية" }, new[] { "totalAdditions", "إجمالي الإضافات" },
                new[] { "totalDeductions", "إجمالي الخصومات" }, new[] { "netAmount", "صافي الإغلاق" },
                new[] { "transferAmount", "مبلغ التحويل" }, new[] { "settlementDelta", "فرق التسوية المرحّل" }
            };
            foreach (var item in androidFields)
            {
                if (!HasJsonValue(close, item[0]) || (item[0] == "extraBalance" && !canViewAdditionalBalance) ||
                    (item[0] == "customerReceiptsTotal" && HasJsonValue(close, "customerPaymentsIn")) ||
                    (!hasWindowsBookBalance && item[0] == "expectedCashInDrawer")) continue;
                var amount = MoneyMath.D(close, item[0]);
                var optionalSetting = item[0] == "generalExpenses" ? "dailyClosingShowEmptyGeneralExpenses" :
                    item[0] == "cashPurchases" ? "dailyClosingShowEmptyCashPurchases" :
                    item[0] == "cashReturnsTotal" ? "dailyClosingShowEmptyCashReturns" :
                    (item[0] == "customerPaymentsIn" || item[0] == "customerReceiptsTotal") ? "dailyClosingShowEmptyCustomerPayments" : String.Empty;
                if (!String.IsNullOrEmpty(optionalSetting) && Math.Abs(amount) <= 0.005d && !MoneyMath.B(closingSettings, optionalSetting)) continue;
                add("تفاصيل العمليات", item[1], F(amount));
            }
            if (MoneyMath.B(closingSettings, "dailyClosingShowBankWalletMovements"))
            {
                if (MoneyMath.D(close, "transferAmount") > 0.005d)
                {
                    add("التسوية والتحويل", "حساب التحويل / الوجهة", First(close, "transferToAccountId", "transferTargetName"));
                    add("التسوية والتحويل", "مبلغ التحويل", F(MoneyMath.D(close, "transferAmount")));
                }
                foreach (var movement in BuildDailyClosingCashMovementRows(close))
                    add("حركات البنوك والمحافظ", movement.Item1, movement.Item2);
                add("التسوية والتحويل", "معرّف قيد التحويل", First(close, "transferTxId"));
            }
            add("التسوية والتحويل", "معرّف قيد التسوية", First(close, "settlementTxId"));
            add("حالة المحضر", "الأرشفة", MoneyMath.B(close, "isArchived") ? "مؤرشف" : "نشط");
            add("حالة المحضر", "السنة المالية", First(close, "closedFiscalYear", "annualClosingId"));
            add("ملاحظات", "ملاحظات الإغلاق", First(close, "notes"));
            return result;
        }

        private List<Tuple<string, string>> BuildDailyClosingCashMovementRows(JObject close, IEnumerable<JObject> accountSnapshot = null, IEnumerable<JObject> transactionSnapshot = null)
        {
            var rows = new List<Tuple<string, string>>();
            var selectedId = (string)close?["cashboxId"] ?? String.Empty;
            if (String.IsNullOrWhiteSpace(selectedId)) return rows;
            var date = ServiceDailyInvoiceEngine.NormalizeDate((string)close["date"]);
            if (date.Length != 10) return rows;
            var sourceAccounts = accountSnapshot == null ? ReadObjects("accounts") : accountSnapshot;
            var accounts = (sourceAccounts ?? Enumerable.Empty<JObject>()).Where(a => a != null && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") &&
                (a["active"] == null || MoneyMath.B(a, "active"))).ToList();
            var accountsById = accounts.Where(a => !String.IsNullOrWhiteSpace((string)a["id"]))
                .GroupBy(a => (string)a["id"], StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            JObject selected;
            if (!accountsById.TryGetValue(selectedId, out selected)) return rows;
            var selectedCategory = (string)selected["category"] ?? String.Empty;
            if (selectedCategory != "cashbox" && selectedCategory != "bank" && selectedCategory != "wallet") return rows;
            var sourceTransactions = transactionSnapshot == null ? ReadObjects("transactions") : transactionSnapshot;
            var movements = (sourceTransactions ?? Enumerable.Empty<JObject>()).Where(tx => tx != null && !MoneyMath.B(tx, "isDeleted") && !MoneyMath.B(tx, "isArchived") &&
                String.IsNullOrWhiteSpace((string)tx["annualClosingId"]) && String.IsNullOrWhiteSpace((string)tx["dailyClosingId"]) &&
                !String.Equals((string)tx["type"], "daily_closing_settlement", StringComparison.OrdinalIgnoreCase) &&
                !String.Equals((string)tx["type"], "daily_closing_transfer", StringComparison.OrdinalIgnoreCase) &&
                ServiceDailyInvoiceEngine.NormalizeDate((string)tx["date"]) == date)
                .Select(tx => new { Tx = tx, Id = (string)tx["id"] ?? String.Empty, Time = (string)tx["time"] ?? String.Empty })
                .OrderBy(x => x.Time, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal).ToList();
            foreach (var entry in movements)
            {
                var lines = (entry.Tx["lines"] as JArray ?? new JArray()).OfType<JObject>().Where(line =>
                {
                    var amount = Math.Abs(MoneyMath.D(line, "debit") - MoneyMath.D(line, "credit"));
                    JObject account;
                    return amount > 0.005d && accountsById.TryGetValue((string)line["accountId"] ?? String.Empty, out account);
                }).ToList();
                var selectedLines = lines.Where(line => String.Equals((string)line["accountId"], selectedId, StringComparison.Ordinal)).ToList();
                if (selectedLines.Count == 0) continue;
                var selectedImpact = selectedLines.Sum(line => String.Equals((string)selected["nature"], "credit", StringComparison.OrdinalIgnoreCase)
                    ? MoneyMath.D(line, "credit") - MoneyMath.D(line, "debit")
                    : MoneyMath.D(line, "debit") - MoneyMath.D(line, "credit"));
                if (Double.IsNaN(selectedImpact) || Double.IsInfinity(selectedImpact) || Math.Abs(selectedImpact) <= 0.005d) continue;
                var counterpartLines = lines.Where(line => !String.Equals((string)line["accountId"], selectedId, StringComparison.Ordinal)).ToList();
                var counterpartNames = counterpartLines.Select(line =>
                {
                    JObject account;
                    return accountsById.TryGetValue((string)line["accountId"] ?? String.Empty, out account) ? (string)account["name"] : null;
                }).Where(name => !String.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal).ToList();
                var fallback = counterpartNames.Count == 0 ? "حساب مقابل" : String.Join("، ", counterpartNames);
                string fromName;
                string toName;
                if (selectedImpact > 0d)
                {
                    var from = counterpartLines.Where(line => MoneyMath.D(line, "credit") > MoneyMath.D(line, "debit") + 0.005d)
                        .Select(line => { JObject account; return accountsById.TryGetValue((string)line["accountId"] ?? String.Empty, out account) ? (string)account["name"] : null; })
                        .Where(name => !String.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal).ToList();
                    fromName = from.Count == 0 ? fallback : String.Join("، ", from);
                    toName = (string)selected["name"] ?? selectedId;
                }
                else
                {
                    fromName = (string)selected["name"] ?? selectedId;
                    var to = counterpartLines.Where(line => MoneyMath.D(line, "debit") > MoneyMath.D(line, "credit") + 0.005d)
                        .Select(line => { JObject account; return accountsById.TryGetValue((string)line["accountId"] ?? String.Empty, out account) ? (string)account["name"] : null; })
                        .Where(name => !String.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal).ToList();
                    toName = to.Count == 0 ? fallback : String.Join("، ", to);
                }
                var description = (string)entry.Tx["description"];
                if (String.IsNullOrWhiteSpace(description)) description = (string)entry.Tx["typeLabel"] ?? (string)entry.Tx["type"] ?? "حركة حساب";
                var label = "من " + fromName + " إلى " + toName + (String.IsNullOrWhiteSpace(entry.Time) ? String.Empty : " • " + entry.Time) +
                    (String.IsNullOrWhiteSpace(entry.Id) ? String.Empty : " • " + entry.Id);
                rows.Add(Tuple.Create(label, (selectedImpact > 0d ? "+" : "-" ) + F(Math.Abs(selectedImpact)) + " • " + description));
            }
            return rows;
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
            var rows = BuildDailyClosingReportRows(close, HasPermission("manage_additional_balance"));
            var title = "محضر الإغلاق اليومي";
            var subtitle = "التاريخ: " + row.Date + " • الصندوق: " + row.Name + " • المرجع: " + row.Reference;
            var summary = ((HasJsonValue(close, "bookBalance") || HasJsonValue(close, "systemCashBalance")) ? "الرصيد الدفتري الختامي: " : "صافي النقد المتوقع لليوم: ") + row.Total + " • الجرد الفعلي: " + row.ActualBalance + " • فرق الجرد / التسوية: " + row.Difference;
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
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI"), Background = BrushFromColor(Color.FromRgb(244, 247, 251)) };
            var root = new DockPanel { Margin = new Thickness(16), LastChildFill = true };
            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            header.Children.Add(new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeights.Bold, Foreground = BrushFromColor(Color.FromRgb(15, 23, 42)) });
            header.Children.Add(new TextBlock { Text = subtitle ?? String.Empty, FontSize = 12, Foreground = BrushFromColor(Color.FromRgb(71, 85, 105)), Margin = new Thickness(0, 4, 0, 0) });
            DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
            var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) };
            var export = new Button { Content = "تصدير PDF", Padding = new Thickness(18, 10, 18, 10), Background = BrushFromColor(Color.FromRgb(30, 64, 175)), Foreground = Brushes.White, Margin = new Thickness(3), IsEnabled = _session.Can("export_share_pdf"), ToolTip = "يتطلب صلاحية export_share_pdf" };
            export.Click += (sender, args) => exportPdf();
            var close = new Button { Content = "إغلاق", Padding = new Thickness(18, 10, 18, 10), Margin = new Thickness(3), IsCancel = true };
            close.Click += (sender, args) => window.Close();
            footer.Children.Add(export); footer.Children.Add(close);
            DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
            var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserSortColumns = true,
                HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.All,
                RowHeight = 38, AlternatingRowBackground = BrushFromColor(Color.FromRgb(248, 250, 252)),
                Background = Brushes.White, BorderBrush = BrushFromColor(Color.FromRgb(203, 213, 225)),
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
                try { await _workspace.SaveServiceOrderAsync(editor.Order, _session.Name); LoadRows(); await TrySyncAsync(false); }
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
            if (_section == "returns") { OpenSelectedReturnDetails(); return; }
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

        private async void OpenReportRow(ReportsView view)
        {
            try
            {
            if (view == null) return;
            var row = view.RecordsGrid.SelectedItem as CloudRow;
            if (row == null || row.Id == "report-total" || row.Type == "summary") return;
            var key = view.SelectedReportKey;
            if (key == "customers" || key == "suppliers" || key == "debt_aging" ||
                key == "cashboxes_banks_rep" || key == "cashflow_rep")
            {
                var account = await Task.Run(() => _workspace.ReadCollection("accounts").FirstOrDefault(x => String.Equals((string)x["id"], row.Id, StringComparison.Ordinal)));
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
                var movementData = await Task.Run(() => new
                {
                    Product = _workspace.ReadCollection("products").FirstOrDefault(x => String.Equals((string)x["id"], row.Id, StringComparison.Ordinal)),
                    Movements = _workspace.ReadCollection("stockMovements"), Warehouses = _workspace.ReadCollection("warehouses"), Store = ReadStore()
                });
                var product = movementData.Product;
                if (product == null) { MessageBox.Show("الصنف غير موجود أو تم حذفه."); return; }
                try
                {
                    var movementWindow = new ProductMovementWindow(product, movementData.Movements, movementData.Warehouses, movementData.Store, _session.Name, HasPermission("export_share_pdf")) { Owner = this };
                    movementWindow.ShowDialog();
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح حركة الصنف", ex, "تعذر فتح حركة الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (key == "daily_journal_rep" || key == "daily_summary_rep")
            {
                JObject transaction = null;
                try { if (!String.IsNullOrWhiteSpace(row.RawJson)) transaction = JObject.Parse(row.RawJson); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                var invoiceId = transaction == null ? row.InvoiceReference : (string)transaction["invoiceId"];
                if (String.IsNullOrWhiteSpace(invoiceId) && transaction != null && !String.IsNullOrWhiteSpace((string)transaction["txId"]))
                {
                    var linkedTxId = (string)transaction["txId"];
                    var linkedTx = await Task.Run(() => _workspace.ReadCollection("transactions").FirstOrDefault(x => String.Equals((string)x["id"], linkedTxId, StringComparison.Ordinal)));
                    invoiceId = linkedTx == null ? null : (string)linkedTx["invoiceId"];
                }
                if (!String.IsNullOrWhiteSpace(invoiceId)) OpenInvoicePreviewFromLedger(invoiceId, this);
                else MessageBox.Show("القيد: " + row.Reference + Environment.NewLine + "التاريخ: " + row.Date + Environment.NewLine + "البيان: " + row.Name + Environment.NewLine + "المبلغ: " + row.Total,
                    "تفاصيل القيد", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر فتح سجل التقرير", ex, "تعذر إكمال العملية بأمان. تحقق من البيانات والاتصال ثم أعد المحاولة.");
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
                    var party = await Task.Run(() => _workspace.ReadCollection("accounts").FirstOrDefault(a => String.Equals((string)a["id"], partyId, StringComparison.Ordinal) && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")));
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
            if (_collection == "invoices" && _section == "returnable")
            {
                await ProcessReturnForSelectedInvoiceAsync();
                return;
            }
            if (_collection == "invoices")
            {
                JObject selectedInvoiceForEdit;
                try { selectedInvoiceForEdit = JObject.Parse(selected.RawJson ?? "{}"); }
                catch { MessageBox.Show("تعذر قراءة الفاتورة المحددة."); return; }
                var kind = NormalizeInvoiceKind(selectedInvoiceForEdit);
                if (!CanEditInvoiceRecord(selectedInvoiceForEdit)) { MessageBox.Show("لا تملك صلاحية تعديل هذه الفاتورة، أو أن نوعها غير قابل للتعديل من هذه الشاشة."); return; }
                try
                {
                    var editor = new InvoiceEditorWindow(_workspace, kind, selectedInvoiceForEdit, _session.Name, false, null, HasPermission("export_share_pdf"), HasPermission("create_sales") || HasPermission("edit_delete_sales"), HasPermission("create_purchases") || HasPermission("edit_delete_purchases"), HasPermission("manage_returns"), HasPermission("manage_wholesale_sales"), HasPermission("manage_products"), HasPermission("view_product_cost")) { Owner = this };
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
                    if (editor.ShowDialog() == true) { await _workspace.SaveServiceOrderAsync(editor.Order, _session.Name); LoadRows(); await TrySyncAsync(false); }
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر تعديل طلب الخدمة", ex, "تعذر تعديل طلب الخدمة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (_collection == "printingCopyRecordsV31" && HasPermission("manage_service_orders"))
            {
                try
                {
                    var editor = new PrintingRecordEditorWindow(JObject.Parse(selected.RawJson)) { Owner = this };
                    if (editor.ShowDialog() == true) { await _workspace.SavePrintingCopyRecordAsync(editor.Record, _session.Name); LoadRows(); await TrySyncAsync(false); }
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر تعديل عملية الطباعة", ex, "تعذر تعديل عملية الطباعة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (_collection == "dailyJournalEntries" && HasPermission("manage_daily_journal"))
            {
                try
                {
                    var journalEditor = new DailyJournalEditorWindow(_workspace, JObject.Parse(selected.RawJson)) { Owner = this };
                    if (journalEditor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
                }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح قيد اليومية", ex, "تعذر فتح قيد اليومية. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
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
                JObject selectedQuote;
                try { selectedQuote = JObject.Parse(selected.RawJson ?? "{}"); }
                catch (Exception ex) { ErrorReporter.ReportOperational("فتح عرض السعر", ex, "بيانات عرض السعر تالفة أو غير مكتملة."); return; }
                if (String.Equals(selectedQuote["status"]?.ToString(), "converted", StringComparison.OrdinalIgnoreCase))
                { MessageBox.Show("عرض السعر محوّل بالفعل إلى فاتورة ولا يمكن تعديل بنوده بعد التحويل.", "عرض سعر محوّل", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                var quoteEditor = new QuotationEditorWindow(_workspace, selectedQuote, _session.Name, HasPermission("export_share_pdf")) { Owner = this };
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
                        await OpenCompositeProductEditorAsync(original);
                        return;
                    }
                    var lookup = await Task.Run(() => new
                    {
                        Store = ReadStore(),
                        Warehouses = _workspace.ReadCollection("warehouses"),
                        Products = _workspace.ReadCollection("products")
                    });
                    var editor = new ProductEditorWindow(lookup.Store, lookup.Warehouses, lookup.Products, original, HasPermission("view_product_cost")) { Owner = this };
                    if (editor.ShowDialog() == true)
                    {
                        await _workspace.SaveProductAsync(editor.Product, editor.SelectedWarehouseId, editor.RequestedQuantity,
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
            if (_section == "returnable") return HasPermission("manage_returns") && (kind == "sale" || kind == "purchase") && !String.Equals((string)invoice["status"], "returned", StringComparison.OrdinalIgnoreCase);
            if (MoneyMath.B(invoice, "isProgrammingAndPrintingDailyInvoiceV31") || InvoiceHasReturns(invoice)) return false;
            if (kind == "purchase") return HasPermission("edit_delete_purchases");
            if (kind == "sale_return") return HasPermission("manage_returns");
            if (kind == "sale" && MoneyMath.B(invoice, "isWholesaleSaleV31")) return HasAnyPermission("edit_delete_sales", "manage_wholesale_sales");
            if (kind == "sale") return HasPermission("edit_delete_sales");
            return false;
        }

        private bool CanDeleteInvoiceRecord(JObject invoice)
        {
            if (invoice == null || MoneyMath.B(invoice, "isDeleted") || MoneyMath.B(invoice, "isArchived") || _section == "returnable" ||
                MoneyMath.B(invoice, "isProgrammingAndPrintingDailyInvoiceV31") || InvoiceHasReturns(invoice)) return false;
            var kind = NormalizeInvoiceKind(invoice);
            if (kind == "purchase") return HasPermission("edit_delete_purchases");
            if (kind == "sale_return") return HasPermission("manage_returns");
            if (kind == "sale" && MoneyMath.B(invoice, "isWholesaleSaleV31")) return HasAnyPermission("edit_delete_sales", "manage_wholesale_sales");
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

        private async void OpenWarehouseTransfer()
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية التحويل المخزني."); return; }
            try
            {
                var data = await Task.Run(() => new { Products = _workspace.ReadCollection("products"), Warehouses = _workspace.ReadCollection("warehouses") });
                var transfer = new WarehouseTransferWindow(_workspace, _session.Name, data.Products, data.Warehouses) { Owner = this };
                if (transfer.ShowDialog() == true) { LoadRows(); SafeFireAndForget(TrySyncAsync(false), "مزامنة التحويل المخزني"); }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("التحويل المخزني", ex, "تعذّرت العملية: التحويل المخزني. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async Task OpenCompositeProductEditorAsync(JObject existing)
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية إدارة المنتجات."); return; }
            try
            {
                var data = await Task.Run(() => new { Products = _workspace.ReadCollection("products"), Store = ReadStore() });
                var editor = new CompositeProductEditorWindow(_workspace, data.Products, data.Store, existing, HasPermission("view_product_cost")) { Owner = this };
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
                var matches = await Task.Run(() => _workspace.ReadCollection("products")
                    .Where(p => !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived"))
                    .Where(p => String.Equals(((string)p["barcode"] ?? String.Empty).Trim(), clean, StringComparison.OrdinalIgnoreCase) ||
                                String.Equals(((string)p["code"] ?? String.Empty).Trim(), clean, StringComparison.OrdinalIgnoreCase)).ToList());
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
                var lookup = await Task.Run(() => new { Store = ReadStore(), Warehouses = _workspace.ReadCollection("warehouses"), Products = _workspace.ReadCollection("products") });
                var editor = new ProductEditorWindow(lookup.Store, String.Empty, 0d, lookup.Warehouses, lookup.Products, clean, HasPermission("view_product_cost")) { Owner = this };
                if (editor.ShowDialog() == true)
                {
                    await _workspace.SaveProductAsync(editor.Product, editor.SelectedWarehouseId, editor.RequestedQuantity, HasPermission("manage_accounts"), HasPermission("stock_adjustment"), editor.PostOpeningStockJournal, _session.Name);
                    LoadRows();
                    if (view != null) view.SetSearchText(clean);
                    await TrySyncAsync(false);
                }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("قارئ الباركود", ex, "تعذّرت العملية: قارئ الباركود. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async Task ArchiveSelectedProductAsync()
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية أرشفة المنتجات."); return; }
            var productsPage = PageHost.Content as ProductsView;
            var row = productsPage != null ? productsPage.SelectedProduct : (dataGrid == null ? null : dataGrid.SelectedItem as CloudRow);
            if (row == null) { MessageBox.Show("حدد صنفاً أولاً."); return; }
            if (MessageBox.Show("سيتم إخفاء الصنف من القائمة النشطة مع الاحتفاظ بالفواتير والحركات والمخزون وسجل الصنف. يمكنك استعادته لاحقاً. هل تريد الأرشفة؟", "أرشفة صنف", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try
            {
                await _workspace.ArchiveProductAsync(row.Id);
                LoadRows();
                MessageBox.Show("تمت أرشفة الصنف بنجاح. بقيت بياناته التاريخية ومخزونه محفوظة.", "تمت الأرشفة", MessageBoxButton.OK, MessageBoxImage.Information);
                SafeFireAndForget(TrySyncAsync(false), "مزامنة أرشفة الصنف");
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر أرشفة الصنف", ex, "تعذر أرشفة الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async Task DeleteSelectedProductAsync()
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية حذف المنتجات."); return; }
            var productsPage = PageHost.Content as ProductsView;
            var row = productsPage != null ? productsPage.SelectedProduct : (dataGrid == null ? null : dataGrid.SelectedItem as CloudRow);
            if (row == null) { MessageBox.Show("حدد صنفاً أولاً."); return; }
            if (MessageBox.Show("سيُحذف الصنف منطقياً فقط إذا كان رصيده صفراً ولا يرتبط بفواتير أو حركات أو صنف مركب. أما الصنف المستخدم فيجب أرشفته. هل تريد محاولة الحذف؟", "حذف صنف", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try
            {
                await _workspace.DeleteUnusedProductAsync(row.Id);
                LoadRows();
                MessageBox.Show("تم حذف الصنف منطقياً بنجاح، وسيُرفع الحذف إلى بقية الأجهزة.", "تم الحذف", MessageBoxButton.OK, MessageBoxImage.Information);
                SafeFireAndForget(TrySyncAsync(false), "مزامنة حذف الصنف");
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف الصنف", ex, "تعذر حذف الصنف. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async Task RestoreSelectedProductAsync()
        {
            if (!HasPermission("manage_products")) { MessageBox.Show("لا تملك صلاحية استعادة المنتجات."); return; }
            var productsPage = PageHost.Content as ProductsView;
            var row = productsPage != null ? productsPage.SelectedProduct : (dataGrid == null ? null : dataGrid.SelectedItem as CloudRow);
            if (row == null) { MessageBox.Show("حدد صنفاً مؤرشفاً أولاً."); return; }
            try
            {
                await _workspace.RestoreProductAsync(row.Id);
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
                (_collection == "accounts" && node != null && CanManageAccountRecord((string)node["category"]));
            btnEdit.IsEnabled = (hasNode && (invoiceEdit || otherEdit) && !(_collection == "quotations" && String.Equals((string)node["status"], "converted", StringComparison.OrdinalIgnoreCase)))
                || linkedTxInvoiceId.Length > 0;
            btnConvertQuotation.IsEnabled = _collection == "quotations" && hasNode && HasPermission("create_sales") && !MoneyMath.B(node, "isDeleted") && !String.Equals((string)node["status"], "converted", StringComparison.OrdinalIgnoreCase);
            btnVoucher.IsEnabled = _collection == "accounts" && hasNode && CanAddAccountTransaction((string)node["category"], (string)node["nature"]);
            var journalPaid = node != null && (MoneyMath.B(node, "isPaid") || String.Equals(node["status"]?.ToString(), "paid", StringComparison.OrdinalIgnoreCase));
            btnSettleJournal.IsEnabled = _collection == "dailyJournalEntries" && hasNode && HasPermission("manage_daily_journal") && !journalPaid;
            btnArchiveJournal.IsEnabled = _collection == "dailyJournalEntries" && hasNode && HasPermission("manage_daily_journal") && !MoneyMath.B(node, "isArchived");
            var selectedDeviceId = node == null ? "" : (node["deviceId"]?.ToString() ?? node["id"]?.ToString() ?? selected.Id);
            var canKickSelectedDevice = _session != null && _sessions != null && (_collection == "devices" || _collection == "user_devices") && hasNode && !_session.IsLocal &&
                ((_session.IsOwner && !_session.IsSubUser && !String.Equals(selectedDeviceId, _sessions.CurrentDeviceId, StringComparison.Ordinal)) ||
                 (_session.IsSubUser && String.Equals(selectedDeviceId, _sessions.CurrentDeviceId, StringComparison.Ordinal)));
            btnKickDevice.IsEnabled = canKickSelectedDevice;
            btnEditClosing.IsEnabled = _collection == "dailyClosings" && hasNode && HasPermission("manage_daily_closing") && !MoneyMath.B(node, "isArchived");
            btnArchiveClosing.IsEnabled = _collection == "dailyClosings" && hasNode && HasPermission("manage_daily_closing") && !MoneyMath.B(node, "isArchived");
            btnDeleteClosing.IsEnabled = _collection == "dailyClosings" && hasNode && (_session != null && (_session.IsLocal || (_session.IsOwner && !_session.IsSubUser) || HasPermission("delete_daily_closing")));
            btnDelete.IsEnabled = hasNode &&
                ((_collection == "products" && _section == "products" && HasPermission("manage_products") && !_productsArchivedMode) ||
                 (_collection == "dailyJournalEntries" && HasPermission("manage_daily_journal")) ||
                 (_collection == "transactions" && _section == "transactions" && CanEditTransaction(node)) ||
                 (_collection == "invoices" && CanDeleteInvoiceRecord(node)) ||
                 (_collection == "quotations" && (HasPermission("create_sales") || HasPermission("edit_delete_sales")) && !String.Equals((string)node["status"], "converted", StringComparison.OrdinalIgnoreCase)) ||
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
            try
            {
                var editor = new StockAdjustmentWindow(_workspace, HasPermission("manage_accounts") || HasPermission("manage_cashboxes"), _session.Name, null, null, HasPermission("view_product_cost")) { Owner = this };
                if (editor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح التسوية المخزنية", ex, "تعذر فتح التسوية المخزنية. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        private async void OpenStockAdjustmentEdit(CloudRow selected)
        {
            if (!HasPermission("stock_adjustment")) { MessageBox.Show("لا تملك صلاحية الجرد والتسوية المخزنية."); return; }
            if (selected == null) { MessageBox.Show("حدد سطراً من التسوية المراد تعديلها أولاً."); return; }
            try
            {
                var editor = new StockAdjustmentEditWindow(_workspace, selected.Id, HasPermission("manage_accounts") || HasPermission("manage_cashboxes"), _session.Name) { Owner = this };
                if (editor.ShowDialog() == true) { LoadRows(); await TrySyncAsync(false); }
            }
            catch (InvalidOperationException ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تعديل هذا السطر", ex, "لا يمكن تعديل هذا السطر. حدد سطراً من التسوية الأصلية (وليس سطر «تصحيح تسوية»)."); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر فتح تعديل التسوية", ex, "تعذر فتح تعديل التسوية. لم يتغيّر أي شيء في بياناتك."); }
        }
        private async void DailyClosing_Click(object sender, RoutedEventArgs e)
        {
            if (!HasPermission("manage_daily_closing")) { MessageBox.Show("لا تملك صلاحية إغلاق اليومية.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            try
            {
                var date = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var snapshot = await Task.Run(() => new
                {
                    Preview = _workspace.PreviewDailyCashClosing(date),
                    Store = _workspace.ReadStore(),
                    Accounts = _workspace.ReadCollection("accounts"),
                    Transactions = _workspace.ReadCollection("transactions")
                });
                var preview = snapshot.Preview;
                if (MoneyMath.B(preview, "alreadyClosed"))
                {
                    var saved = _workspace.FindActiveDailyClosing(date, (string)preview["cashboxId"]);
                    if (saved != null && MessageBox.Show("تم إغلاق هذا اليوم. هل تريد تعديل المحضر المحفوظ؟", "الإغلاق اليومي", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                        await EditDailyClosingAsync((string)saved["id"]);
                    return;
                }
                var cashMovements = MoneyMath.B(snapshot.Store, "dailyClosingShowBankWalletMovements")
                    ? BuildDailyClosingCashMovementRows(preview, snapshot.Accounts, snapshot.Transactions)
                    : new List<Tuple<string, string>>();
                var dialog = new DailyCashClosingWindow(preview, snapshot.Store, snapshot.Accounts,
                    HasPermission("manage_additional_balance"), cashMovements) { Owner = this };
                if (dialog.ShowDialog() != true) return;
                if (MessageBox.Show("سيُحفظ محضر الإغلاق بصافي الإغلاق المعتمد، وسيُرحّل فقط الجزء الذي لم يُسجّل سابقاً على الحساب النقدي، مع تنفيذ التحويل المحدد إن وجد. الجرد الفعلي سيُحفظ للمراجعة دون إنشاء قيد مكرر. هل تعتمد الإغلاق؟", "تأكيد إغلاق اليومية", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                var record = await _workspace.CloseDailyCashboxAsync(date, dialog.ActualBalance, dialog.Notes, _session.Name, dialog.ClosingInput, HasPermission("manage_additional_balance"));
                LoadRows();
                await TrySyncAsync(false);
                MessageBox.Show("تم حفظ محضر إغلاق " + date + " بنجاح. صافي الإغلاق: " + MoneyMath.D(record, "netAmount").ToString("N2", CultureInfo.InvariantCulture) + " • قيد التسوية: " + MoneyMath.D(record, "settlementDelta").ToString("N2", CultureInfo.InvariantCulture), "تم إغلاق اليومية", MessageBoxButton.OK, MessageBoxImage.Information);
                Navigate("dashboard");
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر إغلاق اليومية", ex, "تعذر إغلاق اليومية. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void SettleJournal_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "dailyJournalEntries") return;
            if (!HasPermission("manage_daily_journal")) { MessageBox.Show("لا تملك صلاحية تسديد قيود اليومية."); return; }
            if (MessageBox.Show("سيتم وضع القيد كمُسدد دون إنشاء سند قبض أو تغيير الصندوق أو الأرصدة. هل تريد المتابعة؟", "تسديد تذكير اليومية", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try { await _workspace.SettleDailyJournalEntryAsync(row.Id); LoadRows(); await TrySyncAsync(false); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر التسديد", ex, "تعذر التسديد. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        private async void ArchiveJournal_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "dailyJournalEntries") return;
            if (!HasPermission("manage_daily_journal")) return;
            if (MessageBox.Show("سيُنقل القيد إلى الأرشيف دون حذف سجل التدقيق. هل تريد المتابعة؟", "أرشفة قيد اليومية", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try { await _workspace.ArchiveDailyJournalEntryAsync(row.Id); LoadRows(); await TrySyncAsync(false); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذرت الأرشفة", ex, "تعذرت الأرشفة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void EditClosing_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "dailyClosings") return;
            await EditDailyClosingAsync(row.Id);
        }

        private async Task EditDailyClosingAsync(string closingId)
        {
            if (!HasPermission("manage_daily_closing")) { MessageBox.Show("لا تملك صلاحية تعديل الإغلاق اليومي.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            try
            {
                JObject existing;
                var preview = _workspace.PreviewDailyClosingEdit(closingId, out existing);
                var store = _workspace.ReadStore();
                var accounts = _workspace.ReadCollection("accounts");
                var cashMovements = MoneyMath.B(store, "dailyClosingShowBankWalletMovements")
                    ? BuildDailyClosingCashMovementRows(preview, accounts, _workspace.ReadCollection("transactions"))
                    : new List<Tuple<string, string>>();
                var dialog = new DailyCashClosingWindow(preview, store, accounts,
                    HasPermission("manage_additional_balance"), cashMovements, existing) { Owner = this };
                if (dialog.ShowDialog() != true) return;
                var record = await _workspace.UpdateDailyCashboxAsync(closingId, dialog.ActualBalance, dialog.Notes, _session.Name, dialog.ClosingInput, HasPermission("manage_additional_balance"));
                LoadRows();
                await TrySyncAsync(false);
                MessageBox.Show("تم تعديل محضر الإغلاق. صافي الإغلاق: " + MoneyMath.D(record, "netAmount").ToString("N2", CultureInfo.InvariantCulture), "الإغلاق اليومي", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تعديل الإغلاق", ex, Rashidi.Accountant.Windows.Services.ErrorReporter.SafeMessage(ex, "تعذر تعديل الإغلاق. لم يتغيّر أي شيء في بياناتك.")); }
        }

        private async void ArchiveClosing_Click(object sender, RoutedEventArgs e)
        {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "dailyClosings") return;
            if (!HasPermission("manage_daily_closing")) return;
            if (!RequireSensitiveActionPin("أرشفة محضر الإغلاق")) return;
            if (MessageBox.Show("سيُنقل الإقفال إلى الأرشيف مع أرشفة قيود التسوية والتحويل المرتبطة به. هل تريد المتابعة؟", "أرشفة الإقفال اليومي", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try { await _workspace.ArchiveDailyClosingAsync(row.Id); LoadRows(); await TrySyncAsync(false); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذرت أرشفة الإقفال", ex, "تعذرت أرشفة الإقفال. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        private async void DeleteClosing_Click(object sender, RoutedEventArgs e)
        {
            try
            {
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || _collection != "dailyClosings") return;
            if (_session == null || !(_session.IsLocal || (_session.IsOwner && !_session.IsSubUser) || HasPermission("delete_daily_closing")))
            { MessageBox.Show("لا تملك صلاحية حذف الإقفال اليومي.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (!RequireSensitiveActionPin("الحذف النهائي لمحضر الإغلاق")) return;
            var close = JObject.Parse(row.RawJson); var allowOld = MoneyMath.B(ReadStore(), "allowDeleteDailyClosingAfter24Hours");
            var trustedNowMs = FirebaseRestClient.TrustedServerNowMs();
            if (!DailyClosingDeletionPolicy.CanHardDelete((string)close["date"], (string)close["time"], allowOld, trustedNowMs))
            { MessageBox.Show("انتهت مهلة 24 ساعة. لا يسمح المصدر بحذف الإقفال نهائياً إلا بتفعيل خيار السماح بحذف الإغلاقات القديمة من إعدادات المحل.", "حماية الإقفال اليومي", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (MessageBox.Show("سيتم حذف الإقفال وحذف قيدي التسوية والتحويل المرتبطين به، وتسجيل deleted_items وdeletedClosingIdsV37. هذا الإجراء لا يمكن التراجع عنه. هل تريد المتابعة؟", "حذف نهائي للإقفال", MessageBoxButton.YesNo, MessageBoxImage.Stop) != MessageBoxResult.Yes) return;
            try { await _workspace.DeleteDailyClosingAsync(row.Id, trustedNowMs); LoadRows(); await TrySyncAsync(false); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف الإقفال", ex, "تعذر حذف الإقفال. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر حذف الإغلاق اليومي", ex, "تعذر إكمال العملية بأمان. تحقق من البيانات والاتصال ثم أعد المحاولة.");
            }
        }

        private async void KickDevice_Click(object sender, RoutedEventArgs e)
        {
            if (_session == null || _session.IsLocal || _sessions == null) { MessageBox.Show("إدارة الأجهزة السحابية غير متاحة في الوضع المحلي."); return; }
            var row = dataGrid.SelectedItem as CloudRow; if (row == null || (_collection != "devices" && _collection != "user_devices")) return;
            JObject node;
            try { node = JObject.Parse(row.RawJson ?? "{}"); }
            catch { MessageBox.Show("تعذر قراءة بيانات الجهاز المحدد."); return; }
            var deviceId = node["deviceId"]?.ToString() ?? node["id"]?.ToString() ?? row.Id;
            var isOwner = _session.IsOwner && !_session.IsSubUser;
            var isSelfSubUser = _session.IsSubUser && String.Equals(deviceId, _sessions.CurrentDeviceId, StringComparison.Ordinal);
            if (!isOwner && !isSelfSubUser) { MessageBox.Show("يمكن للمالك طرد الأجهزة الأخرى، ويمكن للمستخدم الفرعي إلغاء تسجيل جهازه الحالي فقط.", "صلاحيات الأجهزة", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (isOwner && String.Equals(deviceId, _sessions.CurrentDeviceId, StringComparison.Ordinal)) { MessageBox.Show("لا يمكنك طرد هذا الكمبيوتر من جلسته الحالية عبر هذه الشاشة."); return; }
            if (!RequireSensitiveActionPin(isSelfSubUser ? "إلغاء تسجيل الجهاز" : "طرد جهاز عن بُعد")) return;
            var prompt = isSelfSubUser
                ? "سيتم إلغاء تسجيل هذا الكمبيوتر من الغرفة وإنهاء جلسة حسابك على هذا الجهاز. ستحتاج إلى تسجيل الدخول مجدداً لإضافته مرة أخرى. هل تريد المتابعة؟"
                : "سيتم تسجيل الجهاز في قائمة الأجهزة المطرودة ثم إزالته من الأجهزة المتصلة. هل تريد المتابعة؟";
            if (MessageBox.Show(prompt, isSelfSubUser ? "إلغاء تسجيل جهازي" : "طرد جهاز عن بُعد", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try
            {
                await _sessions.KickDeviceAsync(_session, deviceId);
                if (isSelfSubUser)
                {
                    _timer.Stop(); _securityWatchTimer.Stop(); _notificationsTimer.Stop(); _idleLockTimer.Stop();
                    try { await _sessions.SignOutAsync(_session, true); } catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Self-kick sign-out failed: " + ex.Message); }
                    var login = new AuthWindow(); login.Show(); _closing = true; Close();
                    return;
                }
                LoadRows();
                MessageBox.Show("تم طرد الجهاز. سيُمنع من المزامنة عند فحص الجلسة التالي.", "تم الطرد", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر إلغاء تسجيل الجهاز", ex, "تعذر إلغاء تسجيل الجهاز. لم يتغيّر شيء في بيانات الحساب — تحقق من الاتصال والصلاحية ثم أعد المحاولة."); }
        }

        private async void RecordVoucher_Click(object sender, RoutedEventArgs e)
        {
            var selected = dataGrid.SelectedItem as CloudRow;
            if (selected == null || _collection != "accounts") { MessageBox.Show("حدد حساباً أولاً."); return; }
            JObject target;
            try { target = JObject.Parse(selected.RawJson ?? "{}"); }
            catch { MessageBox.Show("تعذر قراءة بيانات الحساب المحدد."); return; }
            if (!CanAddAccountTransaction((string)target["category"], (string)target["nature"])) { MessageBox.Show("لا تملك صلاحية إضافة السند لهذا التصنيف."); return; }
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
                if (isServiceOrder) await _workspace.DeleteServiceOrderAsync(row.Id, _session.Name);
                else if (_collection == "printingCopyRecordsV31") await _workspace.DeletePrintingCopyRecordAsync(row.Id, _session.Name);
                else return;
                LoadRows(); await TrySyncAsync(false);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف السجل", ex, "تعذر حذف السجل. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private bool RequireSensitiveActionPin(string actionName)
        {
            if (String.Equals(_local.GetMeta("settings.pinRequiredForSensitiveActions"), "0", StringComparison.Ordinal)) return true;
            if (!PinLockWindow.IsPinEnabled(_local))
            {
                MessageBox.Show("تتطلب عملية «" + actionName + "» تفعيل رمز PIN أولاً من صفحة الأمان.", "حماية العمليات الحساسة", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            var gate = new PinLockWindow(_local, false, true) { Owner = this };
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
                await DeleteSelectedProductAsync();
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
                try { await _workspace.DeleteUnusedAccountAsync(row.Id); LoadRows(); await TrySyncAsync(false); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف الحساب", ex, "تعذر حذف الحساب. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (_collection == "dailyJournalEntries")
            {
                if (!HasPermission("manage_daily_journal")) { MessageBox.Show("لا تملك صلاحية حذف قيود اليومية."); return; }
                if (MessageBox.Show("سيُحذف قيد اليومية فقط؛ لا توجد حركة مالية مرتبطة به في نمط الملاحظة اليدوية. هل تريد المتابعة؟", "حذف قيد اليومية", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try { await _workspace.DeleteDailyJournalEntryAsync(row.Id); LoadRows(); await TrySyncAsync(false); }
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
                try { await _workspace.DeleteManualTransactionAsync(row.Id); LoadRows(); await TrySyncAsync(false); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف المعاملة", ex, "تعذر حذف المعاملة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (_collection == "quotations")
            {
                try
                {
                    var qNode = JObject.Parse(row.RawJson ?? "{}");
                    if (String.Equals((string)qNode["status"], "converted", StringComparison.OrdinalIgnoreCase))
                    { MessageBox.Show("لا يمكن حذف عرض سعر تم تحويله إلى فاتورة.", "عرض سعر محوّل", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                }
                catch (Exception ex) { ErrorReporter.ReportOperational("حذف عرض السعر", ex, "تعذر قراءة بيانات عرض السعر."); return; }
                if (MessageBox.Show("سيتم حذف عرض السعر المحدد من السحابة عبر deleted_items. هل تريد المتابعة؟", "حذف عرض سعر", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try { await _workspace.DeleteQuotationAsync(row.Id); LoadRows(); await TrySyncAsync(false); }
                catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف عرض السعر", ex, "تعذر حذف عرض السعر. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
                return;
            }
            if (_collection != "invoices") { MessageBox.Show("الحذف غير متاح لهذا السجل من هذه الشاشة."); return; }
            if (_section == "returnable") { MessageBox.Show("من شاشة الفواتير القابلة للإرجاع لا نحذف الفاتورة الأصلية؛ يمكنك تنفيذ مرتجع جزئي أو كامل مع الحفاظ على السجل التاريخي.", "حماية الفاتورة الأصلية", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            JObject selectedInvoice; try { selectedInvoice = JObject.Parse(row.RawJson); } catch { selectedInvoice = new JObject(); }
            if (MoneyMath.B(selectedInvoice, "isProgrammingAndPrintingDailyInvoiceV31")) { MessageBox.Show("لا يمكن حذف فاتورة خدمات اليوم مباشرة؛ احذف أو ألغِ سجلات الصيانة والطباعة المرتبطة بها ليعاد بناؤها تلقائياً.", "فاتورة خدمات محمية", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            if (MessageBox.Show("سيتم عكس أثر الفاتورة على المخزون وحذف قيدها عبر deleted_items. إذا وجدت حركة لاحقة على الأصناف فسيُرفض الحذف للحفاظ على متوسط التكلفة. هل تريد المتابعة؟", "حذف فاتورة مع عكس الترحيل", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try { await _workspace.DeleteInvoiceAsync(row.Id); LoadRows(); await TrySyncAsync(false); }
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
            if (_session == null || !_session.Can("export_share_pdf"))
            {
                MessageBox.Show("لا تملك صلاحية تصدير هذا القسم إلى PDF.", "الصلاحيات", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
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
            var raw = Path.GetFileName((value ?? "تقرير").Trim());
            var invalid = Path.GetInvalidFileNameChars();
            var safe = new string(raw.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim(' ', '.');
            if (String.IsNullOrWhiteSpace(safe) || safe == "." || safe == "..") return "تقرير";
            if (new[] { "CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","LPT1","LPT2","LPT3","LPT4" }
                .Contains(safe.ToUpperInvariant())) safe = "_" + safe;
            return safe;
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
            var headers = new List<string> { "م", "اسم الحساب", "التصنيف", "الهاتف", "رقم الحساب", "الرصيد (له / عليه)", "الحالة" };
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
            var dlg = new SaveFileDialog { Filter = "Rashidi JSON backup (*.json)|*.json", FileName = "Rashidi-Backup-" + DateTime.Now.ToString("yyyyMMdd-HHmm", System.Globalization.CultureInfo.InvariantCulture) + ".json" };
            if (dlg.ShowDialog() != true) return;
            try { await _sync.ExportBackupAsync(_session, dlg.FileName); MessageBox.Show("تم تصدير نسخة من السجلات المحلية المسموح بها. تحقق من اكتمال المزامنة قبل اعتبارها نسخة سحابية كاملة.", "النسخ الاحتياطي", MessageBoxButton.OK, MessageBoxImage.Information); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("خطأ في العملية", ex, "تعذّر إكمال هذه الخطوة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        private async void Wipe_Click(object sender, RoutedEventArgs e)
        {
            if (_session == null || _session.IsLocal || !_session.IsOwner || _session.IsSubUser) { MessageBox.Show("مسح الغرفة السحابية مقتصر على مالك حساب سحابي."); return; }
            var warning = MessageBox.Show("تحذير نهائي: سيؤدي هذا الإجراء إلى حذف بيانات المحل السحابية ومزامنة الحذف إلى الأجهزة الأخرى. لا تنفّذه قبل إنشاء نسخة احتياطية والتحقق منها. هل تريد الانتقال إلى خطوة التحقق الأمني؟", "تأكيد المسح الشامل", MessageBoxButton.YesNo, MessageBoxImage.Stop);
            if (warning != MessageBoxResult.Yes) return;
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
            if (!ConfirmSettingsBeforeExit()) return;
            var security = new OwnerSecurityWindow(true) { Owner = this };
            if (security.ShowDialog() != true) return;
            if (MessageBox.Show("هذا الإجراء نهائي ويزيل حساب Auth بعد حذف دليل المستخدم والغرفة والتحقق من اختفائها. هل أنت متأكد؟", "تأكيد أخير", MessageBoxButton.YesNo, MessageBoxImage.Stop) != MessageBoxResult.Yes) return;
            try
            {
                _timer.Stop(); _securityWatchTimer.Stop(); _notificationsTimer.Stop(); _idleLockTimer.Stop();
                await _sessions.DeleteOwnerAccountCompletelyAsync(_session, security.Password, security.Confirmation);
                MessageBox.Show("تم حذف حساب المالك والغرفة السحابية وحساب Firebase Authentication.", "تم الحذف النهائي", MessageBoxButton.OK, MessageBoxImage.Information);
                var login = new AuthWindow(); login.Show(); _closing = true; Close();
            }
            catch (Exception ex) { _timer.Start(); _securityWatchTimer.Start(); _notificationsTimer.Start(); _idleLockTimer.Start(); Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حذف حساب المالك", ex, "تعذر حذف حساب المالك. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }

        private async void Restore_Click(object sender, RoutedEventArgs e)
        {
            await RestoreBackupCoreAsync();
        }

        private async Task RestoreBackupCoreAsync()
        {
            if (_session == null) return;

            // لا نطلب إعداد PIN جديداً أثناء الاستعادة؛ نتحقق فقط إذا كان PIN موجوداً ومفعلاً بالفعل.
            if (PinLockWindow.IsPinEnabled(_local) && !RequireSensitiveActionPin("استعادة نسخة احتياطية")) return;

            var dlg = new OpenFileDialog
            {
                Filter = "Rashidi JSON backup (*.json)|*.json|JSON (*.json)|*.json",
                CheckFileExists = true,
                Multiselect = false,
                Title = "اختر ملف النسخة الاحتياطية المراد استعادته"
            };
            if (dlg.ShowDialog() != true) return;

            string summary;
            try
            {
                var summaryPath = dlg.FileName;
                summary = await Task.Run(() => BackupFormat.Summarize(summaryPath));
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذرت قراءة النسخة", ex, "الملف المختار ليس نسخة احتياطية صالحة.");
                return;
            }

            var firstConfirmation = MessageBox.Show(
                "التأكيد الأول من اثنين\n\n" + summary +
                "\n\nستُدمج السجلات الموجودة في النسخة مع بيانات المحل الحالية. السجلات غير الموجودة في النسخة لن تُحذف، والمحذوفات الحالية لن تُسترجع. يوصى بأخذ نسخة احتياطية حديثة قبل المتابعة.\n\nهل تؤكد الانتقال إلى التأكيد النهائي؟",
                "مراجعة النسخة الاحتياطية — 1/2", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (firstConfirmation != MessageBoxResult.Yes) return;

            var secondConfirmation = MessageBox.Show(
                "التأكيد النهائي — 2 من 2\n\nسيبدأ الآن دمج بيانات الملف المحدد مع بيانات هذا المحل. تحقق من اسم الملف ومحتوياته، ولا تغلق البرنامج أثناء الاستعادة.\n\nهل توافق نهائياً على تنفيذ الاستعادة؟",
                "تأكيد نهائي لاستعادة النسخة", MessageBoxButton.YesNo, MessageBoxImage.Stop);
            if (secondConfirmation != MessageBoxResult.Yes) return;

            try
            {
                var backupPath = dlg.FileName;
                var restoreSession = _session;
                var count = await Task.Run(() => _sync.ImportBackup(restoreSession, backupPath));
                MessageBox.Show(restoreSession.IsLocal
                    ? "تمت استعادة " + count + " سجلاً على هذا الكمبيوتر."
                    : "تم وضع " + count + " سجلاً في قاعدة SQLite وطابور المزامنة. ستُرفع التغييرات بعد التحقق من صلاحية الجهاز والغرفة.",
                    "تم الاستيراد", MessageBoxButton.OK, MessageBoxImage.Information);
                await TrySyncAsync(false);
                Navigate("dashboard");
            }
            catch (InvalidOperationException ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذرت استعادة النسخة", ex, ex.Message); }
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
                var printStore = ReadStore();
                var printTitle = txtSectionTitle.Text + " — " + (row.Name ?? row.Id);
                var printSub = txtSectionSubtitle.Text;
                PdfDocumentPreviewWindow.ShowPreview(this, printTitle, printSub,
                    summary, headers, rows, "سجل_" + SafePdfFileName(row.Id) + ".pdf",
                    path => PdfExportService.ExportGridReport(path,
                        printStore == null ? "" : (printStore["name"]?.ToString() ?? printStore["storeName"]?.ToString() ?? ""),
                        printStore == null ? "" : (printStore["address"]?.ToString() ?? ""),
                        printStore == null ? "" : (printStore["phone"]?.ToString() ?? ""),
                        printTitle, printSub, summary,
                        _session == null ? "" : (_session.Name ?? ""), headers, rows, printStore),
                    printStore);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("تعذر تجهيز معاينة الطباعة", ex, "تعذر تجهيز معاينة الطباعة. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        private void WhatsApp_Click(object sender, RoutedEventArgs e)
        {
            if (_session != null && !_session.IsLocal && !(_session.IsOwner && !_session.IsSubUser) && !HasPermission("send_whatsapp"))
            { MessageBox.Show("ليس لديك صلاحية إرسال رسائل واتساب."); return; }
            var row = dataGrid == null ? null : dataGrid.SelectedItem as CloudRow; if (row == null) { MessageBox.Show("حدد حساباً أو فاتورة أولاً."); return; }
            try
            {
                JObject o;
                try { o = String.IsNullOrWhiteSpace(row.RawJson) ? new JObject() : JObject.Parse(row.RawJson); }
                catch { o = new JObject(); }
                var phone = new[] { o["whatsapp"]?.ToString(), o["phone"]?.ToString(), o["custPhone"]?.ToString() }
                    .FirstOrDefault(x => !String.IsNullOrWhiteSpace(x));
                if (String.IsNullOrWhiteSpace(phone)) { MessageBox.Show("لا يوجد رقم هاتف أو واتساب في السجل المحدد."); return; }
                var waStore = ReadStore();
                var cc = new string(((string)(waStore == null ? null : waStore["whatsappCountryCode"]) ?? "967").Where(Char.IsDigit).ToArray());
                if (String.IsNullOrWhiteSpace(cc)) cc = "967";
                var digits = new string(phone.Where(Char.IsDigit).ToArray());
                while (digits.StartsWith("00", StringComparison.Ordinal) && digits.Length > 4) digits = digits.Substring(2);
                if (digits.StartsWith("07", StringComparison.Ordinal) && digits.Length == 10) digits = cc + digits.Substring(1);
                else if (digits.StartsWith("7", StringComparison.Ordinal) && digits.Length == 9) digits = cc + digits;
                if (digits.Length < 9) { MessageBox.Show("رقم الهاتف أو واتساب غير صالح."); return; }
                var text = Uri.EscapeDataString("مرحباً، بخصوص " + txtSectionTitle.Text + " رقم " + row.Id + " — " + row.Total);
                using (var launched = Process.Start(new ProcessStartInfo("https://wa.me/" + digits + "?text=" + text) { UseShellExecute = true }))
                {
                    if (launched == null) throw new InvalidOperationException("تعذر فتح رابط واتساب.");
                }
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
            _securityWatchTimer.Stop();
            _notificationsTimer.Stop();
            _idleLockTimer.Stop();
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
                if (!_closing)
                {
                    _idleLockTimer.Start();
                    if (!_session.IsLocal)
                    {
                        _timer.Start();
                        _securityWatchTimer.Start();
                        _notificationsTimer.Start();
                    }
                }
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
            if (_closing || _signingOut) return;
            if (!ConfirmSettingsBeforeExit()) return;
            if (MessageBox.Show("هل تريد تسجيل الخروج من هذا الكمبيوتر؟", "تسجيل الخروج", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _notificationCacheReady = false;
            if (_searchDebounceTimer != null) _searchDebounceTimer.Stop();
            _signingOut = true;
            _closing = true;
            _timer.Stop();
            _securityWatchTimer.Stop();
            _notificationsTimer.Stop();
            _idleLockTimer.Stop();
            if (!_session.IsLocal && _sessions != null) { try { await _sessions.SignOutAsync(_session); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); } }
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
                if (_searchDebounceTimer != null) _searchDebounceTimer.Stop();
                LoadRows();
                e.Handled = true;
            }
            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
            {
                if (e.Key == Key.S) { Navigate("sales"); New_Click(this, new RoutedEventArgs()); e.Handled = true; }
                if (e.Key == Key.P) { Navigate("purchases"); New_Click(this, new RoutedEventArgs()); e.Handled = true; }
                if (e.Key == Key.Q) { OpenQuickSale(); e.Handled = true; }
            }
        }
        private sealed class RowLoadRequest
        {
            public string Collection;
            public string Section;
            public string Query;
            public string FromDate;
            public string ToDate;
            public bool ProductsArchivedMode;
            public string AccountCategoryFilter;
            public string AccountBalanceFilter;
            public string AccountSortFilter;
            public string InvoicePaymentFilter;
            public string InvoiceStatusFilter;
            public string ServiceStatusFilter;
            public string DailyJournalStatusFilter;
        }

        private sealed class AccountsOverviewResult
        {
            public int ActiveCount;
            public bool CanSeeTrial;
            public double LahuTotal;
            public double AlayhTotal;
            public double TrialDifference;
            public List<JObject> CustomCategories;
            public List<AccountCategoryCardData> CategorySummaries;
            public List<KeyValuePair<string, double>> ExpenseBreakdown;
            public string SelectedCategory;
            public string SelectedTitle;
            public bool ArchivedMode;
            public int DisplayedCount;
            public double DisplayedLahu;
            public double DisplayedAlayh;
            public double DisplayedTrialDifference;
        }

        private sealed class AiLocalSnapshot
        {
            public JObject Store { get; set; }
            public string Answer { get; set; }
            public IList<JObject> Accounts { get; set; }
        }

        private sealed class SettingsLookupResult
        {
            public List<KeyValuePair<string, string>> Cashboxes { get; set; }
            public List<KeyValuePair<string, string>> Warehouses { get; set; }
        }

        private sealed class NotificationSnapshot
        {
            public bool AutomaticLogChanged { get; set; }
            public List<JObject> Items { get; set; }
        }

        private sealed class DashboardLoadResult
        {
            public string StoreName; public int ActiveAccounts; public int SalesCount; public int PurchasesCount; public int ProductCount;
            public int DailyJournalCount; public int TodayTransactions; public bool TodayClosing; public string TodayNetProfit; public bool ShowTodayProfit;
        }

        private sealed class StatisticsLoadResult
        {
            public string Sales; public string TodayProfit; public string Purchases; public string Expenses; public string Liquidity; public string InventoryValue;
            public string CustomerDebt; public string SupplierDue; public string RecapText;
            public double NSales, NCost, NGross, NExpenses, NNet, NLiquidity, NMainCash, NCashboxes, NBanks, NWallets, NInventory, NCustomerDebt, NSupplierDue, NSupplierAdvances;
            public List<MetricItem> Metrics; public List<CloudRow> RecordRows;
        }

        private sealed class RowLoadResult
        {
            public List<CloudRow> Rows;
            public List<JObject> ProductContext;
            public AccountsOverviewResult AccountsOverview;
            public double DisplayTotal;
            public double JournalTotal;
            public double JournalPaid;
            public double JournalRemaining;
            public double DebitTotal;
            public double CreditTotal;
            public double ClosingReceipts;
            public double ClosingPayments;
            public double ClosingDifference;
            public double InvoiceTotal;
            public double InvoicePaid;
            public double InvoiceRemaining;
            public double ServiceTotal;
            public double PrintingTotal;
            public int PrintingQuantity;
            public double PrintingTodayTotal;
            public int PrintingTodayQuantity;
            public int PrintingTodayCount;
        }

    }
    internal sealed class SavedAccountPick
    {
        public string Uid { get; private set; }
        public string Display { get; private set; }
        public SavedAccountPick(string uid, string name, string email, string role)
        {
            Uid = uid ?? String.Empty;
            var identity = String.IsNullOrWhiteSpace(name) ? email : name + "  •  " + email;
            Display = identity + (String.IsNullOrWhiteSpace(role) ? String.Empty : "  •  " + role);
        }
    }

    public sealed class MetricItem
    {
        public string Label { get; private set; } public string Value { get; private set; } public string Note { get; private set; }
        public MetricItem(string label, string value, string note) { Label = label; Value = value; Note = note; }
    }
}
