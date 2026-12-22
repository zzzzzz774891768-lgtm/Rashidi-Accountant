using System;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Infrastructure;
using Rashidi.Accountant.Windows.Models;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>Desktop client for the same Firebase chat paths used by Android.</summary>
    public sealed class TeamChatView : UserControl, IDisposable
    {
        private readonly FirebaseSession _session;
        private readonly SessionService _sessions;
        private readonly FirebaseRestClient _db;
        private readonly string _myChatId;
        private readonly TextBox _target;
        private readonly TextBox _message;
        private readonly TextBlock _status;
        private readonly TextBlock _roomTitle;
        private readonly Button _blockButton;
        private readonly StackPanel _messages;
        private readonly HashSet<string> _blockedPeers = new HashSet<string>(StringComparer.Ordinal);
        private readonly ScrollViewer _scroll;
        private readonly DispatcherTimer _pollTimer;
        private bool _hasRenderedMessages;
        private bool _sending;
        private string _lastMessagesSignature = String.Empty;
        private static readonly SolidColorBrush HeaderBrush = CreateFrozenBrush(255, 249, 235);
        private static readonly SolidColorBrush HeaderBorderBrush = CreateFrozenBrush(218, 171, 55);
        private static readonly SolidColorBrush HeaderTextBrush = CreateFrozenBrush(30, 42, 56);
        private static readonly SolidColorBrush FrameBorderBrush = CreateFrozenBrush(225, 220, 210);
        private static readonly SolidColorBrush PrimaryButtonBrush = CreateFrozenBrush(217, 164, 32);
        private static readonly SolidColorBrush SecondaryButtonBrush = CreateFrozenBrush(245, 241, 232);
        private static readonly SolidColorBrush ButtonTextBrush = CreateFrozenBrush(30, 35, 42);
        private static readonly SolidColorBrush ButtonBorderBrush = CreateFrozenBrush(206, 164, 66);
        private static readonly SolidColorBrush MineMessageBrush = CreateFrozenBrush(255, 245, 216);
        private static readonly SolidColorBrush OtherMessageBrush = CreateFrozenBrush(244, 247, 250);
        private static readonly SolidColorBrush SenderNameBrush = CreateFrozenBrush(132, 93, 10);
        private string _groupId = "RASHIDI-GENERAL";
        private string _peerId = "";
        private bool _isGroup = true;
        private bool _busy;
        private bool _registered;
        private bool _isActive;
        private bool _disposed;
        private System.Threading.CancellationTokenSource _lifecycleCancellation;

        private System.Threading.CancellationToken CaptureLifecycleToken()
        {
            var source = _lifecycleCancellation;
            return source == null ? new System.Threading.CancellationToken(true) : source.Token;
        }

        private bool IsLifecycleActive(System.Threading.CancellationToken token)
        {
            return !_disposed && _isActive && !token.IsCancellationRequested;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _isActive = false;
            if (_pollTimer != null) _pollTimer.Stop();
            var source = _lifecycleCancellation;
            _lifecycleCancellation = null;
            if (source != null)
            {
                try { source.Cancel(); } catch (ObjectDisposedException lifecycleError) { System.Diagnostics.Trace.TraceInformation("Team chat lifecycle cancellation was already disposed: " + lifecycleError.Message); }
                source.Dispose();
            }
            _blockedPeers.Clear();
        }

        private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        public TeamChatView(FirebaseSession session, SessionService sessions, FirebaseRestClient db,
            string initialConvType = null, string initialConvId = null, string initialPeerId = null)
        {
            _session = session; _sessions = sessions; _db = db;
            _myChatId = "RASHIDI-" + ((session == null ? "" : session.Uid) ?? "").Substring(0, Math.Min(6, ((session == null ? "" : session.Uid) ?? "").Length)).ToUpperInvariant();
            if (String.IsNullOrWhiteSpace(_myChatId) || _myChatId == "RASHIDI-") _myChatId = "RASHIDI-UNKNOWN";

            var root = new Grid { Margin = new Thickness(6), FlowDirection = FlowDirection.RightToLeft };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new Border { Padding = new Thickness(13, 10, 13, 10), CornerRadius = new CornerRadius(10), Background = HeaderBrush, BorderBrush = HeaderBorderBrush, BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 7) };
            var headPanel = new DockPanel();
            _status = new TextBlock { Text = session != null && !session.IsLocal ? "جارٍ الاتصال" : "يتطلب حساباً سحابياً", VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.DarkGoldenrod, FontWeight = FontWeights.SemiBold };
            DockPanel.SetDock(_status, Dock.Left); headPanel.Children.Add(_status);
            var heading = new StackPanel();
            heading.Children.Add(new TextBlock { Text = "محادثات الفريق", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = HeaderTextBrush });
            heading.Children.Add(new TextBlock { Text = "معرّفك: " + _myChatId + "  •  المجموعة العامة: RASHIDI-GENERAL", FontSize = 11, Foreground = Brushes.DimGray, Margin = new Thickness(0, 3, 0, 0) });
            headPanel.Children.Add(heading); header.Child = headPanel; root.Children.Add(header);

            var tools = new WrapPanel { Margin = new Thickness(0, 0, 0, 7), VerticalAlignment = VerticalAlignment.Center };
            var groupButton = MakeButton("المجموعة العامة", true); groupButton.Click += async (s, e) => { _isGroup = true; _groupId = "RASHIDI-GENERAL"; _peerId = ""; _roomTitle.Text = "المجموعة العامة"; _blockButton.IsEnabled = false; await RefreshMessagesAsync(); };
            tools.Children.Add(groupButton);
            tools.Children.Add(new TextBlock { Text = "معرّف العضو", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 4, 0) });
            _target = new TextBox { Width = 190, Height = 30, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "مثال: RASHIDI-ABC123" };
            tools.Children.Add(_target);
            var openButton = MakeButton("فتح محادثة خاصة", false); openButton.Click += async (s, e) => await OpenDirectAsync(); tools.Children.Add(openButton);
            var createGroup = MakeButton("إنشاء / فتح مجموعة", false); createGroup.Click += async (s, e) => await CreateOrOpenGroupAsync(); tools.Children.Add(createGroup);
            _blockButton = MakeButton("حظر العضو", false); _blockButton.IsEnabled = false; _blockButton.Click += async (s, e) => await ToggleBlockAsync(); tools.Children.Add(_blockButton);
            _roomTitle = new TextBlock { Text = "المجموعة العامة", FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) }; tools.Children.Add(_roomTitle);
            ApplyInitialConversation(initialConvType, initialConvId, initialPeerId);
            Grid.SetRow(tools, 1); root.Children.Add(tools);

            _messages = new StackPanel { Margin = new Thickness(8) };
            _scroll = new ScrollViewer { Content = _messages, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            var messageFrame = new Border { Background = Brushes.White, BorderBrush = FrameBorderBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Child = _scroll };
            Grid.SetRow(messageFrame, 2); root.Children.Add(messageFrame);

            var compose = new DockPanel { Margin = new Thickness(0, 7, 0, 0), LastChildFill = true };
            var send = MakeButton("إرسال", true); send.Width = 92; send.Margin = new Thickness(0, 0, 7, 0); send.Click += async (s, e) => await SendMessageAsync(); DockPanel.SetDock(send, Dock.Left); compose.Children.Add(send);
            _message = new TextBox { MinHeight = 42, MaxHeight = 100, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(9), ToolTip = "اكتب رسالتك. الحد الأقصى 4000 حرف." };
            _message.KeyDown += async (s, e) => { if (e.Key == System.Windows.Input.Key.Enter && !System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift)) { e.Handled = true; await SendMessageAsync(); } };
            compose.Children.Add(_message); Grid.SetRow(compose, 3); root.Children.Add(compose);

            Content = root;
            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _pollTimer.Tick += async (s, e) => await RefreshMessagesAsync();
            Loaded += async (s, e) =>
            {
                if (_disposed) return;
                _isActive = true;
                if (_lifecycleCancellation != null)
                {
                    try { _lifecycleCancellation.Cancel(); } catch (ObjectDisposedException lifecycleError) { System.Diagnostics.Trace.TraceInformation("Team chat lifecycle cancellation was already disposed: " + lifecycleError.Message); }
                    _lifecycleCancellation.Dispose();
                }
                _lifecycleCancellation = new System.Threading.CancellationTokenSource();
                if (_registered) { _pollTimer.Start(); await RefreshMessagesAsync(); }
                else await RegisterAndStartAsync();
            };
            Unloaded += (s, e) =>
            {
                _isActive = false;
                _pollTimer.Stop();
                if (_lifecycleCancellation != null)
                {
                    try { _lifecycleCancellation.Cancel(); } catch (ObjectDisposedException lifecycleError) { System.Diagnostics.Trace.TraceInformation("Team chat lifecycle cancellation was already disposed: " + lifecycleError.Message); }
                    _lifecycleCancellation.Dispose();
                    _lifecycleCancellation = null;
                }
                _blockedPeers.Clear();
                // The view may be hosted again later. Force registration to reload the
                // server block list instead of leaving an empty in-memory list marked registered.
                _registered = false;
            };
            if (_session == null || _session.IsLocal) DisableCloudPanel();
        }

        private void ApplyInitialConversation(string convType, string convId, string peerChatId)
        {
            var type = (convType ?? String.Empty).Trim().ToLowerInvariant();
            var target = (type == "group" ? convId : (!String.IsNullOrWhiteSpace(peerChatId) ? peerChatId : convId)) ?? String.Empty;
            target = target.Trim().ToUpperInvariant();
            if (String.IsNullOrWhiteSpace(target)) return;
            var isGroup = type == "group" || target == "RASHIDI-GENERAL" || target.StartsWith("GRP-", StringComparison.Ordinal);
            if (isGroup)
            {
                _isGroup = true;
                _groupId = target;
                _peerId = String.Empty;
                _target.Text = String.Empty;
                _roomTitle.Text = target == "RASHIDI-GENERAL" ? "المجموعة العامة" : "المجموعة: " + target;
                _blockButton.IsEnabled = false;
            }
            else
            {
                _isGroup = false;
                _peerId = target;
                _target.Text = target;
                _roomTitle.Text = "محادثة خاصة مع " + target;
                _blockButton.IsEnabled = true;
            }
        }

        private static Button MakeButton(string text, bool primary)
        {
            return new Button { Content = text, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(3), FontWeight = FontWeights.SemiBold, Background = primary ? PrimaryButtonBrush : SecondaryButtonBrush, Foreground = ButtonTextBrush, BorderBrush = ButtonBorderBrush };
        }

        private void DisableCloudPanel()
        {
            _target.IsEnabled = false; _message.IsEnabled = false;
            _messages.Children.Add(new TextBlock { Text = "تتطلب محادثات الفريق تسجيل الدخول بحساب سحابي، كما في تطبيق أندرويد.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, Margin = new Thickness(8) });
        }

        private async Task<string> FreshTokenAsync() { return await _sessions.GetFreshTokenAsync(_session).ConfigureAwait(false); }

        private async Task RegisterAndStartAsync()
        {
            if (_registered || _session == null || _session.IsLocal || !_isActive) return;
            var lifecycle = CaptureLifecycleToken();
            _registered = true;
            try
            {
                var profile = new JObject { ["chatId"] = _myChatId, ["uid"] = _session.Uid, ["displayName"] = _session.Name ?? _session.Email ?? "مستخدم", ["name"] = _session.Name ?? _session.Email ?? "مستخدم", ["email"] = _session.Email ?? "", ["updatedAt"] = new JObject { [".sv"] = "timestamp" } };
                var token = await FreshTokenAsync().ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) { _registered = false; return; }
                await _db.PatchAsync("chat_users/" + _myChatId, token, profile).ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) { _registered = false; return; }
                await _db.PutAsync("chat_user_index/" + _session.Uid, token, new JValue(_myChatId)).ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) { _registered = false; return; }
                await _db.PutAsync("chat_groups/RASHIDI-GENERAL/members/" + _myChatId, token, new JValue(true)).ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) { _registered = false; return; }
                var blocked = await _db.GetAsync("chat_blocks/" + _myChatId, token).ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) { _registered = false; return; }
                _blockedPeers.Clear();
                foreach (var prop in (blocked as JObject ?? new JObject()).Properties()) if (String.Equals(prop.Value.ToString(), "true", StringComparison.OrdinalIgnoreCase)) _blockedPeers.Add(prop.Name);
                UpdateBlockButton();
                _status.Text = "متصل • تحديث تلقائي كل 5 ثوانٍ"; _status.Foreground = Brushes.ForestGreen;
                if (_isActive && !lifecycle.IsCancellationRequested) { _pollTimer.Start(); await RefreshMessagesAsync(); }
            }
            catch (Exception ex)
            {
                _registered = false;
                if (!_isActive || lifecycle.IsCancellationRequested) return;
                _status.Text = "تعذر تفعيل الدردشة. تحقق من الاتصال والصلاحيات."; _status.Foreground = Brushes.Firebrick;
                ErrorReporter.ReportOperational("محادثات الفريق - التسجيل", ex, "تعذر تفعيل محادثات الفريق. تحقق من الاتصال السحابي وصلاحيات الحساب ثم أعد المحاولة.");
            }
        }

        private async Task OpenDirectAsync()
        {
            var id = (_target.Text ?? "").Trim().ToUpperInvariant();
            if (!Regex.IsMatch(id, "^[A-Z0-9-]{4,32}$") || String.Equals(id, _myChatId, StringComparison.Ordinal))
            { MessageBox.Show("أدخل معرّف دردشة صحيحاً لعضو آخر.", "محادثات الفريق", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            var lifecycle = CaptureLifecycleToken();
            try
            {
                var token = await FreshTokenAsync().ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) return;
                var profile = await _db.GetAsync("chat_users/" + id + "/chatId", token).ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) return;
                if (profile == null || profile.Type == JTokenType.Null)
                { MessageBox.Show("لم يتم العثور على هذا العضو في سجل محادثات الفريق. تحقق من المعرّف.", "محادثات الفريق", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                _target.Text = id; _peerId = id; _isGroup = false; _roomTitle.Text = "محادثة خاصة مع " + id;
                _blockButton.IsEnabled = true; UpdateBlockButton();
                await RefreshMessagesAsync();
            }
            catch (Exception ex) { ErrorReporter.ReportOperational("محادثات الفريق - فتح محادثة", ex, "تعذر فتح المحادثة الخاصة. تحقق من المعرّف والاتصال السحابي."); }
        }

        private async Task CreateOrOpenGroupAsync()
        {
            var dialog = new Window { Title = "إنشاء / فتح مجموعة دردشة", Width = 430, Height = 235, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this), ResizeMode = ResizeMode.NoResize, FlowDirection = FlowDirection.RightToLeft, Background = Brushes.White };
            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(new TextBlock { Text = "معرّف المجموعة مثل GRP-SALES", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 4) });
            var idBox = new TextBox { Height = 30, Margin = new Thickness(0, 0, 0, 10), Text = "GRP-" };
            panel.Children.Add(idBox);
            panel.Children.Add(new TextBlock { Text = "معرّفات الأعضاء (اختياري، مفصولة بفاصلة)", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 4) });
            var membersBox = new TextBox { Height = 30, Margin = new Thickness(0, 0, 0, 12) };
            panel.Children.Add(membersBox);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
            var ok = MakeButton("إنشاء / فتح", true); ok.Click += (s, e) => { if (String.IsNullOrWhiteSpace(idBox.Text)) return; dialog.DialogResult = true; dialog.Close(); };
            var cancel = MakeButton("إلغاء", false); cancel.Click += (s, e) => { dialog.DialogResult = false; dialog.Close(); };
            buttons.Children.Add(ok); buttons.Children.Add(cancel); panel.Children.Add(buttons); dialog.Content = panel;
            if (dialog.ShowDialog() != true) return;
            var raw = Regex.Replace((idBox.Text ?? "").Trim().ToUpperInvariant().Replace(" ", "-"), "[^A-Z0-9-]", "");
            if (raw.Length == 0) return;
            var groupId = raw.StartsWith("GRP-", StringComparison.Ordinal) ? raw : "GRP-" + raw;
            if (!Regex.IsMatch(groupId, "^[A-Za-z0-9-]{4,32}$") || groupId == "RASHIDI-GENERAL") { MessageBox.Show("معرّف المجموعة غير صالح."); return; }
            var members = (membersBox.Text ?? "").Split(new[] { ',', '،' }, StringSplitOptions.RemoveEmptyEntries).Select(x => Regex.Replace(x.Trim().ToUpperInvariant(), "[^A-Z0-9-]", "")).Where(x => Regex.IsMatch(x, "^[A-Z0-9-]{4,32}$")).Distinct(StringComparer.Ordinal).ToList();
            var memberMap = new JObject { [_myChatId] = true };
            foreach (var member in members) memberMap[member] = true;
            var lifecycle = CaptureLifecycleToken();
            try
            {
                var token = await FreshTokenAsync().ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) return;
                var groupPath = "chat_groups/" + groupId;
                var snapshot = await _db.GetWithEtagAsync(groupPath, token).ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) return;
                var current = snapshot["value"];
                if (current == null || current.Type == JTokenType.Null)
                {
                    var group = new JObject
                    {
                        ["id"] = groupId, ["name"] = groupId,
                        ["createdByUid"] = _session.Uid,
                        ["createdAt"] = new JObject { [".sv"] = "timestamp" },
                        ["members"] = memberMap
                    };
                    var etag = (string)snapshot["etag"];
                    if (String.IsNullOrWhiteSpace(etag) || !await _db.PutIfMatchAsync(groupPath, token, group, etag).ConfigureAwait(true))
                    {
                        if (!IsLifecycleActive(lifecycle)) return;
                        var reread = await _db.GetAsync(groupPath, token).ConfigureAwait(true);
                        if (!IsLifecycleActive(lifecycle)) return;
                        if (reread == null || reread.Type == JTokenType.Null)
                            return;
                        current = reread;
                    }
                    else current = group;
                }
                if (!IsLifecycleActive(lifecycle)) return;
                var existingMembers = current["members"] as JObject;
                var memberToken = existingMembers == null ? null : existingMembers[_myChatId];
                bool memberBool = false;
                var isMember = memberToken != null && (memberToken.Type == JTokenType.Boolean ? memberToken.Value<bool>() : Boolean.TryParse(memberToken.ToString(), out memberBool) && memberBool || memberToken.ToString().Trim() == "1");
                var isCreator = String.Equals((string)current["createdByUid"], _session.Uid, StringComparison.Ordinal);
                if (!isMember && !isCreator)
                {
                    MessageBox.Show("حسابك ليس عضواً في هذه المجموعة.");
                    return;
                }
                // Membership changes target individual RTDB keys so concurrent edits by other
                // devices cannot be overwritten by a stale whole-group PUT.
                foreach (var member in members)
                {
                    if (!IsLifecycleActive(lifecycle)) return;
                    await _db.PutAsync(groupPath + "/members/" + member, token, new JValue(true)).ConfigureAwait(true);
                    if (!IsLifecycleActive(lifecycle)) return;
                }
                _groupId = groupId; _isGroup = true; _peerId = ""; _roomTitle.Text = "المجموعة: " + groupId; _blockButton.IsEnabled = false;
                await RefreshMessagesAsync();
            }
            catch (Exception ex) { ErrorReporter.ReportOperational("محادثات الفريق - المجموعات", ex, "تعذر إنشاء المجموعة أو فتحها. تأكد من صحة المعرّف وأن حسابك عضو فيها."); }
        }

        private async Task ToggleBlockAsync()
        {
            if (_isGroup || String.IsNullOrWhiteSpace(_peerId)) return;
            // Freeze the selected peer and write path before token refresh. The selected
            // conversation may change while awaiting auth; a block operation must never
            // be redirected to whichever peer happens to be selected afterwards.
            var targetPeerId = _peerId;
            var targetMyChatId = _myChatId;
            var targetPath = "chat_blocks/" + targetMyChatId + "/" + targetPeerId;
            var blocked = _blockedPeers.Contains(targetPeerId);
            var lifecycle = CaptureLifecycleToken();
            try
            {
                var token = await FreshTokenAsync().ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) return;
                if (blocked) { await _db.DeleteAsync(targetPath, token).ConfigureAwait(true); if (!IsLifecycleActive(lifecycle)) return; _blockedPeers.Remove(targetPeerId); }
                else { await _db.PutAsync(targetPath, token, new JValue(true)).ConfigureAwait(true); if (!IsLifecycleActive(lifecycle)) return; _blockedPeers.Add(targetPeerId); }
                UpdateBlockButton();
                if (!_isGroup && String.Equals(_peerId, targetPeerId, StringComparison.Ordinal)) await RefreshMessagesAsync();
            }
            catch (Exception ex) { ErrorReporter.ReportOperational("محادثات الفريق - الحظر", ex, "تعذر تحديث قائمة الحظر. تحقق من اتصال الإنترنت وصلاحيات الحساب."); }
        }

        private void UpdateBlockButton()
        {
            if (_blockButton == null) return;
            _blockButton.Content = _blockedPeers.Contains(_peerId) ? "فك الحظر" : "حظر العضو";
        }

        private static bool IsSafeMessageId(string messageId)
        {
            return !String.IsNullOrWhiteSpace(messageId) &&
                messageId.IndexOf('/') < 0 && messageId.IndexOf("..", StringComparison.Ordinal) < 0 &&
                messageId.IndexOf('\\') < 0;
        }

        private async Task HideMessageForMeAsync(string messageId)
        {
            if (!IsSafeMessageId(messageId)) return;
            try
            {
                // Freeze the target before the token refresh. The user may switch rooms while
                // this await is in flight; the operation must never drift into the new room.
                var targetPath = CurrentPath();
                var targetUid = _session.Uid;
                var lifecycle = CaptureLifecycleToken();
                var token = await FreshTokenAsync().ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) return;
                await _db.PutAsync(targetPath + "/" + messageId + "/hiddenFor/" + targetUid, token, new JValue(true)).ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) return;
                if (String.Equals(CurrentPath(), targetPath, StringComparison.Ordinal)) await RefreshMessagesAsync();
            }
            catch (Exception ex) { ErrorReporter.ReportOperational("محادثات الفريق - إخفاء رسالة", ex, "تعذر إخفاء الرسالة من محادثتك. لم يتم حذفها من الطرف الآخر."); }
        }

        private async Task DeleteMessageForEveryoneAsync(string messageId)
        {
            if (!IsSafeMessageId(messageId)) return;
            if (MessageBox.Show("سيتم حذف الرسالة للجميع نهائياً. هل تريد المتابعة؟", "حذف الرسالة", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try
            {
                var targetPath = CurrentPath();
                var targetUid = _session.Uid;
                var lifecycle = CaptureLifecycleToken();
                var token = await FreshTokenAsync().ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) return;
                var messagePath = targetPath + "/" + messageId;
                var existing = await _db.GetAsync(messagePath, token).ConfigureAwait(true) as JObject;
                if (!IsLifecycleActive(lifecycle)) return;
                if (existing == null || !String.Equals((string)existing["senderUid"], targetUid, StringComparison.Ordinal))
                {
                    MessageBox.Show("يمكن حذف الرسائل التي أرسلتها فقط.");
                    return;
                }
                await _db.DeleteAsync(messagePath, token).ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) return;
                if (String.Equals(CurrentPath(), targetPath, StringComparison.Ordinal)) await RefreshMessagesAsync();
            }
            catch (Exception ex) { ErrorReporter.ReportOperational("محادثات الفريق - حذف رسالة", ex, "تعذر حذف الرسالة للجميع. لم يتغير سجل الرسالة."); }
        }

        private string CurrentPath()
        {
            if (_isGroup) return "chat_groups/" + _groupId + "/messages";
            var first = String.CompareOrdinal(_myChatId, _peerId) < 0 ? _myChatId : _peerId;
            var second = String.CompareOrdinal(_myChatId, _peerId) < 0 ? _peerId : _myChatId;
            return "direct_messages/" + first + "_" + second;
        }

        private async Task RefreshMessagesAsync(bool forceScrollToEnd = false)
        {
            if (!_isActive || _busy || _session == null || _session.IsLocal || !_registered) return;
            var lifecycle = CaptureLifecycleToken();
            _busy = true;
            try
            {
                var token = await FreshTokenAsync().ConfigureAwait(true);
                if (!_isActive || lifecycle.IsCancellationRequested) return;
                var data = await _db.GetAsync(CurrentPath(), token).ConfigureAwait(true);
                if (!_isActive || lifecycle.IsCancellationRequested) return;
                var allRows = (data as JObject ?? new JObject()).Properties()
                    .Select(p => { var row = p.Value as JObject; if (row == null) return null; var clone = (JObject)row.DeepClone(); clone["id"] = p.Name; return clone; })
                    .Where(x => x != null && IsSafeMessageId((string)x["id"]))
                    .Where(x => !String.Equals(x["hiddenFor"]?[_session.Uid]?.ToString(), "true", StringComparison.OrdinalIgnoreCase) && !String.Equals(x["hiddenFor"]?[_myChatId]?.ToString(), "true", StringComparison.OrdinalIgnoreCase))
                    .Where(x => String.Equals((string)x["senderUid"], _session.Uid, StringComparison.Ordinal) || !_blockedPeers.Contains((string)x["senderId"] ?? ""))
                    .OrderBy(x => (long?)x["timestamp"] ?? 0L).ToList();
                var rows = allRows.Skip(Math.Max(0, allRows.Count - 300)).ToList();
                var signature = CurrentPath() + "|" + String.Join("|", rows.Select(x =>
                    ((string)x["id"] ?? String.Empty) + ":" + ((string)x["updatedAt"] ?? ((long?)x["timestamp"] ?? 0L).ToString(System.Globalization.CultureInfo.InvariantCulture))));
                if (String.Equals(signature, _lastMessagesSignature, StringComparison.Ordinal)) return;
                var wasAtBottom = _scroll.ScrollableHeight <= 1d || _scroll.VerticalOffset >= _scroll.ScrollableHeight - 24d;
                var shouldScroll = forceScrollToEnd || !_hasRenderedMessages || wasAtBottom;
                _messages.Children.Clear();
                foreach (var row in rows)
                {
                    var mine = String.Equals((string)row["senderUid"], _session.Uid, StringComparison.Ordinal);
                    var outer = new Border { Background = mine ? MineMessageBrush : OtherMessageBrush, BorderBrush = FrameBorderBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(3), HorizontalAlignment = mine ? HorizontalAlignment.Left : HorizontalAlignment.Right, MaxWidth = 900 };
                    var panel = new StackPanel();
                    panel.Children.Add(new TextBlock { Text = (string)row["senderName"] ?? (string)row["senderId"] ?? "مستخدم", FontWeight = FontWeights.Bold, FontSize = 11, Foreground = SenderNameBrush });
                    panel.Children.Add(new TextBlock { Text = (string)row["text"] ?? "", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0), FontSize = 12.5 });
                    var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
                    var hide = MakeButton("إخفاء لدي", false); hide.FontSize = 10; hide.Padding = new Thickness(7, 3, 7, 3); hide.Click += async (s, e) => await HideMessageForMeAsync((string)row["id"] ?? ""); actions.Children.Add(hide);
                    if (mine) { var delete = MakeButton("حذف للجميع", false); delete.FontSize = 10; delete.Padding = new Thickness(7, 3, 7, 3); delete.Foreground = Brushes.DarkRed; delete.Click += async (s, e) => await DeleteMessageForEveryoneAsync((string)row["id"] ?? ""); actions.Children.Add(delete); }
                    panel.Children.Add(actions);
                    var timestamp = (long?)row["timestamp"] ?? 0L;
                    if (timestamp > 0) panel.Children.Add(new TextBlock { Text = DateTimeOffset.FromUnixTimeMilliseconds(timestamp).ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture), FontSize = 9, Foreground = Brushes.Gray, Margin = new Thickness(0, 3, 0, 0) });
                    outer.Child = panel; _messages.Children.Add(outer);
                }
                if (rows.Count == 0) _messages.Children.Add(new TextBlock { Text = "لا توجد رسائل بعد. ابدأ المحادثة برسالة جديدة.", Foreground = Brushes.Gray, Margin = new Thickness(8) });
                _lastMessagesSignature = signature;
                _hasRenderedMessages = true;
                if (_isActive && !lifecycle.IsCancellationRequested && shouldScroll) _scroll.ScrollToEnd();
            }
            catch (Exception ex)
            {
                if (IsLifecycleActive(lifecycle))
                { _status.Text = "تعذر تحديث المحادثة. تحقق من الاتصال والصلاحيات."; _status.Foreground = Brushes.Firebrick; ErrorReporter.ReportOperational("محادثات الفريق - تحديث الرسائل", ex, "تعذر تحديث الرسائل. تحقق من اتصال الإنترنت ثم أعد المحاولة."); }
            }
            finally { _busy = false; }
        }

        private async Task SendMessageAsync()
        {
            if (_sending) return;
            var text = (_message.Text ?? "").Trim();
            if (String.IsNullOrWhiteSpace(text) || _session == null || _session.IsLocal || !_registered) return;
            if (text.Length > 4000) { MessageBox.Show("الحد الأقصى للرسالة 4000 حرف."); return; }
            if (!_isGroup && String.IsNullOrWhiteSpace(_peerId)) { MessageBox.Show("افتح محادثة خاصة أو اختر المجموعة العامة أولاً."); return; }
            if (!_isGroup && _blockedPeers.Contains(_peerId)) { MessageBox.Show("لا يمكن إرسال رسالة إلى مستخدم محظور. فك الحظر أولاً إن رغبت بالمراسلة.", "محادثات الفريق", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            _sending = true;
            var targetPath = CurrentPath();
            var wasGroup = _isGroup;
            var targetGroupId = _groupId;
            var targetPeerId = _peerId;
            var targetSenderUid = _session.Uid;
            var targetSenderName = _session.Name ?? _session.Email ?? "مستخدم";
            var targetSenderChatId = _myChatId;
            var lifecycle = CaptureLifecycleToken();
            var id = "MSG-WIN-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString() + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var message = new JObject { ["id"] = id, ["senderUid"] = targetSenderUid, ["senderId"] = targetSenderChatId, ["senderName"] = targetSenderName, ["text"] = text, ["timestamp"] = new JObject { [".sv"] = "timestamp" } };
            var convType = wasGroup ? "group" : "dm";
            string convId;
            if (wasGroup) { message["groupId"] = targetGroupId; convId = targetGroupId; }
            else
            {
                message["recipientId"] = targetPeerId;
                var first = String.CompareOrdinal(_myChatId, targetPeerId) < 0 ? _myChatId : targetPeerId;
                var second = String.CompareOrdinal(_myChatId, targetPeerId) < 0 ? targetPeerId : _myChatId;
                convId = first + "_" + second;
            }
            try
            {
                var token = await FreshTokenAsync().ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) return;
                await _db.PutAsync(targetPath + "/" + id, token, message).ConfigureAwait(true);
                if (!IsLifecycleActive(lifecycle)) return;
                var notif = new JObject { ["id"] = id, ["dedupKey"] = id, ["senderUid"] = targetSenderUid, ["senderChatId"] = targetSenderChatId, ["senderId"] = targetSenderChatId, ["senderName"] = targetSenderName, ["convType"] = convType, ["convId"] = convId, ["title"] = ("رسالة جديدة من " + targetSenderName).Substring(0, Math.Min(120, ("رسالة جديدة من " + targetSenderName).Length)), ["body"] = text.Substring(0, Math.Min(160, text.Length)), ["textPreview"] = text.Substring(0, Math.Min(100, text.Length)), ["createdAt"] = new JObject { [".sv"] = "timestamp" }, ["timestamp"] = new JObject { [".sv"] = "timestamp" } };
                if (wasGroup) notif["groupId"] = targetGroupId; else notif["recipientChatId"] = targetPeerId;
                try { await _db.PutAsync("chat_notifications_outbox/NOTIF_" + id, token, notif).ConfigureAwait(true); }
                catch (Exception ex) { if (IsLifecycleActive(lifecycle)) System.Diagnostics.Trace.TraceWarning("Chat notification enqueue failed: " + ex.Message); }
                if (!IsLifecycleActive(lifecycle)) return;
                if (String.Equals((_message.Text ?? "").Trim(), text, StringComparison.Ordinal)) _message.Clear();
                if (String.Equals(CurrentPath(), targetPath, StringComparison.Ordinal)) await RefreshMessagesAsync(true);
            }
            catch (Exception ex) { if (IsLifecycleActive(lifecycle)) ErrorReporter.ReportOperational("محادثات الفريق - إرسال رسالة", ex, "تعذر إرسال الرسالة. لم نؤكد وصولها؛ تحقق من المحادثة قبل إعادة الإرسال لتجنب التكرار."); }
            finally { _sending = false; }
        }
    }
}
