using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>
    /// نافذة إضافة/تعديل نقطة وصول (APN) يدوياً: الاسم وAPN مطلوبان وبقية الحقول
    /// اختيارية. تُرجع المدخلات عبر خاصية <see cref="Entry"/> دون أي تنفيذ على الهاتف؛
    /// التنفيذ يتم في الخدمة بعد التأكيد.
    /// </summary>
    public sealed class ApnEditorWindow : Window
    {
        private readonly TextBox _name = new TextBox();
        private readonly TextBox _apn = new TextBox();
        private readonly TextBox _user = new TextBox();
        private readonly TextBox _password = new TextBox();
        private readonly TextBox _type = new TextBox();
        private readonly TextBox _mmsc = new TextBox();
        private readonly TextBox _mmsProxy = new TextBox();
        private readonly TextBox _mmsPort = new TextBox();
        private readonly TextBox _mcc = new TextBox();
        private readonly TextBox _mnc = new TextBox();

        /// <summary>النقطة المُدخلة (تُنسخ من النموذج المعدّل عند الحفظ مع الحفاظ على المعرّف).</summary>
        public PhoneApnEntry Entry { get; private set; }

        public ApnEditorWindow(PhoneApnEntry existing)
        {
            Title = existing == null ? "إضافة نقطة وصول (APN)" : "تعديل نقطة وصول (APN) #" + existing.Id;
            Width = 560;
            Height = 660;
            MinWidth = 460;
            MinHeight = 520;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FlowDirection = FlowDirection.RightToLeft;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 13;
            ResizeMode = ResizeMode.CanResize;
            var background = TryFindBrush("AppBackgroundBrush", Color.FromRgb(0xF7, 0xF3, 0xEA));
            Background = background;

            var root = new DockPanel { Margin = new Thickness(14) };
            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            header.Children.Add(new TextBlock
            {
                Text = existing == null ? "إضافة نقطة وصول جديدة" : "تعديل بيانات النقطة",
                FontSize = 20,
                FontWeight = FontWeights.Bold,
                Foreground = TryFindBrush("AppPrimaryBrush", Color.FromRgb(0x1C, 0x24, 0x30))
            });
            header.Children.Add(new TextBlock
            {
                Text = "الاسم وAPN مطلوبان. البقية اختيارية حسب ما يحدده المزود. لن يُحفظ شيء قبل موافقتك على شاشة التأكيد.",
                Foreground = TryFindBrush("AppMutedBrush", Color.FromRgb(0x6B, 0x78, 0x85)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            });
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var form = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var rows = new[]
            {
                new { Label = "اسم الشبكة (مطلوب)", Box = _name, Hint = "مثال: Yemen Mobile" },
                new { Label = "APN (مطلوب)", Box = _apn, Hint = "مثال: ymdata" },
                new { Label = "اسم المستخدم", Box = _user, Hint = "إن طلبه المزود" },
                new { Label = "كلمة المرور", Box = _password, Hint = "إن طلبه المزود" },
                new { Label = "النوع (type)", Box = _type, Hint = "default / default,supl ..." },
                new { Label = "رابط MMS", Box = _mmsc, Hint = "اختياري" },
                new { Label = "بروكسي MMS", Box = _mmsProxy, Hint = "اختياري" },
                new { Label = "منفذ MMS", Box = _mmsPort, Hint = "اختياري" },
                new { Label = "MCC للشريحة", Box = _mcc, Hint = "3 أرقام. مطلوب عند وجود شريحتين برمزي مشغّل مختلفين" },
                new { Label = "MNC للشريحة", Box = _mnc, Hint = "رقمان أو ثلاثة. مطلوب عند وجود شريحتين برمزي مشغّل مختلفين" }
            };
            for (var i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                Grid.SetRow(row.Box, i);
                Grid.SetColumn(row.Box, 1);
                var label = new TextBlock
                {
                    Text = row.Label,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 6, 10, 6),
                    Foreground = TryFindBrush("AppPrimaryBrush", Color.FromRgb(0x1C, 0x24, 0x30))
                };
                Grid.SetRow(label, i);
                Grid.SetColumn(label, 0);
                row.Box.MinHeight = 32;
                row.Box.Padding = new Thickness(8, 5, 8, 5);
                row.Box.ToolTip = row.Hint;
                form.Children.Add(label);
                form.Children.Add(row.Box);
                form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            if (existing != null)
            {
                _name.Text = existing.Name ?? String.Empty;
                _apn.Text = existing.Apn ?? String.Empty;
                _user.Text = existing.User ?? String.Empty;
                _password.Text = existing.Password ?? String.Empty;
                _type.Text = existing.Type ?? String.Empty;
                _mmsc.Text = existing.Mmsc ?? String.Empty;
                _mmsProxy.Text = existing.MmsProxy ?? String.Empty;
                _mmsPort.Text = existing.MmsPort ?? String.Empty;
                _mcc.Text = existing.Mcc ?? String.Empty;
                _mnc.Text = existing.Mnc ?? String.Empty;
            }
            else
            {
                _type.Text = "default";
            }
            var formHost = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = form, MaxHeight = 470 };
            root.Children.Add(formHost);

            var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var cancel = new Button
            {
                Content = "إلغاء",
                Padding = new Thickness(14, 7, 14, 7),
                Margin = new Thickness(6, 0, 0, 0),
                MinHeight = 34
            };
            cancel.Click += delegate { DialogResult = false; };
            var save = new Button
            {
                Content = existing == null ? "إضافة وتفعيل" : "حفظ التعديلات",
                Padding = new Thickness(16, 7, 16, 7),
                MinHeight = 34,
                FontWeight = FontWeights.SemiBold,
                Background = TryFindBrush("AppAccentBrush", Color.FromRgb(0xD6, 0xA2, 0x2A)),
                Foreground = TryFindBrush("AppPrimaryBrush", Color.FromRgb(0x1C, 0x24, 0x30))
            };
            save.Click += delegate { Accept(existing); };
            footer.Children.Add(save);
            footer.Children.Add(cancel);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            Content = root;
            Loaded += delegate { _name.Focus(); };
        }

        private void Accept(PhoneApnEntry existing)
        {
            var name = (_name.Text ?? String.Empty).Trim();
            var apn = (_apn.Text ?? String.Empty).Trim();
            if (name.Length == 0 || apn.Length == 0)
            {
                MessageBox.Show(this, "أدخل اسم الشبكة وAPN على الأقل.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var mcc = (_mcc.Text ?? String.Empty).Trim();
            var mnc = (_mnc.Text ?? String.Empty).Trim();
            if ((!String.IsNullOrWhiteSpace(mcc) && !System.Text.RegularExpressions.Regex.IsMatch(mcc, @"^\d{3}$")) ||
                (!String.IsNullOrWhiteSpace(mnc) && !System.Text.RegularExpressions.Regex.IsMatch(mnc, @"^\d{2,3}$")) ||
                (String.IsNullOrWhiteSpace(mcc) != String.IsNullOrWhiteSpace(mnc)))
            {
                MessageBox.Show(this, "MCC يجب أن يكون 3 أرقام وMNC رقمين أو ثلاثة، ويجب إدخالهما معاً.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            Entry = new PhoneApnEntry
            {
                Id = existing == null ? 0 : existing.Id,
                IsCurrent = existing != null && existing.IsCurrent,
                Name = name,
                Apn = apn,
                User = (_user.Text ?? String.Empty).Trim(),
                Password = (_password.Text ?? String.Empty).Trim(),
                Type = (_type.Text ?? String.Empty).Trim(),
                Mmsc = (_mmsc.Text ?? String.Empty).Trim(),
                MmsProxy = (_mmsProxy.Text ?? String.Empty).Trim(),
                MmsPort = (_mmsPort.Text ?? String.Empty).Trim(),
                Numeric = existing == null ? String.Empty : existing.Numeric,
                Mcc = mcc.Length > 0 ? mcc : (existing == null ? String.Empty : existing.Mcc),
                Mnc = mnc.Length > 0 ? mnc : (existing == null ? String.Empty : existing.Mnc)
            };
            DialogResult = true;
        }

        private static Brush TryFindBrush(string key, Color fallback)
        {
            var app = Application.Current;
            if (app != null)
            {
                var brush = app.TryFindResource(key) as Brush;
                if (brush != null) return brush;
            }
            return new SolidColorBrush(fallback);
        }
    }
}
