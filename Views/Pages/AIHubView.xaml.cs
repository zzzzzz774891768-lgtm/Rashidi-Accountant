using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class AIHubView : UserControl, IWorkspaceRecordsPage
    {
        private const int MaxConversationMessages = 150;
        public DataGrid RecordsGrid { get { return null; } }
        public event Action<string> PromptSubmitted;
        // يُطلب من النافذة الرئيسية عند تغيير الوضع كي يبقى مؤشر القائمة الجانبية صحيحاً.
        public event Action<string> ModeChanged;

        private string _mode = "chat";
        private bool _canUseAi = true;
        private static SolidColorBrush FrozenBrush(string color)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }

        /// <summary>الوضع الحالي: assistant (المساعد) أو chat (الدردشة) أو info (مركز المعلومات).</summary>
        public string Mode { get { return _mode; } }

        public AIHubView() { InitializeComponent(); ApplyMode("chat", false); }

        /// <summary>يضبط عنوان الصفحة ومحتواها حسب الهدف الذي جاء من القائمة الجانبية.</summary>
        public void SetMode(string mode) { ApplyMode(mode, true); }
        public void SetAiAccess(bool allowed)
        {
            _canUseAi = allowed;
            if (btnModeAssistant != null) btnModeAssistant.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
            if (btnModeChat != null) btnModeChat.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
            if (!allowed && _mode != "info") ApplyMode("info", true);
        }

        /// <summary>يعبّئ بطاقة معلومات الجهاز والحساب دون أي معرفة بأنظمة أخرى.</summary>
        public void SetInfoSnapshot(string device, string account, string store, string data)
        {
            if (txtInfoDevice != null) txtInfoDevice.Text = "الجهاز: " + (String.IsNullOrWhiteSpace(device) ? "—" : device);
            if (txtInfoAccount != null) txtInfoAccount.Text = "الحساب: " + (String.IsNullOrWhiteSpace(account) ? "—" : account);
            if (txtInfoStore != null) txtInfoStore.Text = "المحل: " + (String.IsNullOrWhiteSpace(store) ? "—" : store);
            if (txtInfoData != null) txtInfoData.Text = "البيانات: " + (String.IsNullOrWhiteSpace(data) ? "—" : data);
        }

        private void ApplyMode(string mode, bool notify)
        {
            var normalized = String.IsNullOrWhiteSpace(mode) ? "chat" : mode.Trim().ToLowerInvariant();
            if (normalized != "assistant" && normalized != "chat" && normalized != "info") normalized = "chat";
            if (!_canUseAi && normalized != "info") normalized = "info";
            _mode = normalized;

            var info = normalized == "info";
            if (conversationModePanel != null) conversationModePanel.Visibility = info ? Visibility.Collapsed : Visibility.Visible;
            if (infoModePanel != null) infoModePanel.Visibility = info ? Visibility.Visible : Visibility.Collapsed;

            if (txtHubTitle != null) txtHubTitle.Text = normalized == "info" ? "مركز المعلومات" : normalized == "assistant" ? "المساعد الذكي" : "محادثة المساعد الذكي";
            if (txtHubBadge != null) txtHubBadge.Text = normalized == "info" ? "معلومات الاستخدام" : "تحليل محلي";

            SetModeButton(btnModeAssistant, normalized == "assistant");
            SetModeButton(btnModeChat, normalized == "chat");
            SetModeButton(btnModeInfo, normalized == "info");

            if (notify && ModeChanged != null) ModeChanged(normalized);
            if (!info && txtPrompt != null) txtPrompt.Focus();
        }

        private static void SetModeButton(Button button, bool active)
        {
            if (button == null) return;
            button.Background = active ? FrozenBrush("#D9A420") : FrozenBrush("#F1EDE4");
            button.Foreground = active ? FrozenBrush("#20170A") : FrozenBrush("#1E2A38");
            button.FontWeight = active ? FontWeights.Bold : FontWeights.SemiBold;
        }

        private void ModeAssistant_Click(object sender, RoutedEventArgs e) { if (_canUseAi) ApplyMode("assistant", true); }
        private void ModeChat_Click(object sender, RoutedEventArgs e) { if (_canUseAi) ApplyMode("chat", true); }
        private void ModeInfo_Click(object sender, RoutedEventArgs e) { ApplyMode("info", true); }

        private bool _isSending;
        public void SetBusy(bool busy) { _isSending = busy; if (btnSend != null) btnSend.IsEnabled = !busy; }
        public void SetAiStatus(string badgeText)
        {
            if (txtHubBadge != null && !String.IsNullOrWhiteSpace(badgeText))
                txtHubBadge.Text = badgeText;
        }

        private void Send_Click(object sender, RoutedEventArgs e)
        {
            if (_isSending || txtPrompt == null || PromptSubmitted == null || !_canUseAi) return;
            var prompt = (txtPrompt.Text ?? "").Trim();
            if (prompt.Length == 0) return;
            AddMessage("أنت", prompt, true);
            txtPrompt.Clear();
            SetBusy(true);
            if (PromptSubmitted != null) PromptSubmitted(prompt);
        }

        public void AddAnswer(string message) { AddAnswer(message, "المساعد المحلي"); }
        public void AddAnswer(string message, string title) { AddMessage(String.IsNullOrWhiteSpace(title) ? "المساعد" : title, message, false); }

        private void AddMessage(string title, string message, bool isUser)
        {
            var border = new Border
            {
                Background = isUser ? FrozenBrush("#FDF1D2") : FrozenBrush("#FDF9F2"),
                BorderBrush = FrozenBrush("#E9DFCC"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(11, 8, 11, 8),
                Margin = new Thickness(0, 4, 0, 4),
                MaxWidth = 980,
                HorizontalAlignment = isUser ? HorizontalAlignment.Left : HorizontalAlignment.Right
            };
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Bold, FontSize = 11.5, Foreground = isUser ? FrozenBrush("#A97A08") : FrozenBrush("#1E2A38") });
            panel.Children.Add(new TextBlock { Text = message ?? "", TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Margin = new Thickness(0, 4, 0, 0), Foreground = FrozenBrush("#1C2733") });
            border.Child = panel;
            if (conversationPanel == null) return;
            conversationPanel.Children.Add(border);
            while (conversationPanel.Children.Count > MaxConversationMessages)
                conversationPanel.Children.RemoveAt(0);
            if (conversationScroller != null) conversationScroller.ScrollToEnd();
        }
    }
}
