using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Rashidi.Accountant.Windows.Views
{
    public sealed class AccountProfileWindow : Window
    {
        private readonly TextBox _name;
        private readonly TextBlock _email;
        private readonly PasswordBox _currentPassword;
        private readonly PasswordBox _newPassword;
        private readonly PasswordBox _confirmPassword;
        private readonly TextBlock _status;
        public string DisplayName { get { return (_name.Text ?? String.Empty).Trim(); } }
        public string CurrentPassword { get { return _currentPassword.Password ?? String.Empty; } }
        public string NewPassword { get { return _newPassword.Password ?? String.Empty; } }

        public AccountProfileWindow(string displayName, string email)
        {
            Title = "الحساب والملف الشخصي"; Width = 580; Height = 560; MinWidth = 500; MinHeight = 460;
            WindowStartupLocation = WindowStartupLocation.CenterOwner; FlowDirection = FlowDirection.RightToLeft;
            Background = Brush("#F1F5F9"); FontFamily = new FontFamily("Segoe UI");
            var root = new Grid { Margin = new Thickness(18) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var header = new StackPanel { Margin = new Thickness(2, 0, 2, 14) };
            header.Children.Add(new TextBlock { Text = "الحساب والملف الشخصي", FontSize = 22, FontWeight = FontWeights.Bold, Foreground = Brush("#142B45") });
            header.Children.Add(new TextBlock { Text = "تحديث اسم العرض أو كلمة مرور تسجيل الدخول للحساب السحابي.", FontSize = 12, Foreground = Brush("#64748B"), Margin = new Thickness(0, 4, 0, 0) });
            root.Children.Add(header);

            var body = new StackPanel(); Grid.SetRow(body, 1); root.Children.Add(body);
            AddLabel(body, "البريد الإلكتروني");
            _email = new TextBlock { Text = email ?? "", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Brush("#334155"), Background = Brush("#E2E8F0"), Padding = new Thickness(11), TextWrapping = TextWrapping.Wrap };
            body.Children.Add(_email);
            AddLabel(body, "اسم العرض"); _name = AddTextBox(body, displayName);
            AddLabel(body, "كلمة المرور الحالية للتحقق من الهوية"); _currentPassword = AddPassword(body);
            AddLabel(body, "كلمة المرور الجديدة (اتركها فارغة إذا كنت تريد تغيير الاسم فقط)"); _newPassword = AddPassword(body);
            AddLabel(body, "تأكيد كلمة المرور الجديدة"); _confirmPassword = AddPassword(body);
            _status = new TextBlock { Text = "سيُطلب تسجيل الدخول الحالي مرة أخرى قبل تعديل بيانات الحساب.", Foreground = Brush("#64748B"), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 12, 3, 4) };
            body.Children.Add(_status);

            var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) };
            var save = new Button { Content = "حفظ بيانات الحساب", MinWidth = 145, Padding = new Thickness(14, 9, 14, 9), Margin = new Thickness(3), Background = Brush("#F2B544"), Foreground = Brush("#142B45"), FontWeight = FontWeights.Bold };
            save.Click += Save_Click; footer.Children.Add(save);
            var cancel = new Button { Content = "إلغاء", MinWidth = 80, Padding = new Thickness(14, 9, 14, 9), Margin = new Thickness(3), Background = Brush("#E2E8F0"), Foreground = Brush("#142B45") };
            cancel.Click += (s, e) => { DialogResult = false; }; footer.Children.Add(cancel);
            Grid.SetRow(footer, 2); root.Children.Add(footer); Content = root;
        }

        private static void AddLabel(Panel panel, string text)
        {
            panel.Children.Add(new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brush("#334155"), Margin = new Thickness(2, 10, 2, 3) });
        }
        private static TextBox AddTextBox(Panel panel, string value)
        {
            var box = new TextBox { Text = value ?? "", MinHeight = 38, FontSize = 14, Padding = new Thickness(10, 7, 10, 7), BorderBrush = Brush("#CBD5E1") };
            panel.Children.Add(box); return box;
        }
        private static PasswordBox AddPassword(Panel panel)
        {
            var box = new PasswordBox { MinHeight = 38, FontSize = 14, Padding = new Thickness(10, 7, 10, 7), BorderBrush = Brush("#CBD5E1") };
            panel.Children.Add(box); return box;
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (DisplayName.Length == 0) { _status.Text = "اسم العرض مطلوب."; return; }
            if (CurrentPassword.Length < 6) { _status.Text = "أدخل كلمة المرور الحالية للتحقق من الحساب."; return; }
            if (NewPassword.Length > 0 && NewPassword.Length < 6) { _status.Text = "كلمة المرور الجديدة يجب ألا تقل عن 6 أحرف."; return; }
            if (NewPassword != _confirmPassword.Password) { _status.Text = "تأكيد كلمة المرور الجديدة غير مطابق."; return; }
            DialogResult = true;
        }
        private static SolidColorBrush Brush(string value) { return (SolidColorBrush)new BrushConverter().ConvertFromString(value); }
    }
}
