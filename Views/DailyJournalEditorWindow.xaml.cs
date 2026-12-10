using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class DailyJournalEditorWindow : Window
    {
        private readonly AccountingWorkspaceService _workspace; private readonly string _id;
        public DailyJournalEditorWindow(AccountingWorkspaceService workspace, JObject existing)
        {
            InitializeComponent(); _workspace = workspace; _id = existing == null ? "" : (string)existing["id"] ?? "";
            txtTitle.Text = existing == null ? "إضافة تذكير يومية" : "تعديل تذكير يومية";
            txtName.Text = existing == null ? "" : (string)existing["name"] ?? "";
            txtAmount.Text = existing == null ? "" : Convert.ToString((double?)existing["amount"] ?? 0, CultureInfo.InvariantCulture);
            txtDate.Text = existing == null ? DateTime.Today.ToString("yyyy-MM-dd") : (string)existing["date"] ?? "";
            txtTime.Text = existing == null ? DateTime.Now.ToString("HH:mm") : (string)existing["time"] ?? "";
            txtDetails.Text = existing == null ? "" : (string)existing["details"] ?? (string)existing["notes"] ?? "";
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) { DialogResult = false; Close(); } if (e.Key == Key.Enter && !txtDetails.IsKeyboardFocused) { Save_Click(this, new RoutedEventArgs()); e.Handled = true; } };
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try { double amount; if (!Double.TryParse(txtAmount.Text.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out amount)) throw new InvalidOperationException("أدخل مبلغاً صحيحاً بالأرقام الإنجليزية."); _workspace.SaveDailyJournalEntry(_id, txtName.Text, amount, txtDate.Text.Trim(), txtTime.Text.Trim(), txtDetails.Text); DialogResult = true; Close(); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "تعذر حفظ قيد اليومية", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; Close(); }
    }
}
