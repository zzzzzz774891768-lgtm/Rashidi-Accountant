using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class AIHubView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return null; } }
        public event Action<string> PromptSubmitted;
        private void Send_Click(object sender, RoutedEventArgs e)
        {
            var prompt = (txtPrompt.Text ?? "").Trim();
            if (prompt.Length == 0) return;
            AddMessage("أنت", prompt, true);
            txtPrompt.Clear();
            PromptSubmitted?.Invoke(prompt);
        }
        public void AddAnswer(string message) { AddMessage("المساعد المحلي", message, false); }
        private void AddMessage(string title, string message, bool isUser)
        {
            var border = new Border { Background = isUser ? System.Windows.Media.Brushes.AliceBlue : System.Windows.Media.Brushes.WhiteSmoke,
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(226, 232, 240)), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(10), Margin = new Thickness(0, 5, 0, 5), MaxWidth = 900,
                HorizontalAlignment = isUser ? HorizontalAlignment.Left : HorizontalAlignment.Right };
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Bold, Foreground = isUser ? System.Windows.Media.Brushes.DarkBlue : System.Windows.Media.Brushes.DarkGreen });
            panel.Children.Add(new TextBlock { Text = message ?? "", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0), Foreground = System.Windows.Media.Brushes.DarkSlateGray });
            border.Child = panel;
            conversationPanel.Children.Add(border);
        }

        public AIHubView() { InitializeComponent(); }
    }
}
