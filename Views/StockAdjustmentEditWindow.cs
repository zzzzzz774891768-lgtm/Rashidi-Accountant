using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>
    /// تعديل تسوية محفوظة بقيد تصحيح: السجل الأصلي لا يُمس، ويُرحّل الفرق فقط
    /// إلى رصيد اليوم عبر نفس محرك التسوية (مخزون + قيد محاسبي + حركة + مزامنة).
    /// </summary>
    public sealed class StockAdjustmentEditWindow : Window
    {
        private const string CorrectionPrefix = "تصحيح تسوية #";

        private readonly AccountingWorkspaceService _workspace;
        private readonly bool _canManageAccounts;
        private readonly string _userName;
        private readonly List<Line> _lines = new List<Line>();
        private readonly Button _save;
        private string _warehouseId = "WH-MAIN";
        private string _tag = String.Empty;
        private bool _saving;

        private sealed class Line
        {
            public string ProductId;
            public string Name;
            public double OldQty;
            public double RecordedQty;
            public double UnitCost;
            public TextBox Input;
        }

        public StockAdjustmentEditWindow(AccountingWorkspaceService workspace, string adjustmentId,
            bool canManageAccounts, string userName)
        {
            _workspace = workspace ?? throw new ArgumentNullException("workspace");
            _canManageAccounts = canManageAccounts;
            _userName = userName ?? String.Empty;

            Title = "تعديل التسوية المخزنية";
            Width = 620; Height = 560; MinWidth = 520; MinHeight = 420;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FlowDirection = FlowDirection.RightToLeft;

            var all = workspace.ReadCollection("stockAdjustments").Where(a => !MoneyMath.B(a, "isDeleted")).ToList();
            var selected = all.FirstOrDefault(a => S(a, "id") == adjustmentId);
            if (selected == null) throw new InvalidOperationException("التسوية المحددة غير موجودة.");
            if (S(selected, "reason").StartsWith(CorrectionPrefix, StringComparison.Ordinal))
                throw new InvalidOperationException("هذا سطر تصحيح. حدد سطراً من التسوية الأصلية لتعديلها.");

            var key = OperationKey(selected);
            _tag = CorrectionPrefix + (key.Length > 8 ? key.Substring(key.Length - 8) : key);
            _warehouseId = String.IsNullOrWhiteSpace(S(selected, "warehouseId")) ? "WH-MAIN" : S(selected, "warehouseId");

            var corrections = all.Where(a => S(a, "warehouseId") == _warehouseId && S(a, "reason") == _tag).ToList();
            var list = new StackPanel();
            foreach (var group in all.Where(a => OperationKey(a) == key).GroupBy(a => S(a, "productId")))
            {
                var first = group.First();
                var effectiveDiff = group.Sum(a => MoneyMath.D(a, "diffQty")) +
                    corrections.Where(a => S(a, "productId") == group.Key).Sum(a => MoneyMath.D(a, "diffQty"));
                var line = new Line
                {
                    ProductId = group.Key,
                    Name = S(first, "productName"),
                    OldQty = MoneyMath.D(first, "oldQty"),
                    UnitCost = Math.Max(0d, MoneyMath.D(first, "unitCost"))
                };
                line.RecordedQty = Math.Round(line.OldQty + effectiveDiff, 6);
                line.Input = new TextBox { Text = Format(line.RecordedQty), Width = 110, Padding = new Thickness(5), FontWeight = FontWeights.Bold };
                _lines.Add(line);

                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                DockPanel.SetDock(line.Input, Dock.Left);
                row.Children.Add(line.Input);
                row.Children.Add(new TextBlock
                {
                    Text = line.Name + "   (الرصيد قبل الجرد: " + Format(line.OldQty) + ")",
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    FontWeight = FontWeights.SemiBold
                });
                list.Children.Add(row);
            }

            var root = new DockPanel { Margin = new Thickness(14) };
            var header = new TextBlock
            {
                Text = S(selected, "date") + " " + S(selected, "time") + " — " + S(selected, "reason") +
                    "\nاكتب العدد الفعلي الصحيح وقت الجرد. يُرحّل الفرق فقط بقيد تصحيح بتاريخ اليوم، ويبقى السجل الأصلي محفوظاً.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10),
                FontWeight = FontWeights.Bold
            };
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            _save = new Button { Content = "حفظ التعديل", Padding = new Thickness(18, 8, 18, 8), Margin = new Thickness(3), FontWeight = FontWeights.Bold };
            _save.Click += Save_Click;
            var revert = new Button { Content = "إلغاء أثر التسوية (إرجاع الأرصدة)", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(3) };
            revert.Click += (s, e) => { foreach (var line in _lines) line.Input.Text = Format(line.OldQty); };
            var close = new Button { Content = "إغلاق", Padding = new Thickness(18, 8, 18, 8), Margin = new Thickness(3), IsCancel = true };
            actions.Children.Add(_save);
            actions.Children.Add(revert);
            actions.Children.Add(close);
            DockPanel.SetDock(actions, Dock.Bottom);
            root.Children.Add(actions);

            root.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Content = root;
            Closing += (s, e) => { if (_saving) e.Cancel = true; };
        }

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_saving) return;
            var surplus = new List<Tuple<string, double, double>>();
            var deficit = new List<Tuple<string, double, double>>();
            foreach (var line in _lines)
            {
                double value;
                if (!MoneyMath.TryParseDoubleInput((line.Input.Text ?? String.Empty).Trim(), out value) ||
                    Double.IsNaN(value) || Double.IsInfinity(value) || value < 0d || value > 1000000000d)
                {
                    MessageBox.Show("العدد المدخل للصنف «" + line.Name + "» غير صالح.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var delta = Math.Round(value - line.RecordedQty, 6);
                if (delta > 0.000001d) surplus.Add(Tuple.Create(line.ProductId, delta, line.UnitCost));
                else if (delta < -0.000001d) deficit.Add(Tuple.Create(line.ProductId, -delta, line.UnitCost));
            }
            if (surplus.Count == 0 && deficit.Count == 0)
            {
                MessageBox.Show("لم تغيّر أي كمية.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (MessageBox.Show("سيُرحّل تصحيح: زيادة " + surplus.Count + " صنف، ونقص " + deficit.Count + " صنف. هل تريد المتابعة؟",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

            _saving = true;
            _save.IsEnabled = false;
            var saved = false;
            try
            {
                if (surplus.Count > 0)
                {
                    await _workspace.AdjustStockBatchAsync(true, _warehouseId, surplus, _tag, _canManageAccounts, _userName);
                    saved = true;
                }
                if (deficit.Count > 0)
                {
                    await _workspace.AdjustStockBatchAsync(false, _warehouseId, deficit, _tag, _canManageAccounts, _userName);
                    saved = true;
                }
                _saving = false;
                DialogResult = true;
            }
            catch (Exception ex)
            {
                _saving = false;
                ErrorReporter.Report("تعذر حفظ تعديل التسوية", ex, saved
                    ? "حُفظ جزء من التعديل فقط. افتح التعديل مرة أخرى لمراجعة المتبقي؛ لن يتكرر ما حُفظ."
                    : "لم يُحفظ أي تعديل. راجع الأرصدة والصلاحيات ثم حاول مرة أخرى.");
                if (saved) DialogResult = true;
                else _save.IsEnabled = true;
            }
        }

        private static string OperationKey(JObject adjustment)
        {
            var txId = S(adjustment, "txId");
            if (!String.IsNullOrWhiteSpace(txId)) return txId;
            var id = S(adjustment, "id");
            return Regex.IsMatch(id, @"^ADJ-\d+-[0-9a-fA-F]{8}-\d+$") ? id.Substring(0, id.LastIndexOf('-')) : id;
        }

        private static string Format(double value) { return value.ToString("0.######", CultureInfo.InvariantCulture); }

        private static string S(JObject o, string key)
        {
            return o == null || o[key] == null || o[key].Type == JTokenType.Null ? String.Empty : o[key].ToString();
        }
    }
}
