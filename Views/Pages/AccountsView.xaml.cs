using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class AccountsView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public Action<string> CategorySelected;
        public event EventHandler CreateAccountRequested;
        private void CreateAccount_Click(object sender, RoutedEventArgs e) { CreateAccountRequested?.Invoke(this, EventArgs.Empty); }
        private void CategoryButton_Click(object sender, RoutedEventArgs e) { var b = sender as Button; if (b != null && b.Tag != null) CategorySelected?.Invoke(b.Tag.ToString()); }

        public AccountsView() { InitializeComponent(); }
    }
}
