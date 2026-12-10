using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class AIHubView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return null; } }
        public event Action<string> PromptSubmitted;
        private void Send_Click(object sender, RoutedEventArgs e) { var prompt = (txtPrompt.Text ?? "").Trim(); if (prompt.Length > 0) PromptSubmitted?.Invoke(prompt); }

        public AIHubView() { InitializeComponent(); }
    }
}
