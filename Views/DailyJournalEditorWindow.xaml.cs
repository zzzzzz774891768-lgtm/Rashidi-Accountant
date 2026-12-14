using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Services;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class DailyJournalEditorWindow : Window
    {

        /// <summary>تاريخ مخزَّن → تقويم (أداة موحّدة في DatePickerHelper).</summary>
        private static DateTime? ParseStoredDate(string storedValue)
        {
            return Rashidi.Accountant.Windows.Services.DatePickerHelper.Parse(storedValue);
        }

        /// <summary>التاريخ المختار → نص yyyy-MM-dd للتخزين.</summary>
        private string SelectedDateText()
        {
            return Rashidi.Accountant.Windows.Services.DatePickerHelper.ToStoredText(dpDate);
        }
        private readonly AccountingWorkspaceService _workspace; private readonly string _id;
        public DailyJournalEditorWindow(AccountingWorkspaceService workspace, JObject existing)
        {
            InitializeComponent(); _workspace = workspace; _id = existing == null ? "" : (string)existing["id"] ?? "";
            txtTitle.Text = existing == null ? "إضافة تذكير يومية" : "تعديل تذكير يومية";
            txtName.Text = existing == null ? "" : (string)existing["name"] ?? "";
            txtAmount.Text = existing == null ? "" : Convert.ToString((double?)existing["amount"] ?? 0, CultureInfo.InvariantCulture);
            dpDate.SelectedDate = existing == null ? DateTime.Today : ParseStoredDate((string)existing["date"]);
            txtTime.Text = existing == null ? DateTime.Now.ToString("HH:mm") : (string)existing["time"] ?? "";
            txtDetails.Text = existing == null ? "" : (string)existing["details"] ?? (string)existing["notes"] ?? "";
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) { DialogResult = false; Close(); } if (e.Key == Key.Enter && !txtDetails.IsKeyboardFocused) { Save_Click(this, new RoutedEventArgs()); e.Handled = true; } };
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try { double amount; if (!MoneyMath.TryParseDoubleInput(txtAmount.Text, out amount)) throw new InvalidOperationException("أدخل مبلغاً رقمياً صحيحاً."); _workspace.SaveDailyJournalEntry(_id, txtName.Text, amount, SelectedDateText(), txtTime.Text.Trim(), txtDetails.Text); DialogResult = true; Close(); }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ قيد اليومية", ex, "تعذر حفظ قيد اليومية. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
        }
        /// <summary>تغيير التاريخ لا يحتاج خطوة إضافية؛ الزر «حفظ» يبقى هو الفاصل.</summary>
        private void Date_Changed(object sender, SelectionChangedEventArgs e)
        {
            // لا شيء: التاريخ يُقرأ عند الحفظ من التقويم مباشرة.
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; Close(); }
    }
}
