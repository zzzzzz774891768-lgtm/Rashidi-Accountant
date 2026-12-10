using System;
using System.Windows;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class OwnerSecurityWindow : Window
    {
        public string Password { get { return txtPassword.Password; } }
        public string Confirmation { get { return txtPhrase.Text; } }
        private readonly string _expected;
        public OwnerSecurityWindow(bool isDelete)
        {
            InitializeComponent();
            _expected = isDelete ? "حذف الحساب نهائياً" : "مسح الكل";
            txtTitle.Text = isDelete ? "حذف حساب المالك والغرفة نهائياً" : "مسح بيانات الغرفة السحابية";
            txtWarning.Text = isDelete
                ? "تحذير نهائي: سيتم وضع حارس حذف الغرفة، ثم حذف دليل المستخدم والغرفة السحابية، ثم حذف حساب Firebase Authentication. لا يمكن التراجع عن هذه العملية."
                : "تحذير: سيتم مسح مجموعات البيانات المحاسبية المحددة من Firebase دفعة ذرية وتحديث wipeEpoch. لن تُمسح إعدادات store أو المستخدمون أو الأجهزة. لا يمكن التراجع عن هذه العملية.\n\nلن يُنفذ المسح إن لم تنجح إعادة المصادقة أو التحقق من ختم المسح.";
            txtPhraseLabel.Text = "اكتب عبارة التأكيد تماماً";
            txtRequiredPhrase.Text = "العبارة المطلوبة: " + _expected;
        }
        private void Confirm_Click(object sender, RoutedEventArgs e)
        {
            if (String.IsNullOrWhiteSpace(txtPassword.Password)) { MessageBox.Show("كلمة المرور مطلوبة."); return; }
            if (!String.Equals(txtPhrase.Text, _expected, StringComparison.Ordinal)) { MessageBox.Show("عبارة التأكيد غير مطابقة."); return; }
            DialogResult = true;
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
    }
}
