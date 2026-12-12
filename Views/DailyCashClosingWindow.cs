using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>Live cash-count dialog for posting a daily cashbox closing.</summary>
    public sealed class DailyCashClosingWindow : Window
    {
        private readonly TextBox _actual;
        private readonly TextBox _notes;
        private readonly TextBlock _difference;
        private readonly double _book;
        public double ActualBalance { get; private set; }
        public string Notes { get { return _notes.Text; } }

        public DailyCashClosingWindow(JObject preview)
        {
            if (preview == null) throw new ArgumentNullException("preview");
            _book = MoneyMath.D(preview, "bookBalance");
            Title = "إغلاق اليومية وجرد الصندوق";
            Width = 760; Height = 720; MinWidth = 620; MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FlowDirection = FlowDirection.RightToLeft; FontFamily = new FontFamily("Segoe UI");
            Background = new SolidColorBrush(Color.FromRgb(244, 246, 249));
            ResizeMode = ResizeMode.CanResize;
            var root = new DockPanel { Margin = new Thickness(18), LastChildFill = true };
            var heading = new TextBlock { Text = "إغلاق يوم " + S(preview, "date"), FontSize = 22, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(30, 64, 175)), Margin = new Thickness(0, 0, 0, 14) };
            DockPanel.SetDock(heading, Dock.Top); root.Children.Add(heading);
            var footer = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
            _difference = new TextBlock { FontSize = 17, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 8, 0, 8), TextWrapping = TextWrapping.Wrap };
            footer.Children.Add(_difference);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
            var save = new Button { Content = "اعتماد الإغلاق", Padding = new Thickness(16, 9, 16, 9), Margin = new Thickness(3), Background = new SolidColorBrush(Color.FromRgb(30, 64, 175)), Foreground = Brushes.White, FontWeight = FontWeights.Bold, IsDefault = true };
            save.Click += Save_Click;
            var cancel = new Button { Content = "إلغاء", Padding = new Thickness(16, 9, 16, 9), Margin = new Thickness(3), IsCancel = true };
            buttons.Children.Add(save); buttons.Children.Add(cancel); footer.Children.Add(buttons);
            DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
            var body = new StackPanel();
            body.Children.Add(Field("الصندوق", S(preview, "cashboxName")));
            body.Children.Add(Field("الرصيد الافتتاحي قبل هذا اليوم", F(MoneyMath.D(preview, "openingCashBalance"))));
            body.Children.Add(Field("عدد الحركات المالية في اليوم", MoneyMath.D(preview, "dayTransactionCount").ToString("N0", CultureInfo.InvariantCulture)));
            body.Children.Add(Field("إجمالي المقبوضات في اليوم", F(MoneyMath.D(preview, "totalReceipts"))));
            body.Children.Add(Field("إجمالي المدفوعات في اليوم", F(MoneyMath.D(preview, "totalPayments"))));
            body.Children.Add(Field("صافي حركة الصندوق اليوم", F(MoneyMath.D(preview, "totalReceipts") - MoneyMath.D(preview, "totalPayments"))));
            body.Children.Add(Field("الرصيد الدفتري المفترض", F(_book)));
            body.Children.Add(new TextBlock { Text = "الجرد الفعلي للنقد في الصندوق", FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 12, 2, 4), Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)) });
            _actual = new TextBox { Text = F(_book), FontSize = 19, Padding = new Thickness(10), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184)), BorderThickness = new Thickness(1) };
            _actual.TextChanged += (s, e) => UpdateDifference(); body.Children.Add(_actual);
            body.Children.Add(new TextBlock { Text = "ملاحظات الإغلاق (اختياري)", FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 12, 2, 4) });
            _notes = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 75, Padding = new Thickness(8), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            body.Children.Add(_notes);
            body.Children.Add(new TextBlock { Text = "أساس المطابقة: الرصيد الافتتاحي + صافي حركات الصندوق الفعلية حتى نهاية اليوم. لا تُدرج هذه الشاشة قيماً تقديرية لمبيعات أو مصروفات منفصلة ما لم تكن موجودة في قيود الصندوق؛ ويظل الرصيد الدفتري مرتبطاً بدفتر الأستاذ. عند وجود زيادة أو عجز، يُنشأ قيد مزدوج متوازن بين الصندوق وحساب تسوية الإغلاق اليومي 3105 وفق إعدادات المتجر.", TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)), Margin = new Thickness(2, 12, 2, 0) });
            root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Content = root;
            UpdateDifference();
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            double parsed;
            if (!MoneyMath.TryParseDoubleInput(_actual.Text, out parsed) || parsed < 0 || Double.IsNaN(parsed) || Double.IsInfinity(parsed))
            {
                MessageBox.Show("أدخل قيمة صحيحة للجرد الفعلي، ولا يجوز أن تكون سالبة.", "قيمة الجرد غير صحيحة", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            ActualBalance = (double)MoneyMath.Round((decimal)parsed);
            DialogResult = true;
        }

        private void UpdateDifference()
        {
            double actual;
            if (!MoneyMath.TryParseDoubleInput(_actual.Text, out actual))
            {
                _difference.Text = "أدخل قيمة الجرد الفعلي لحساب العجز أو الزيادة.";
                _difference.Foreground = Brushes.DarkOrange;
                return;
            }
            var delta = (double)MoneyMath.Round((decimal)(actual - _book));
            _difference.Text = Math.Abs(delta) < 0.005d ? "لا يوجد فرق بين الجرد الفعلي والرصيد الدفتري." : delta > 0 ? "زيادة في الصندوق: " + F(delta) : "عجز في الصندوق: " + F(Math.Abs(delta));
            _difference.Foreground = Math.Abs(delta) < 0.005d ? Brushes.SeaGreen : delta > 0 ? Brushes.SeaGreen : Brushes.Firebrick;
        }

        private static Border Field(string label, string value)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = label, Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)), FontSize = 12 });
            stack.Children.Add(new TextBlock { Text = value, Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)), FontWeight = FontWeights.SemiBold, FontSize = 16, Margin = new Thickness(0, 2, 0, 0) });
            return new Border { Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Padding = new Thickness(10), Margin = new Thickness(0, 3, 0, 3), Child = stack };
        }
        private static string S(JObject o, string key) { return o == null || o[key] == null ? String.Empty : o[key].ToString(); }
        private static string F(double value) { return value.ToString("N2", CultureInfo.InvariantCulture); }
    }
}
