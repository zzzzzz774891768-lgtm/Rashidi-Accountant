using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class SettingsView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return null; } }
        public Action<string> SectionSelected;
        public event EventHandler SaveRequested;
        public event EventHandler PinRequested;
        public event EventHandler LockRequested;
        public string StoreName { get { return txtSettingsStoreName.Text; } }
        public string OwnerName { get { return txtSettingsOwnerName.Text; } }
        public string Currency { get { return txtSettingsCurrency.Text; } }
        public string TaxRate { get { return txtSettingsTaxRate.Text; } }
        public bool TaxEnabled { get { return chkSettingsTax.IsChecked == true; } }
        public bool TaxInclusive { get { return chkTaxInclusive.IsChecked == true; } }
        public bool DarkTheme { get { return chkDarkTheme.IsChecked == true; } }
        public void SetDarkTheme(bool value) { chkDarkTheme.IsChecked = value; }
        public void SetStoreValues(string name, string owner, string currency, bool tax, string rate, bool inclusive) { txtSettingsStoreName.Text = name ?? ""; txtSettingsOwnerName.Text = owner ?? ""; txtSettingsCurrency.Text = String.IsNullOrWhiteSpace(currency) ? "YER" : currency; chkSettingsTax.IsChecked = tax; txtSettingsTaxRate.Text = rate ?? "0"; chkTaxInclusive.IsChecked = inclusive; }
        public void SetStatus(string message) { txtSettingsStatus.Text = message ?? ""; }
        public void ShowSectionNotice(string section)
        {
            var key = section ?? "personal";
            switch (key)
            {
                case "personal": txtSettingsSectionDescription.Text = "بيانات المحل والعملة والضريبة؛ هذه الحقول هي الجزء المحفوظ حالياً."; break;
                case "language": txtSettingsSectionDescription.Text = "تبديل الوضع الليلي/النهاري محفوظ محلياً. اختيار اللغة والوضع المضغوط وحجم الخط لم تُنقل بعد."; break;
                case "security": txtSettingsSectionDescription.Text = "تعيين أو تغيير PIN محلياً، مع قفل فوري بعد التفعيل. قفل صفحات الإعدادات الحساسة وصلاحيات كلمة المرور السحابية غير منقولين."; break;
                case "printing": txtSettingsSectionDescription.Text = "صفحة الطباعة ظاهرة؛ ترويسات القوالب وأحجام A4 و80mm و58mm لم تُنقل بالكامل."; break;
                case "ai_assistant": txtSettingsSectionDescription.Text = "واجهة المساعد لا تتصل حالياً بأي مزود. إعداد المفاتيح والنماذج واختبار الاتصال غير متاح."; break;
                case "daily_closing_settings": txtSettingsSectionDescription.Text = "سياسة الإقفال اليومي والسنوي والترحيل السنوي لم تُنقل إلى إعدادات Windows بعد."; break;
                default: txtSettingsSectionDescription.Text = "القسم محدد، لكن حقوله ومحرك الحفظ الخاص به لم يُنقلا بعد من Android؛ لم تُحفظ أي تغييرات خاصة بهذا القسم."; break;
            }
        }
        private void Section_Click(object sender, RoutedEventArgs e)
        {
            var b = sender as Button;
            if (b != null && b.Tag != null)
            {
                txtSettingsPageTitle.Text = b.Content.ToString();
                ShowSectionNotice(b.Tag.ToString());
                SectionSelected?.Invoke(b.Tag.ToString());
            }
        }
        private void Save_Click(object sender, RoutedEventArgs e) { SaveRequested?.Invoke(this, EventArgs.Empty); }
        private void Pin_Click(object sender, RoutedEventArgs e) { PinRequested?.Invoke(this, EventArgs.Empty); }
        private void Lock_Click(object sender, RoutedEventArgs e) { LockRequested?.Invoke(this, EventArgs.Empty); }

        public SettingsView() { InitializeComponent(); ShowSectionNotice("personal"); }
    }
}
