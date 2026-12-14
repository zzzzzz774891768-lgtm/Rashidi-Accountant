using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>
    /// نافذة اختيار تطبيق من قائمة تطبيقات الهاتف المثبّتة: بحث فوري واختيار بالضغط
    /// المزدوج أو بزر «اختيار». تعرض اسم التطبيق واسم الحزمة معاً.
    /// </summary>
    public sealed class AppPickerWindow : Window
    {
        private readonly List<string> _all = new List<string>();
        private readonly ListBox _list = new ListBox();
        private readonly TextBox _search = new TextBox();
        private readonly TextBlock _count = new TextBlock();
        private readonly Button _choose = new Button();
        private readonly string _countPrefix;
        private readonly string _emptyText;
        private readonly string _notChosenMessage;

        public string SelectedPackage { get; private set; }

        /// <summary>
        /// نافذة اختيار من قائمة (تطبيقات أو نقاط وصول APN). النصوص قابلة للتخصيص
        /// عبر المعاملات الاختيارية؛ القيم الافتراضية تحافظ على سلوك نافذة التطبيقات.
        /// </summary>
        public AppPickerWindow(IEnumerable<string> packages, string initialFilter,
            string windowTitle = "اختيار تطبيق من الهاتف",
            string headingText = "اختر التطبيق",
            string hintText = "اكتب جزءاً من اسم التطبيق أو اسم الحزمة للبحث، ثم اختر التطبيق واضغط «اختيار».",
            string chooseText = "اختيار التطبيق",
            string countPrefix = "عدد التطبيقات: ",
            string emptyText = "لا توجد تطبيقات للعرض.",
            string notChosenMessage = "اختر تطبيقاً من القائمة أولاً.")
        {
            Title = windowTitle;
            Width = 560;
            Height = 620;
            MinWidth = 420;
            MinHeight = 460;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FlowDirection = FlowDirection.RightToLeft;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 13;
            ResizeMode = ResizeMode.CanResize;
            var background = TryFindBrush("AppBackgroundBrush", Color.FromRgb(0xF7, 0xF3, 0xEA));
            Background = background;

            if (packages != null)
            {
                foreach (var item in packages)
                {
                    if (!String.IsNullOrWhiteSpace(item)) _all.Add(item.Trim());
                }
            }
            _all.Sort(StringComparer.OrdinalIgnoreCase);

            var root = new DockPanel { Margin = new Thickness(14) };
            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            header.Children.Add(new TextBlock
            {
                Text = headingText,
                FontSize = 20,
                FontWeight = FontWeights.Bold,
                Foreground = TryFindBrush("AppPrimaryBrush", Color.FromRgb(0x1C, 0x24, 0x30))
            });
            header.Children.Add(new TextBlock
            {
                Text = hintText,
                Foreground = TryFindBrush("AppMutedBrush", Color.FromRgb(0x6B, 0x78, 0x85)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            });
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var searchPanel = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var searchLabel = new TextBlock
            {
                Text = "بحث",
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 8, 0),
                Foreground = TryFindBrush("AppPrimaryBrush", Color.FromRgb(0x1C, 0x24, 0x30))
            };
            DockPanel.SetDock(searchLabel, Dock.Right);
            searchPanel.Children.Add(searchLabel);
            _search.MinHeight = 34;
            _search.Padding = new Thickness(8, 6, 8, 6);
            _search.TextChanged += delegate { ApplyFilter(); };
            searchPanel.Children.Add(_search);
            DockPanel.SetDock(searchPanel, Dock.Top);
            root.Children.Add(searchPanel);

            var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var close = new Button { Content = "إلغاء", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(6, 0, 0, 0), MinHeight = 34 };
            close.Click += delegate { DialogResult = false; };
            _choose.Content = chooseText;
            _choose.Padding = new Thickness(16, 7, 16, 7);
            _choose.MinHeight = 34;
            _choose.FontWeight = FontWeights.SemiBold;
            _choose.Background = TryFindBrush("AppAccentBrush", Color.FromRgb(0xD6, 0xA2, 0x2A));
            _choose.Foreground = TryFindBrush("AppPrimaryBrush", Color.FromRgb(0x1C, 0x24, 0x30));
            _choose.Click += delegate { AcceptSelection(); };
            _countPrefix = countPrefix;
            _emptyText = emptyText;
            _notChosenMessage = notChosenMessage;
            _count.VerticalAlignment = VerticalAlignment.Center;
            _count.Foreground = TryFindBrush("AppMutedBrush", Color.FromRgb(0x6B, 0x78, 0x85));
            _count.Margin = new Thickness(0, 0, 0, 0);
            footer.Children.Add(_choose);
            footer.Children.Add(close);
            footer.Children.Add(_count);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            var host = new Border
            {
                Background = TryFindBrush("AppSurfaceBrush", Colors.White),
                BorderBrush = TryFindBrush("AppBorderBrush", Color.FromRgb(0xE6, 0xDC, 0xC8)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(4)
            };
            _list.BorderThickness = new Thickness(0);
            _list.FontSize = 13;
            _list.MouseDoubleClick += delegate { AcceptSelection(); };
            _list.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) AcceptSelection();
            };
            host.Child = _list;
            root.Children.Add(host);

            Content = root;
            Loaded += delegate
            {
                if (!String.IsNullOrWhiteSpace(initialFilter))
                {
                    var needle = initialFilter.Trim();
                    var match = _all.FirstOrDefault(x => x.Equals(needle, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                    {
                        _search.Text = match;
                    }
                }
                ApplyFilter();
                _search.Focus();
                _search.SelectAll();
            };
        }

        private Brush TryFindBrush(string key, Color fallback)
        {
            var app = Application.Current;
            if (app != null)
            {
                var brush = app.TryFindResource(key) as Brush;
                if (brush != null) return brush;
            }
            return new SolidColorBrush(fallback);
        }

        private void ApplyFilter()
        {
            var needle = (_search.Text ?? String.Empty).Trim();
            _list.Items.Clear();
            var shown = 0;
            foreach (var item in _all)
            {
                if (needle.Length == 0 || item.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _list.Items.Add(item);
                    shown++;
                }
            }
            if (shown == 0 && needle.Length == 0)
            {
                _list.Items.Add(_emptyText);
            }
            _count.Text = _countPrefix + shown.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private void AcceptSelection()
        {
            var chosen = _list.SelectedItem as string;
            if (String.IsNullOrWhiteSpace(chosen) || chosen == _emptyText)
            {
                MessageBox.Show(this, _notChosenMessage, Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var parts = chosen.Split(new[] { "  |  " }, StringSplitOptions.None);
            SelectedPackage = parts.Length > 1 ? parts[parts.Length - 1].Trim() : chosen.Trim();
            DialogResult = true;
        }
    }
}
