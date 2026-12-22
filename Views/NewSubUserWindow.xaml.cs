using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using Rashidi.Accountant.Windows.Models;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class NewSubUserWindow : Window
    {
        public string UserName { get; private set; }
        public string Email { get; private set; }
        public string Password { get; private set; }
        public string RoleLabel { get; private set; }
        public IDictionary<string, bool> Permissions { get; private set; }
        public NewSubUserWindow()
        {
            InitializeComponent();
            cmbRole.SelectedIndex = 0;
        }
        private string SelectedRole()
        {
            var item = cmbRole.SelectedItem as ComboBoxItem;
            return item == null ? "مستخدم مخصص" : Convert.ToString(item.Content);
        }
        private void Role_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (txtPresetInfo == null) return;
            var role = SelectedRole();
            var map = GranularPermissionCatalog.RolePreset(role);
            var count = 0; foreach (var pair in map) if (pair.Value) count++;
            txtPresetInfo.Text = role == "مستخدم مخصص" ? "سيبدأ المستخدم بلا صلاحيات. افتح نافذة الصلاحيات بعد الإنشاء وحدد ما تسمح به." : "قالب " + role + " يمنح " + count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " صلاحية من أصل " + GranularPermissionCatalog.All.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + ". يمكنك مراجعتها وتعديلها بعد الإنشاء.";
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(txtName.Text)) throw new InvalidOperationException("اسم المستخدم مطلوب.");
                if (String.IsNullOrWhiteSpace(txtEmail.Text) || !txtEmail.Text.Contains("@")) throw new InvalidOperationException("أدخل بريداً إلكترونياً صحيحاً.");
                if (String.IsNullOrWhiteSpace(txtPassword.Password) || txtPassword.Password.Length < 6) throw new InvalidOperationException("كلمة المرور يجب ألا تقل عن 6 أحرف.");
                UserName = txtName.Text.Trim(); Email = txtEmail.Text.Trim().ToLowerInvariant(); Password = txtPassword.Password; RoleLabel = SelectedRole();
                Permissions = GranularPermissionCatalog.RolePreset(RoleLabel);
                DialogResult = true;
            }
            catch (InvalidOperationException ex) { txtError.Text = Rashidi.Accountant.Windows.Services.ErrorReporter.SafeMessage(ex, "تحقّق من صحة البيانات المدخلة."); }
            catch (Exception ex) { txtError.Text = "تعذّر حفظ البيانات: تحقّق من الحقول المطلوبة ثم حاول مرة أخرى."; Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("حفظ بيانات", ex, txtError.Text); }
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
    }
}
