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
        private bool _closed;
        public DailyJournalEditorWindow(AccountingWorkspaceService workspace, JObject existing)
        {
            InitializeComponent(); _workspace = workspace; _id = existing == null ? "" : (string)existing["id"] ?? "";
            Closed += (s, e) => { _closed = true; };
            txtTitle.Text = existing == null ? "إضافة تذكير يومية" : "تعديل تذكير يومية";
            txtName.Text = existing == null ? "" : (string)existing["name"] ?? "";
            txtAmount.Text = existing == null ? "" : MoneyMath.D(existing, "amount").ToString("0.####", CultureInfo.InvariantCulture);
            dpDate.SelectedDate = existing == null ? DateTime.Today : ParseStoredDate((string)existing["date"]);
            txtTime.Text = existing == null ? DateTime.Now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) : (string)existing["time"] ?? "";
            txtDetails.Text = existing == null ? "" : (string)existing["details"] ?? (string)existing["notes"] ?? "";
            PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape) { if (_saving) { e.Handled = true; return; } if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = false; Close(); }
                if (e.Key == Key.Enter && !txtDetails.IsKeyboardFocused) { Save_Click(FindName("btnSave") ?? sender, new RoutedEventArgs()); e.Handled = true; }
            };
        }
        private bool _saving;
        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_saving) return;
            _saving = true;
            var button = (sender as Button) ?? (FindName("btnSave") as Button);
            if (button != null) button.IsEnabled = false;
            try
            {
                double amount;
                if (!MoneyMath.TryParseDoubleInput(txtAmount.Text, out amount) || amount <= 0d || Double.IsNaN(amount) || Double.IsInfinity(amount) || amount > 1000000000000d)
                    throw new InvalidOperationException("أدخل مبلغاً رقمياً صحيحاً أكبر من صفر وضمن الحد المسموح.");
                if (dpDate.SelectedDate == null)
                    throw new InvalidOperationException("اختر تاريخ القيد من التقويم أولاً.");
                await _workspace.SaveDailyJournalEntryAsync(_id, txtName.Text, amount, SelectedDateText(), txtTime.Text.Trim(), txtDetails.Text);
                if (_closed || !IsLoaded) return;
                _saving = false;
                if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = true;
                else Close();
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.Report("تعذر حفظ قيد اليومية", ex, "تعذر حفظ قيد اليومية. لم يتغيّر أي شيء في بياناتك — جرّب مرة أخرى."); }
            finally { _saving = false; if (button != null) button.IsEnabled = true; }
        }
        /// <summary>تغيير التاريخ لا يحتاج خطوة إضافية؛ الزر «حفظ» يبقى هو الفاصل.</summary>
        private void Date_Changed(object sender, SelectionChangedEventArgs e)
        {
            // لا شيء: التاريخ يُقرأ عند الحفظ من التقويم مباشرة.
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e) { if (_saving) { e.Cancel = true; return; } base.OnClosing(e); }
        private void Cancel_Click(object sender, RoutedEventArgs e) { if (_saving) return; if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = false; Close(); }
    }
}
