using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public sealed class RecapSlide
    {
        public string Title, Body;
    }

    /// <summary>شرائح الملخص الذكي الأسبوعي والشهري.</summary>
    public sealed class SmartRecapWindow : Window
    {
        private readonly Func<bool, int, Tuple<string, List<RecapSlide>>> _load;
        private readonly TextBlock _period = new TextBlock { FontSize = 12, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _title = new TextBlock { FontSize = 20, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(242, 198, 109)), Margin = new Thickness(0, 14, 0, 12), TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _body = new TextBlock { FontSize = 16, LineHeight = 29, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _position = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0) };
        private List<RecapSlide> _slides = new List<RecapSlide>();
        private int _index, _back, _request;
        private bool _monthly;

        public SmartRecapWindow(Func<bool, int, Tuple<string, List<RecapSlide>>> load)
        {
            _load = load;
            Title = "الملخص الذكي"; Width = 520; Height = 640; MinWidth = 420; MinHeight = 420;
            MaxHeight = SystemParameters.WorkArea.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FlowDirection = FlowDirection.RightToLeft; Background = new SolidColorBrush(Color.FromRgb(255, 246, 214)); FontFamily = new FontFamily("Segoe UI");

            var root = new DockPanel { Margin = new Thickness(12) };
            var top = new WrapPanel();
            top.Children.Add(Make("أسبوعي", () => Load(false, 0)));
            top.Children.Add(Make("شهري", () => Load(true, 0)));
            top.Children.Add(Make("فترة أقدم", () => Load(_monthly, _back + 1)));
            top.Children.Add(Make("فترة أحدث", () => Load(_monthly, Math.Max(0, _back - 1))));
            DockPanel.SetDock(top, Dock.Top); root.Children.Add(top);

            var bottom = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
            bottom.Children.Add(Make("السابق", () => Show(_index - 1)));
            bottom.Children.Add(_position);
            bottom.Children.Add(Make("التالي", () => Show(_index + 1)));
            bottom.Children.Add(Make("نسخ الملخص", Copy));
            bottom.Children.Add(Make("معاينة PDF", Pdf));
            DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);

            var card = new StackPanel();
            card.Children.Add(_period); card.Children.Add(_title); card.Children.Add(_body);
            root.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(30, 42, 56)), CornerRadius = new CornerRadius(14),
                Padding = new Thickness(20), Margin = new Thickness(0, 10, 0, 10),
                Child = new ScrollViewer { Content = card, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
            });
            Content = root;
            Loaded += (s, e) => Load(false, 0);
        }

        private static Button Make(string text, Action click)
        {
            var button = new Button { Content = text, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(3), MinHeight = 30 };
            button.Click += (s, e) => click();
            return button;
        }

        private async void Load(bool monthly, int back)
        {
            var request = ++_request;
            _monthly = monthly; _back = back; _slides = new List<RecapSlide>();
            _period.Text = ""; _title.Text = "جارٍ التحميل…"; _body.Text = ""; _position.Text = "";
            try
            {
                var result = await Task.Run(() => _load(monthly, back));
                if (request != _request) return;
                _period.Text = result.Item1; _slides = result.Item2; Show(0);
            }
            catch (Exception ex)
            {
                if (request != _request) return;
                _title.Text = "تعذر إعداد الملخص";
                ErrorReporter.Report("الملخص الذكي", ex, "تعذر إعداد الملخص. لم يتغيّر أي شيء في بياناتك.");
            }
        }

        private void Show(int index)
        {
            if (_slides.Count == 0) return;
            _index = Math.Max(0, Math.Min(_slides.Count - 1, index));
            _title.Text = _slides[_index].Title; _body.Text = _slides[_index].Body;
            _position.Text = (_index + 1) + " / " + _slides.Count;
        }

        private void Pdf()
        {
            if (_slides.Count == 0) return;
            var headers = new List<string> { "القسم", "التفاصيل" };
            var rows = _slides.SelectMany(s => s.Body.Split('\n').Select(line => (IList<string>)new List<string> { s.Title, line })).ToList();
            var period = _period.Text;
            PdfDocumentPreviewWindow.ShowPreview(this, "الملخص الذكي", period, "محاسب الراشدي", headers, rows, "smart-recap.pdf",
                path => PdfExportService.ExportGridReport(path, "محاسب الراشدي", "", "", "الملخص الذكي", period, "", "", headers, rows, null), null);
        }

        private void Copy()
        {
            if (_slides.Count == 0) return;
            try { Clipboard.SetText(_period.Text + Environment.NewLine + String.Join(Environment.NewLine + Environment.NewLine, _slides.Select(x => x.Title + Environment.NewLine + x.Body))); }
            catch (Exception ex) { ErrorReporter.Report("الملخص الذكي", ex, "تعذر النسخ إلى الحافظة."); }
        }
    }
}
