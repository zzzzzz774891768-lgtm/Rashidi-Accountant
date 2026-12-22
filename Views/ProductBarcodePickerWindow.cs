using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>Explicit product choice for barcodes shared by multiple active products (Android parity).</summary>
    public sealed class ProductBarcodePickerWindow : Window
    {
        private sealed class Choice
        {
            public JObject Product { get; private set; }
            public string Display { get; private set; }
            public Choice(JObject product)
            {
                Product = product;
                var name = product == null || product["name"] == null ? "صنف" : product["name"].ToString();
                var code = product == null || product["code"] == null ? "" : product["code"].ToString();
                var barcode = product == null || product["barcode"] == null ? "" : product["barcode"].ToString();
                Display = name + (code.Length == 0 ? "" : "  •  الكود: " + code) + (barcode.Length == 0 ? "" : "  •  الباركود: " + barcode);
            }
        }

        private readonly ListBox _list;
        public JObject SelectedProduct { get; private set; }

        public ProductBarcodePickerWindow(string barcode, IEnumerable<JObject> products)
        {
            Title = "اختيار الصنف المطابق للباركود";
            Width = 520;
            Height = 390;
            MinWidth = 420;
            MinHeight = 300;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.CanResize;
            FlowDirection = FlowDirection.RightToLeft;

            var root = new DockPanel { Margin = new Thickness(12) };
            var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 9) };
            heading.Children.Add(new TextBlock { Text = "تطابق أكثر من صنف مع الرمز نفسه", FontSize = 16, FontWeight = FontWeights.Bold });
            heading.Children.Add(new TextBlock { Text = "الباركود / الكود: " + (barcode ?? ""), Margin = new Thickness(0, 4, 0, 0), Foreground = System.Windows.Media.Brushes.DimGray });
            DockPanel.SetDock(heading, Dock.Top);
            root.Children.Add(heading);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 9, 0, 0) };
            var choose = new Button { Content = "اختيار الصنف", MinWidth = 110, Padding = new Thickness(12, 6, 12, 6), IsDefault = true };
            choose.Click += (sender, args) => AcceptSelection();
            var cancel = new Button { Content = "إلغاء", MinWidth = 80, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(7, 0, 0, 0), IsCancel = true };
            buttons.Children.Add(choose); buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(buttons);

            _list = new ListBox { DisplayMemberPath = "Display", MinHeight = 150 };
            _list.ItemsSource = (products ?? Enumerable.Empty<JObject>()).Where(x => x != null).Select(x => new Choice(x)).ToList();
            _list.MouseDoubleClick += (sender, args) => AcceptSelection();
            _list.KeyDown += (sender, args) => { if (args.Key == System.Windows.Input.Key.Enter) { AcceptSelection(); args.Handled = true; } };
            if (_list.Items.Count > 0) _list.SelectedIndex = 0;
            root.Children.Add(_list);
            Content = root;
        }

        private void AcceptSelection()
        {
            var choice = _list.SelectedItem as Choice;
            if (choice == null) return;
            SelectedProduct = choice.Product;
            DialogResult = true;
        }
    }
}
