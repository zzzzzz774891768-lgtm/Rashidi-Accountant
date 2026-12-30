using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Models;

namespace Rashidi.Accountant.Windows.Views.Pages
{
    public sealed class AccountCategoryCardData
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Icon { get; set; }
        public string Description { get; set; }
        public int Count { get; set; }
        public string BalanceText { get; set; }
        public bool IsRestricted { get; set; }
        public string Accent { get; set; }
    }

    public partial class AccountsView : UserControl, IWorkspaceRecordsPage
    {
        private readonly Dictionary<string, Button> _categoryButtons = new Dictionary<string, Button>(StringComparer.OrdinalIgnoreCase);
        private string _selectedCategory = "all";
        private bool _listMode;
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public CloudRow SelectedAccount { get { return gridRecords == null ? null : gridRecords.SelectedItem as CloudRow; } }
        public bool IsListMode { get { return _listMode; } }
        public event Action<CloudRow> AccountOpenRequested;
        public event Action<string> AccountSearchRequested;
        public event Action<string> CategorySelected;
        public event Action<string> BalanceFilterSelected;
        public event Action<string> SortSelected;
        public event Action<string> AccountActionRequested;
        public event EventHandler CreateAccountRequested;
        public event EventHandler CreateCustomCategoryRequested;
        public event Action<string> EditCustomCategoryRequested;
        public event Action<string> ArchiveCustomCategoryRequested;
        public event Action<string> DeleteCustomCategoryRequested;
        public event Action<string> RestoreCustomCategoryRequested;
        public event Action<string> QuickDailyExpenseRequested;
        private bool _canUseQuickExpenses;
        private readonly DispatcherTimer _accountSearchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        private static readonly Dictionary<string, SolidColorBrush> CachedBrushes = new Dictionary<string, SolidColorBrush>(StringComparer.OrdinalIgnoreCase);
        private static readonly object CachedBrushesLock = new object();

        private void OpenDebtReminders_Click(object sender, RoutedEventArgs e)
        {
            var main = Window.GetWindow(this) as MainWindow;
            if (main != null) main.OpenDebtReminders();
        }

        private void OpenDailyCustomers_Click(object sender, RoutedEventArgs e)
        {
            var main = Window.GetWindow(this) as MainWindow;
            if (main != null) main.OpenDailyCustomers();
        }

        public AccountsView()
        {
            InitializeComponent();
            _accountSearchDebounce.Tick += (s, e) => { _accountSearchDebounce.Stop(); AccountSearchRequested?.Invoke(txtAccountSearch == null ? String.Empty : txtAccountSearch.Text); };
            Unloaded += (s, e) => _accountSearchDebounce.Stop();
            BuildCoreCategoryCards();
            BuildContextMenu();
        }


        private static SolidColorBrush CachedBrush(Color color)
        {
            var key = color.ToString();
            lock (CachedBrushesLock)
            {
                SolidColorBrush brush;
                if (CachedBrushes.TryGetValue(key, out brush)) return brush;
                brush = new SolidColorBrush(color);
                if (brush.CanFreeze) brush.Freeze();
                CachedBrushes[key] = brush;
                return brush;
            }
        }
        private void BuildCoreCategoryCards()
        {
            AddCategoryCard(new AccountCategoryCardData { Id = "all", Title = "جميع الحسابات", Icon = "▦", Description = "دليل الحسابات الكامل", Accent = "#1D4ED8" });
            AddCategoryCard(new AccountCategoryCardData { Id = "customer", Title = "العملاء", Icon = "☺", Description = "أرصدة العملاء وما لهم أو عليهم", Accent = "#0F766E" });
            AddCategoryCard(new AccountCategoryCardData { Id = "supplier", Title = "الموردون", Icon = "⇄", Description = "المستحقات وأرصدة الموردين", Accent = "#2563EB" });
            AddCategoryCard(new AccountCategoryCardData { Id = "cashbox", Title = "الصناديق النقدية", Icon = "▣", Description = "النقد المتاح والصندوق الرئيسي", Accent = "#B45309" });
            AddCategoryCard(new AccountCategoryCardData { Id = "bank", Title = "البنوك والمصارف", Icon = "▣", Description = "الحسابات والتحويلات البنكية", Accent = "#1E40AF" });
            AddCategoryCard(new AccountCategoryCardData { Id = "wallet", Title = "المحافظ الإلكترونية", Icon = "▤", Description = "المحافظ وأرصدة الدفع الإلكتروني", Accent = "#7C3AED" });
            AddCategoryCard(new AccountCategoryCardData { Id = "capital_drawings", Title = "رأس المال والسحوبات", Icon = "◆", Description = "رأس المال والإضافات والمسحوبات", Accent = "#0F766E" });
            AddCategoryCard(new AccountCategoryCardData { Id = "expense", Title = "المصروفات التشغيلية", Icon = "↘", Description = "الإيجار والرواتب والكهرباء وغيرها", Accent = "#DC2626" });
            AddCategoryCard(new AccountCategoryCardData { Id = "daily_expense", Title = "المصروفات اليومية", Icon = "▤", Description = "المصروفات النثرية واليومية", Accent = "#D97706" });
            AddCategoryCard(new AccountCategoryCardData { Id = "revenue", Title = "الإيرادات والمبيعات", Icon = "↗", Description = "المبيعات والمردودات والإيرادات الأخرى", Accent = "#15803D" });
        }

        private void AddCategoryCard(AccountCategoryCardData data)
        {
            var cardContent = new StackPanel { Margin = new Thickness(3) };
            var head = new DockPanel();
            var icon = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(11), Background = CachedBrush(ColorFromHex(data.Accent)), VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock { Text = data.Icon, Foreground = Brushes.White, FontSize = 16, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            head.Children.Add(icon);
            var title = new TextBlock { Text = data.Title, FontSize = 12.5, FontWeight = FontWeights.Bold, Foreground = CachedBrush(ColorFromHex("#1C2430")), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            head.Children.Add(title);
            cardContent.Children.Add(head);
            var count = new TextBlock { Text = "0 حساب نشط", FontSize = 10.5, Foreground = CachedBrush(ColorFromHex("#6B7885")), Margin = new Thickness(0, 6, 0, 1) };
            cardContent.Children.Add(count);
            var balance = new TextBlock { Text = "—", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = CachedBrush(ColorFromHex(data.Accent)), TextTrimming = TextTrimming.CharacterEllipsis };
            cardContent.Children.Add(balance);
            var description = new TextBlock { Text = data.Description, FontSize = 10, Foreground = CachedBrush(ColorFromHex("#93A0AE")), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0) };
            cardContent.Children.Add(description);
            var border = new Border { Background = Brushes.White, BorderBrush = CachedBrush(ColorFromHex("#E6DCC8")), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(11), Child = cardContent };
            var button = new Button { Tag = data.Id, Width = 196, Height = 104, Margin = new Thickness(4), Padding = new Thickness(2), Background = Brushes.White, BorderBrush = CachedBrush(ColorFromHex("#E6DCC8")), BorderThickness = new Thickness(1), HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, Content = border, ToolTip = data.Description };
            button.Click += CategoryButton_Click;
            button.MouseEnter += (s, e) => { button.BorderBrush = CachedBrush(ColorFromHex(data.Accent)); button.BorderThickness = new Thickness(2); };
            button.MouseLeave += (s, e) =>
            {
                var selected = String.Equals(_selectedCategory, data.Id, StringComparison.OrdinalIgnoreCase);
                button.BorderBrush = CachedBrush(ColorFromHex(selected ? "#D6A22A" : "#E6DCC8"));
                button.BorderThickness = new Thickness(selected ? 2 : 1);
                button.Background = CachedBrush(ColorFromHex(selected ? "#FDF1D2" : "#FFFFFF"));
            };
            categoryCards.Children.Add(button);
            _categoryButtons[data.Id] = button;
            button.Resources["CountText"] = count;
            button.Resources["BalanceText"] = balance;
        }

        public void SetCategorySummaries(IEnumerable<AccountCategoryCardData> summaries)
        {
            if (summaries == null) return;
            foreach (var summary in summaries)
            {
                Button button;
                if (!_categoryButtons.TryGetValue(summary.Id ?? "", out button)) continue;
                var countText = button.Resources["CountText"] as TextBlock;
                var balanceText = button.Resources["BalanceText"] as TextBlock;
                if (countText != null) countText.Text = summary.IsRestricted ? "الحسابات محمية بالصلاحية" : summary.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " حساب نشط";
                if (balanceText != null) balanceText.Text = summary.IsRestricted ? "الرصيد مخفي" : (summary.BalanceText ?? "—");
                button.ToolTip = summary.Description;
                button.IsEnabled = !summary.IsRestricted;
                button.Opacity = summary.IsRestricted ? 0.7 : 1.0;
            }
        }

        public void SetSearchText(string value)
        {
            if (txtAccountSearch == null) return;
            if (_accountSearchDebounce != null) _accountSearchDebounce.Stop();
            // Search-result navigation must land on the account list, not the category cards.
            // Navigate("accounts") resets the workspace filter to "all" before this method runs.
            SetSelectedCategory("all", "جميع الحسابات", false, true);
            txtAccountSearch.Text = value ?? String.Empty;
            if (_accountSearchDebounce != null) _accountSearchDebounce.Stop();
            AccountSearchRequested?.Invoke(txtAccountSearch.Text);
        }

        public void SetQuickExpenseAvailability(bool allowed)
        {
            _canUseQuickExpenses = allowed;
            dailyExpenseQuickPanel.Visibility = _selectedCategory == "daily_expense" && allowed ? Visibility.Visible : Visibility.Collapsed;
        }

        public void SetExpenseBreakdown(IEnumerable<KeyValuePair<string, double>> values)
        {
            expenseBreakdownRows.Children.Clear();
            var rows = (values ?? Enumerable.Empty<KeyValuePair<string, double>>())
                .Where(x => x.Value > 0.005d).OrderByDescending(x => x.Value).ToList();
            var total = rows.Sum(x => x.Value);
            txtExpenseBreakdownEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var row in rows)
            {
                var percent = total <= 0.005d ? 0d : Math.Max(0d, Math.Min(100d, row.Value / total * 100d));
                var panel = new StackPanel { Width = 205, Margin = new Thickness(4, 2, 4, 2) };
                var header = new DockPanel();
                header.Children.Add(new TextBlock { Text = row.Key, FontSize = 10, Foreground = CachedBrush(ColorFromHex("#7F1D1D")), TextTrimming = TextTrimming.CharacterEllipsis });
                header.Children.Add(new TextBlock { Text = row.Value.ToString("N2", System.Globalization.CultureInfo.InvariantCulture), FontSize = 10, FontWeight = FontWeights.Bold, Foreground = CachedBrush(ColorFromHex("#991B1B")), HorizontalAlignment = HorizontalAlignment.Right });
                panel.Children.Add(header);
                panel.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = percent, Height = 8, Margin = new Thickness(0, 3, 0, 0), Foreground = CachedBrush(ColorFromHex("#DC2626")), Background = CachedBrush(ColorFromHex("#FEE2E2")) });
                expenseBreakdownRows.Children.Add(panel);
            }
        }

        public void SetOverview(string count, string debit, string credit, string difference)
        {
            txtAccountsCount.Text = count ?? "0";
            txtDebitTotal.Text = debit ?? "0.00";
            txtCreditTotal.Text = credit ?? "0.00";
            txtTrialDifference.Text = difference ?? "0.00";
            double diff;
            if (Double.TryParse(difference, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out diff))
                txtTrialDifference.Foreground = new SolidColorBrush(Math.Abs(diff) < 0.005 ? ColorFromHex("#047857") : ColorFromHex("#B91C1C"));
        }

        public void SetSelectedCategory(string id, string title, bool archived, bool listMode)
        {
            _listMode = listMode;
            _selectedCategory = String.IsNullOrWhiteSpace(id) ? "all" : id;
            txtSelectedCategory.Text = archived ? "الحسابات المؤرشفة" : (String.IsNullOrWhiteSpace(title) ? "جميع الحسابات" : title);
            foreach (var item in _categoryButtons)
            {
                var selected = String.Equals(item.Key, _selectedCategory, StringComparison.OrdinalIgnoreCase);
                item.Value.BorderBrush = CachedBrush(ColorFromHex(selected ? "#D6A22A" : "#E6DCC8"));
                item.Value.BorderThickness = new Thickness(selected ? 2 : 1);
                item.Value.Background = CachedBrush(ColorFromHex(selected ? "#FDF1D2" : "#FFFFFF"));
            }
            txtArchiveHint.Text = archived ? "وضع الأرشيف: الاستعادة تعيد الحساب للقائمة النشطة دون حذف تاريخه." : "";
            RestoreSelectedButtonEnabled = archived;
            // السلوك السابق: اختيار تصنيف ينتقل إلى شاشة قائمة مستقلة تختفي فيها البطاقات
            // والمؤشرات، ويبقى زر «التصنيفات» للرجوع. هذا ما طلبه صاحب المحل صراحةً.
            categorySection.Visibility = _listMode ? Visibility.Collapsed : Visibility.Visible;
            overviewCards.Visibility = _listMode ? Visibility.Collapsed : Visibility.Visible;
            btnBackToCategories.Visibility = _listMode ? Visibility.Visible : Visibility.Collapsed;
            if (btnBackHeader != null) btnBackHeader.Visibility = _listMode ? Visibility.Visible : Visibility.Collapsed;
            dailyExpenseQuickPanel.Visibility = !_listMode && !archived && String.Equals(_selectedCategory, "daily_expense", StringComparison.OrdinalIgnoreCase) && _canUseQuickExpenses ? Visibility.Visible : Visibility.Collapsed;
            operatingExpenseBreakdownPanel.Visibility = !_listMode && !archived && _selectedCategory == "expense" ? Visibility.Visible : Visibility.Collapsed;
        }

        private bool RestoreSelectedButtonEnabled
        {
            set
            {
                if (btnRestoreSelected != null) btnRestoreSelected.IsEnabled = value;
            }
        }

        public void SetCustomCategories(IEnumerable<JObject> categories)
        {
            if (customCategoriesPanel == null) return;
            customCategoriesPanel.Children.Clear();
            if (archivedCustomCategoriesPanel != null) archivedCustomCategoriesPanel.Children.Clear();
            var activeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasArchived = false;
            foreach (var category in categories ?? Enumerable.Empty<JObject>())
            {
                if (category == null || Flag(category, "isDeleted")) continue;
                var id = S(category, "id");
                if (String.IsNullOrWhiteSpace(id)) continue;
                if (Flag(category, "isArchived"))
                {
                    hasArchived = true;
                    if (archivedCustomCategoriesPanel != null)
                    {
                        var restoreButton = new Button { Content = "استعادة: " + S(category, "name"), Tag = id, Margin = new Thickness(3), Padding = new Thickness(9, 5, 9, 5), Background = CachedBrush(ColorFromHex("#F3E8FF")), Foreground = CachedBrush(ColorFromHex("#6B21A8")), BorderBrush = CachedBrush(ColorFromHex("#DDD6FE")), BorderThickness = new Thickness(1), ToolTip = "استعادة هذا التصنيف المخصص" };
                        restoreButton.Click += (sender, args) => RestoreCustomCategoryRequested?.Invoke(Convert.ToString(restoreButton.Tag));
                        archivedCustomCategoriesPanel.Children.Add(restoreButton);
                    }
                    continue;
                }
                if (String.IsNullOrWhiteSpace(id)) continue;
                activeIds.Add(id);
                var name = S(category, "name");
                var emoji = App.SafeGlyph(String.IsNullOrWhiteSpace(S(category, "emoji")) ? "📂" : S(category, "emoji"));
                var accent = String.IsNullOrWhiteSpace(S(category, "accentColorHex")) ? "#7C3AED" : S(category, "accentColorHex");
                var content = new StackPanel { Margin = new Thickness(1) };
                var header = new DockPanel();
                header.Children.Add(new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(8), Background = CachedBrush(ColorFromHex(accent)), Child = new TextBlock { Text = emoji, Foreground = Brushes.White, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });
                header.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.Bold, FontSize = 12, Foreground = CachedBrush(ColorFromHex("#5B21B6")), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
                content.Children.Add(header);
                var count = new TextBlock { Text = "0 حساب نشط", FontSize = 10.5, Foreground = CachedBrush(ColorFromHex("#6B7885")), Margin = new Thickness(0, 6, 0, 1) };
                var balance = new TextBlock { Text = "—", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = CachedBrush(ColorFromHex(accent)), TextTrimming = TextTrimming.CharacterEllipsis };
                content.Children.Add(count); content.Children.Add(balance);
                content.Children.Add(new TextBlock { Text = S(category, "nature") == "credit" ? "الرصيد يميل إلى (له)" : "الرصيد يميل إلى (عليه)", FontSize = 9, Foreground = CachedBrush(ColorFromHex("#93A0AE")), Margin = new Thickness(0, 4, 0, 0) });
                var border = new Border { Background = CachedBrush(ColorFromHex("#FAF8FF")), BorderBrush = CachedBrush(ColorFromHex("#DDD6FE")), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11), Padding = new Thickness(9), Child = content };
                var button = new Button { Tag = "custom:" + id, Width = 184, Height = 91, Margin = new Thickness(3), Padding = new Thickness(2), Background = Brushes.White, BorderBrush = CachedBrush(ColorFromHex("#DDD6FE")), BorderThickness = new Thickness(1), HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, Content = border, ToolTip = name };
                button.Click += CategoryButton_Click;
                button.MouseEnter += (s, e) => { button.BorderBrush = CachedBrush(ColorFromHex(accent)); button.BorderThickness = new Thickness(2); };
                button.MouseLeave += (s, e) => { if (!String.Equals(_selectedCategory, id, StringComparison.OrdinalIgnoreCase)) { button.BorderBrush = CachedBrush(ColorFromHex("#DDD6FE")); button.BorderThickness = new Thickness(1); } };
                var menu = new ContextMenu();
                var edit = new MenuItem { Header = "تعديل التصنيف" }; edit.Click += (s, e) => EditCustomCategoryRequested?.Invoke(id);
                var archive = new MenuItem { Header = "أرشفة التصنيف" }; archive.Click += (s, e) => ArchiveCustomCategoryRequested?.Invoke(id);
                var delete = new MenuItem { Header = "حذف التصنيف ونقل الحسابات" }; delete.Click += (s, e) => DeleteCustomCategoryRequested?.Invoke(id);
                menu.Items.Add(edit); menu.Items.Add(archive); menu.Items.Add(delete); button.ContextMenu = menu;
                customCategoriesPanel.Children.Add(button);
                _categoryButtons[id] = button;
                button.Resources["CountText"] = count;
                button.Resources["BalanceText"] = balance;
            }
            foreach (var stale in _categoryButtons.Keys.Where(key => !_coreCategoryIds.Contains(key) && !activeIds.Contains(key)).ToList())
                _categoryButtons.Remove(stale);
            if (txtArchivedCustomCategoriesTitle != null) txtArchivedCustomCategoriesTitle.Visibility = hasArchived ? Visibility.Visible : Visibility.Collapsed;
            if (archivedCustomCategoriesPanel != null) archivedCustomCategoriesPanel.Visibility = hasArchived ? Visibility.Visible : Visibility.Collapsed;
        }

        private static readonly HashSet<string> _coreCategoryIds = new HashSet<string>(new[] { "all", "customer", "supplier", "cashbox", "bank", "wallet", "capital_drawings", "expense", "daily_expense", "revenue" }, StringComparer.OrdinalIgnoreCase);

        public void FocusAccountList()
        {
            if (gridRecords == null) return;
            gridRecords.Focus();
            if (gridRecords.Items.Count > 0)
            {
                var first = gridRecords.Items[0];
                gridRecords.ScrollIntoView(first);
            }
        }

        public void SetTableSummary(int count, string debit, string credit, string difference, bool archived)
        {
            txtTableSummary.Text = (archived ? "حسابات مؤرشفة: " : "حسابات معروضة: ") + count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) +
                " • له: " + (debit ?? "0.00") + " • عليه: " + (credit ?? "0.00") +
                " • الفرق: " + (difference ?? "0.00");
        }

        private void BuildContextMenu()
        {
            var menu = new ContextMenu();
            AddMenu(menu, "فتح كشف الحساب", "open");
            AddMenu(menu, "تسجيل سند قبض / صرف", "voucher");
            AddMenu(menu, "تعديل بيانات الحساب", "edit");
            menu.Items.Add(new Separator());
            AddMenu(menu, "أرشفة الحساب", "archive");
            AddMenu(menu, "استعادة الحساب", "restore");
            AddMenu(menu, "حذف الحساب المنطقي", "delete");
            menu.Items.Add(new Separator());
            var newAccount = new MenuItem { Header = "＋ حساب جديد" };
            newAccount.Click += (s, e) => CreateAccountRequested?.Invoke(this, EventArgs.Empty);
            var newCategory = new MenuItem { Header = "＋ تصنيف مخصص" };
            newCategory.Click += (s, e) => CreateCustomCategoryRequested?.Invoke(this, EventArgs.Empty);
            menu.Items.Add(newAccount); menu.Items.Add(newCategory);
            gridRecords.ContextMenu = menu;
        }

        private void AddMenu(ContextMenu menu, string header, string action)
        {
            var item = new MenuItem { Header = header, Tag = action };
            item.Click += (s, e) => { var menuItem = s as MenuItem; if (menuItem != null) AccountActionRequested?.Invoke(menuItem.Tag.ToString()); };
            menu.Items.Add(item);
        }

        private void GridRecords_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var row = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
            if (row != null) { row.IsSelected = true; row.Focus(); }
        }

        private static T FindVisualParent<T>(DependencyObject child) where T : DependencyObject
        {
            while (child != null)
            {
                var candidate = child as T;
                if (candidate != null) return candidate;
                child = child is Visual || child is Visual3D ? VisualTreeHelper.GetParent(child) : LogicalTreeHelper.GetParent(child);
            }
            return null;
        }

        private void GridRecords_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (btnOpenAccount != null) btnOpenAccount.IsEnabled = SelectedAccount != null;
        }

        private void GridRecords_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (e == null || e.ChangedButton != MouseButton.Left) return;
            var source = e.OriginalSource as DependencyObject;
            // Buttons inside a row already have their own commands; do not open the ledger twice.
            if (FindVisualParent<Button>(source) != null) return;
            var row = FindVisualParent<DataGridRow>(source);
            if (row == null) return;
            var account = row.Item as CloudRow;
            if (account == null) return;
            if (gridRecords != null && !Object.ReferenceEquals(gridRecords.SelectedItem, account))
                gridRecords.SelectedItem = account;
            // Let DataGrid finish committing the selected row before opening a modal ledger.
            // Opening ShowDialog directly inside PreviewMouseLeftButtonUp can interrupt the
            // selection pipeline on some WPF/.NET Framework builds.
            gridRecords.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                new Action(() => AccountOpenRequested?.Invoke(account)));
        }

        private void OpenSelected_Click(object sender, RoutedEventArgs e)
        {
            var selected = SelectedAccount;
            if (selected != null) AccountOpenRequested?.Invoke(selected);
        }

        private void GridRecords_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e == null || e.Key != Key.Enter) return;
            var selected = SelectedAccount;
            if (selected == null) return;
            AccountOpenRequested?.Invoke(selected);
            e.Handled = true;
        }

        private void OpenRow_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var row = button == null ? null : button.DataContext as CloudRow;
            if (row != null) AccountOpenRequested?.Invoke(row);
        }

        private void AccountSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            _accountSearchDebounce.Stop();
            _accountSearchDebounce.Start();
        }

        private void CreateAccount_Click(object sender, RoutedEventArgs e) { CreateAccountRequested?.Invoke(this, EventArgs.Empty); }
        private void CreateCustomCategory_Click(object sender, RoutedEventArgs e) { CreateCustomCategoryRequested?.Invoke(this, EventArgs.Empty); }
        private void QuickExpense_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button != null && button.Tag != null && _canUseQuickExpenses)
                QuickDailyExpenseRequested?.Invoke(Convert.ToString(button.Tag));
        }
        private void CategoryButton_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null || button.Tag == null) return;
            var id = button.Tag.ToString();
            if (id.StartsWith("custom:", StringComparison.Ordinal)) id = id.Substring(7);
            _listMode = true;
            categorySection.Visibility = Visibility.Collapsed;
            overviewCards.Visibility = Visibility.Collapsed;
            btnBackToCategories.Visibility = Visibility.Visible;
            if (btnBackHeader != null) btnBackHeader.Visibility = Visibility.Visible;
            CategorySelected?.Invoke(id);
        }
        private void SortAccounts_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var selected = cmbSortAccounts == null ? null : cmbSortAccounts.SelectedItem as ComboBoxItem;
            var tag = selected == null || selected.Tag == null ? "default" : selected.Tag.ToString();
            SortSelected?.Invoke(tag);
        }

        private void BalanceFilter_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null || button.Tag == null) return;
            var tag = button.Tag.ToString();
            // العلامة الذهبية تنتقل إلى مرشّح الرصيد المختار فقط.
            SetBalanceFilterVisual(tag);
            if (BalanceFilterSelected != null) BalanceFilterSelected(tag);
        }

        private void SetBalanceFilterVisual(string tag)
        {
            var active = String.IsNullOrWhiteSpace(tag) ? "all" : tag.Trim();
            SetFilterButton(btnFilterAll, active == "all");
            SetFilterButton(btnFilterAlayh, active == "alayh");
            SetFilterButton(btnFilterLahu, active == "lahu");
            SetFilterButton(btnFilterZero, active == "zero");
        }

        private static void SetFilterButton(Button button, bool active)
        {
            if (button == null) return;
            if (active)
            {
                button.Background = CachedBrush(ColorFromHex("#D6A22A"));
                button.Foreground = CachedBrush(ColorFromHex("#1C1408"));
                button.BorderBrush = CachedBrush(ColorFromHex("#9C6F06"));
                button.FontWeight = FontWeights.Bold;
            }
            else
            {
                button.ClearValue(Button.BackgroundProperty);
                button.ClearValue(Button.ForegroundProperty);
                button.ClearValue(Button.BorderBrushProperty);
                button.FontWeight = FontWeights.SemiBold;
            }
        }

        /// <summary>يُستدعى من النافذة الرئيسية لتثبيت العلامة على المرشّح الفعلي بعد إعادة التحميل.</summary>
        public void SetActiveBalanceFilter(string tag) { SetBalanceFilterVisual(tag); }
        private void CategoryFilter_Click(object sender, RoutedEventArgs e) { _listMode = true; CategorySelected?.Invoke("archived"); }
        private void RestoreSelected_Click(object sender, RoutedEventArgs e) { AccountActionRequested?.Invoke("restore"); }
        private void BackToCategories_Click(object sender, RoutedEventArgs e) { _listMode = false; _selectedCategory = "all"; CategorySelected?.Invoke("all"); }

        private static string S(JObject o, string key) { return o == null || o[key] == null || o[key].Type == JTokenType.Null ? "" : o[key].ToString(); }
        private static bool Flag(JObject o, string key) { return o != null && o[key] != null && (o[key].Type == JTokenType.Boolean ? o[key].Value<bool>() : String.Equals(o[key].ToString(), "true", StringComparison.OrdinalIgnoreCase)); }
        private static Color ColorFromHex(string hex)
        {
            if (String.IsNullOrWhiteSpace(hex)) return Colors.Gray;
            var value = hex.Trim();
            try
            {
                if (value.StartsWith("#", StringComparison.Ordinal)) return (Color)ColorConverter.ConvertFromString(value);
                long numeric;
                if (Int64.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out numeric))
                {
                    var argb = unchecked((uint)numeric);
                    if (argb <= 0x00FFFFFFu)
                        return Color.FromArgb(255, (byte)((argb >> 16) & 255), (byte)((argb >> 8) & 255), (byte)(argb & 255));
                    return Color.FromArgb((byte)((argb >> 24) & 255), (byte)((argb >> 16) & 255), (byte)((argb >> 8) & 255), (byte)(argb & 255));
                }
            }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
            return Colors.Gray;
        }
    }
}
