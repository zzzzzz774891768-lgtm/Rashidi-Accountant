using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>
    /// Daily closing editor aligned with Android's V28 net formula. Physical cash count is
    /// retained as an audit value and is deliberately not posted as a second settlement.
    /// </summary>
    public sealed class DailyCashClosingWindow : Window
    {
        private const double MaxSafeAmount = 1000000000000d;
        private readonly TextBox _actual;
        private readonly TextBox _notes;
        private readonly TextBox _extraBalance;
        private readonly TextBox _transferAmount;
        private readonly TextBlock _difference;
        private readonly TextBlock _formulaSummary;
        private readonly ComboBox _transferTarget;
        private readonly Dictionary<string, TextBox> _formulaInputs = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        private readonly Dictionary<string, TextBox> _customInputs = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        private readonly List<JObject> _customDefinitions = new List<JObject>();
        private readonly double _book;
        private readonly double _alreadyInCashbox;
        private readonly bool _canManageAdditionalBalance;
        private readonly double _transfersIn;
        private readonly double _transfersOut;

        public double ActualBalance { get; private set; }
        public double ExtraBalance { get; private set; }
        public string Notes { get { return _notes.Text; } }
        public JObject ClosingInput { get; private set; }

        public DailyCashClosingWindow(JObject preview, JObject store, IEnumerable<JObject> accounts, bool canManageAdditionalBalance,
            IEnumerable<Tuple<string, string>> cashMovements = null, JObject existing = null)
        {
            if (preview == null) throw new ArgumentNullException("preview");
            _book = MoneyMath.D(preview, "bookBalance");
            _alreadyInCashbox = MoneyMath.D(preview, "alreadyInMainCashbox");
            _canManageAdditionalBalance = canManageAdditionalBalance;
            _transfersIn = Math.Max(0d, MoneyMath.D(preview, "bankWalletTransfersIn"));
            _transfersOut = Math.Max(0d, MoneyMath.D(preview, "bankWalletTransfersOut"));
            // عند التعديل تظهر القيم المعتمدة في المحضر، لا القيم المحسوبة من جديد.
            Func<string, string, double> initial = (key, previewKey) => existing == null ? MoneyMath.D(preview, previewKey) : MoneyMath.D(existing, key);
            var validAccounts = (accounts ?? Enumerable.Empty<JObject>()).Where(IsActiveCashLike).ToList();
            var definitions = store == null ? null : store["dailyClosingCustomFields"] as JArray;
            if (definitions != null)
                foreach (var item in definitions.OfType<JObject>())
                    if (!String.IsNullOrWhiteSpace(S(item, "id")) && !String.IsNullOrWhiteSpace(S(item, "name")))
                        _customDefinitions.Add((JObject)item.DeepClone());

            Title = existing == null ? "إغلاق اليومية وجرد الصندوق" : "تعديل الإغلاق اليومي";
            Width = 760; Height = 600; MinWidth = 640; MinHeight = 500;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FlowDirection = FlowDirection.RightToLeft; FontFamily = new FontFamily("Segoe UI");
            Background = new SolidColorBrush(Color.FromRgb(255, 246, 214));
            ResizeMode = ResizeMode.CanResize;

            var root = new DockPanel { Margin = new Thickness(9), LastChildFill = true };
            var heading = new TextBlock { Text = (existing == null ? "إغلاق يوم " : "تعديل إغلاق يوم ") + S(preview, "date"), FontSize = 17, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(30, 64, 175)), Margin = new Thickness(0, 0, 0, 5) };
            DockPanel.SetDock(heading, Dock.Top); root.Children.Add(heading);

            var footer = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            _difference = new TextBlock { FontSize = 12, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 2, 0, 2), TextWrapping = TextWrapping.Wrap };
            footer.Children.Add(_difference);
            _formulaSummary = new TextBlock { FontSize = 10, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 1, 0, 3), TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(30, 64, 175)) };
            footer.Children.Add(_formulaSummary);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
            var save = new Button { Content = existing == null ? "اعتماد الإغلاق" : "حفظ التعديل", Padding = new Thickness(16, 9, 16, 9), Margin = new Thickness(3), Background = new SolidColorBrush(Color.FromRgb(30, 64, 175)), Foreground = Brushes.White, FontWeight = FontWeights.Bold, IsDefault = true };
            save.Click += Save_Click;
            var cancel = new Button { Content = "إلغاء", Padding = new Thickness(16, 9, 16, 9), Margin = new Thickness(3), IsCancel = true };
            buttons.Children.Add(save); buttons.Children.Add(cancel); footer.Children.Add(buttons);
            DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);

            var body = new StackPanel { Margin = new Thickness(1, 0, 1, 2) };
            var quickInfo = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
            quickInfo.Children.Add(Field("الحساب النقدي", S(preview, "cashboxName")));
            quickInfo.Children.Add(Field("الرصيد الافتتاحي", F(MoneyMath.D(preview, "openingCashBalance"))));
            quickInfo.Children.Add(Field("الحركات المالية", MoneyMath.D(preview, "dayTransactionCount").ToString("N0", CultureInfo.InvariantCulture)));
            body.Children.Add(quickInfo);

            var autoPanel = new StackPanel();
            autoPanel.Children.Add(Field("إجمالي المقبوضات المسجلة", F(MoneyMath.D(preview, "totalReceipts"))));
            autoPanel.Children.Add(Field("إجمالي المدفوعات المسجلة", F(MoneyMath.D(preview, "totalPayments"))));
            autoPanel.Children.Add(Field("صافي حركة النقد المتوقع (ليس رصيداً ختامياً)", F(MoneyMath.D(preview, "expectedCashInDrawer"))));
            autoPanel.Children.Add(Field("المبيعات الآجلة", F(MoneyMath.D(preview, "creditSalesTotal"))));
            autoPanel.Children.Add(Field("المديونيات الآجلة غير النقدية", F(MoneyMath.D(preview, "nonCashCreditDebtsToday"))));
            autoPanel.Children.Add(Field("مرتجعات المشتريات النقدية الداخلة", F(MoneyMath.D(preview, "purchaseReturnsCashIn"))));
            autoPanel.Children.Add(Field("إيرادات خدمات اليوم", F(MoneyMath.D(preview, "servicesDailyTotal"))));
            var visibleMovements = (cashMovements ?? Enumerable.Empty<Tuple<string, string>>()).Where(x => x != null).ToList();
            if (MoneyMath.B(store, "dailyClosingShowBankWalletMovements") && visibleMovements.Count > 0)
            {
                autoPanel.Children.Add(Section("حركات البنوك والمحافظ المسجلة على الحساب المحدد (للعرض فقط)"));
                foreach (var movement in visibleMovements) autoPanel.Children.Add(Field(movement.Item1, movement.Item2));
            }
            body.Children.Add(CreateExpander("تفاصيل تلقائية من دفتر الأستاذ • اضغط للعرض", autoPanel, false));

            body.Children.Add(Section("تسوية الإغلاق اليومي"));
            body.Children.Add(new TextBlock { Text = "أدخل البنود غير المسجلة فقط؛ القيم التلقائية محفوظة من دفتر الأستاذ.", FontSize = 10, Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)), Margin = new Thickness(2, 0, 2, 3) });
            var formulaPanel = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 3) };
            AddFormulaInput(formulaPanel, "sales", "المبيعات النقدية (+)", initial("sales", "cashSalesTotal"));
            AddFormulaInput(formulaPanel, "generalExpenses", "المصروفات التشغيلية (-)", initial("generalExpenses", "operationalExpensesTotal"),
                ShouldShowOptional(store, "dailyClosingShowEmptyGeneralExpenses", initial("generalExpenses", "operationalExpensesTotal")));
            AddFormulaInput(formulaPanel, "dailyExpenses", "المصروفات اليومية (-)", initial("dailyExpenses", "dailyExpensesTotal"));
            AddFormulaInput(formulaPanel, "cashPurchases", "المشتريات النقدية (-)", initial("cashPurchases", "cashPurchases"),
                ShouldShowOptional(store, "dailyClosingShowEmptyCashPurchases", initial("cashPurchases", "cashPurchases")));
            AddFormulaInput(formulaPanel, "debts", "الديون المدفوعة نقداً (-)", initial("debts", "cashDebtsOut"));
            AddFormulaInput(formulaPanel, "customerPaymentsIn", "تسديدات العملاء (+)", initial("customerPaymentsIn", "customerPaymentsIn"),
                ShouldShowOptional(store, "dailyClosingShowEmptyCustomerPayments", initial("customerPaymentsIn", "customerPaymentsIn")));
            AddFormulaInput(formulaPanel, "cashReturnsTotal", "مرتجعات المبيعات النقدية (-)", initial("cashReturnsTotal", "cashReturnsTotal"),
                ShouldShowOptional(store, "dailyClosingShowEmptyCashReturns", initial("cashReturnsTotal", "cashReturnsTotal")));
            AddFormulaInput(formulaPanel, "supplierPaymentsTotal", "مدفوعات الموردين (-)", initial("supplierPaymentsTotal", "supplierPaymentsTotal"));
            body.Children.Add(formulaPanel);
            if (_transfersIn > 0.005d || _transfersOut > 0.005d)
            {
                var transfersPanel = new WrapPanel();
                if (_transfersIn > 0.005d) transfersPanel.Children.Add(Field("تحويلات واردة من البنوك والمحافظ (+)", F(_transfersIn)));
                if (_transfersOut > 0.005d) transfersPanel.Children.Add(Field("تحويلات صادرة إلى البنوك والمحافظ (-)", F(_transfersOut)));
                body.Children.Add(transfersPanel);
            }

            var additionalPanel = new StackPanel();
            additionalPanel.Children.Add(Section("الرصيد الإضافي"));
            _extraBalance = new TextBox { Text = F(MoneyMath.D(preview, "extraBalance")), FontSize = 14, Padding = new Thickness(7), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184)), BorderThickness = new Thickness(1), IsReadOnly = !_canManageAdditionalBalance };
            _extraBalance.TextChanged += FormulaInputChanged;
            if (!_canManageAdditionalBalance) _extraBalance.Background = new SolidColorBrush(Color.FromRgb(241, 245, 249));
            additionalPanel.Children.Add(_extraBalance);
            additionalPanel.Children.Add(new TextBlock { Text = _canManageAdditionalBalance
                ? "يضاف إلى صافي الإغلاق وفق صلاحيتك، ولا يغيّر حركات دفتر الأستاذ السابقة."
                : "للعرض فقط. يلزم منح صلاحية إدارة الرصيد الإضافي لتعديله.",
                TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)), Margin = new Thickness(2, 3, 2, 7) });
            if (_customDefinitions.Count > 0)
            {
                additionalPanel.Children.Add(Section("الحقول المخصصة للإغلاق اليومي"));
                var autoValues = preview["customFieldsAutoValues"] as JArray ?? new JArray();
                var customPanel = new WrapPanel();
                foreach (var def in _customDefinitions)
                {
                    var id = S(def, "id");
                    var auto = autoValues.OfType<JObject>().FirstOrDefault(x => S(x, "id") == id);
                    var initialValue = auto == null ? MoneyMath.D(def, "defaultAmount") : MoneyMath.D(auto, "amount");
                    var saved = existing == null ? null : (existing["customFieldsValues"] as JArray)?.OfType<JObject>().FirstOrDefault(x => S(x, "id") == id);
                    if (saved != null) initialValue = MoneyMath.D(saved, "amount");
                    AddCustomInput(customPanel, id, S(def, "name"), initialValue);
                }
                additionalPanel.Children.Add(customPanel);
            }
            body.Children.Add(CreateExpander("الرصيد الإضافي والحقول المخصصة • خيارات متقدمة", additionalPanel, false));

            var transferPanel = new StackPanel();
            transferPanel.Children.Add(Section("ترحيل مبلغ الإغلاق إلى حساب آخر (اختياري)"));
            _transferTarget = new ComboBox { Height = 32, Padding = new Thickness(5), Margin = new Thickness(2, 3, 2, 5), Background = Brushes.White, DisplayMemberPath = "Name", SelectedValuePath = "Id" };
            _transferTarget.Items.Add(new AccountChoice { Id = "", Name = "بدون تحويل" });
            foreach (var account in validAccounts.Where(x => S(x, "id") != S(preview, "cashboxId")).OrderBy(x => S(x, "name"), StringComparer.CurrentCulture))
                _transferTarget.Items.Add(new AccountChoice { Id = S(account, "id"), Name = S(account, "name") + " • " + CategoryLabel(S(account, "category")) });
            _transferTarget.SelectedIndex = 0;
            transferPanel.Children.Add(_transferTarget);
            _transferAmount = new TextBox { Text = "0", FontSize = 14, Padding = new Thickness(7), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184)), BorderThickness = new Thickness(1) };
            transferPanel.Children.Add(Label("مبلغ التحويل")); transferPanel.Children.Add(_transferAmount);
            body.Children.Add(CreateExpander("تحويل صافي الإغلاق إلى حساب آخر • اختياري", transferPanel, false));

            var auditPanel = new StackPanel();
            auditPanel.Children.Add(Section("الجرد الفعلي والملاحظات"));
            auditPanel.Children.Add(Label("الجرد الفعلي للنقد في الصندوق (للتوثيق والمقارنة فقط)"));
            _actual = new TextBox { Text = F(_book), FontSize = 15, Padding = new Thickness(8), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184)), BorderThickness = new Thickness(1) };
            _actual.TextChanged += (s, e) => UpdateDifference(); auditPanel.Children.Add(_actual);
            auditPanel.Children.Add(new TextBlock { Text = "الجرد الفعلي يُحفظ في المحضر ولا يُرحّل مرة ثانية. قيد التسوية يحسب من صافي الإغلاق بعد خصم الحركات التي سبق تسجيلها على الحساب النقدي، لمنع تكرار المبيعات والمصروفات.", TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)), Margin = new Thickness(2, 5, 2, 8) });
            auditPanel.Children.Add(Label("ملاحظات الإغلاق (اختياري)"));
            _notes = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 55, Padding = new Thickness(7), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            auditPanel.Children.Add(_notes);
            body.Children.Add(CreateExpander("الجرد الفعلي والملاحظات • تفاصيل المحضر", auditPanel, false));

            if (existing != null)
            {
                _actual.Text = F(existing["actualCashCounted"] != null ? MoneyMath.D(existing, "actualCashCounted") : MoneyMath.D(existing, "actualCashBalance"));
                _notes.Text = S(existing, "notes");
                var savedTarget = S(existing, "transferToAccountId");
                if (MoneyMath.D(existing, "transferAmount") > 0d && _transferTarget.Items.OfType<AccountChoice>().Any(x => x.Id == savedTarget))
                {
                    _transferTarget.SelectedValue = savedTarget;
                    _transferAmount.Text = F(MoneyMath.D(existing, "transferAmount"));
                }
            }

            root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            Content = root;
            UpdateDifference();
            UpdateFormulaSummary();
        }

        private void AddFormulaInput(Panel panel, string key, string title, double value, bool visible = true)
        {
            var label = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 11, Margin = new Thickness(2, 1, 2, 3), Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)) };
            var input = new TextBox { Text = F(value), FontSize = 14, Padding = new Thickness(7), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184)), BorderThickness = new Thickness(1), Margin = new Thickness(2), Visibility = visible ? Visibility.Visible : Visibility.Collapsed };
            input.TextChanged += FormulaInputChanged;
            _formulaInputs[key] = input;
            var field = new StackPanel { Margin = new Thickness(1), Width = 220 };
            field.Children.Add(label);
            field.Children.Add(input);
            var card = new Border { Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(220, 227, 236)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Padding = new Thickness(3), Margin = new Thickness(2), Child = field };
            if (!visible) card.Visibility = Visibility.Collapsed;
            panel.Children.Add(card);
        }

        private static bool ShouldShowOptional(JObject store, string settingKey, double value)
        {
            return Math.Abs(value) > 0.005d || MoneyMath.B(store, settingKey);
        }

        private void AddCustomInput(Panel panel, string id, string name, double value)
        {
            var label = new TextBlock { Text = name + (IsSubtractDefinition(id) ? " (-)" : " (+/-)"), FontWeight = FontWeights.SemiBold, FontSize = 11, Margin = new Thickness(2, 1, 2, 3) };
            var input = new TextBox { Text = F(value), FontSize = 14, Padding = new Thickness(7), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184)), BorderThickness = new Thickness(1), Margin = new Thickness(2) };
            input.TextChanged += FormulaInputChanged;
            _customInputs[id] = input;
            var card = new StackPanel { Width = 220, Margin = new Thickness(2, 2, 2, 3) };
            card.Children.Add(label); card.Children.Add(input); panel.Children.Add(card);
        }

        private static Expander CreateExpander(string header, UIElement content, bool expanded)
        {
            return new Expander
            {
                Header = header, Content = content, IsExpanded = expanded,
                Margin = new Thickness(0, 5, 0, 5), Padding = new Thickness(8),
                Background = new SolidColorBrush(Color.FromRgb(247, 249, 252)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(220, 227, 236)),
                BorderThickness = new Thickness(1)
            };
        }

        private bool IsSubtractDefinition(string id)
        {
            var def = _customDefinitions.FirstOrDefault(x => S(x, "id") == id);
            var effect = S(def, "effect");
            return effect == "subtract" || effect == "minus" || effect == "negative";
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            double parsed;
            if (!ParseNonNegative(_actual.Text, out parsed)) { Warn("أدخل قيمة صحيحة غير سالبة للجرد الفعلي."); return; }
            double extra;
            if (!ParseNonNegative(_extraBalance.Text, out extra)) { Warn("أدخل قيمة صحيحة وغير سالبة للرصيد الإضافي."); return; }
            var values = new JObject();
            double sumAdditions = 0d;
            foreach (var pair in _formulaInputs)
            {
                double amount;
                if (!ParseNonNegative(pair.Value.Text, out amount)) { Warn("توجد قيمة سالبة أو غير صالحة في حقول الإغلاق."); pair.Value.Focus(); return; }
                sumAdditions += amount;
                if (Double.IsNaN(sumAdditions) || Double.IsInfinity(sumAdditions) || Math.Abs(sumAdditions) > MaxSafeAmount)
                { Warn("مجموع حقول الإغلاق يتجاوز الحد المالي الآمن."); pair.Value.Focus(); return; }
                values[pair.Key] = SafeRound(amount);
            }
            var custom = new JArray();
            foreach (var def in _customDefinitions)
            {
                var id = S(def, "id");
                double amount;
                if (!_customInputs.ContainsKey(id) || !ParseSignedFinite(_customInputs[id].Text, out amount)) { Warn("أدخل رقماً صالحاً في الحقل المخصص «" + S(def, "name") + "»."); return; }
                custom.Add(new JObject { ["id"] = id, ["name"] = S(def, "name"), ["effect"] = String.IsNullOrWhiteSpace(S(def, "effect")) ? "add" : S(def, "effect"), ["amount"] = SafeRound(amount) });
            }
            double transfer;
            if (!ParseNonNegative(_transferAmount.Text, out transfer)) { Warn("أدخل مبلغ تحويل صحيحاً غير سالب."); return; }
            var targetId = _transferTarget.SelectedValue == null ? "" : Convert.ToString(_transferTarget.SelectedValue, CultureInfo.InvariantCulture);
            if (transfer > 0.005d && String.IsNullOrWhiteSpace(targetId)) { Warn("حدد الحساب الذي تريد ترحيل المبلغ إليه."); return; }

            ExtraBalance = (double)SafeRound(extra);
            ActualBalance = (double)SafeRound(parsed);
            values["extraBalance"] = ExtraBalance;
            values["customFieldsValues"] = custom;
            values["transferToAccountId"] = String.IsNullOrWhiteSpace(targetId) ? JValue.CreateNull() : new JValue(targetId);
            values["transferAmount"] = transfer > 0.005d ? SafeRound(transfer) : 0d;
            ClosingInput = values;
            DialogResult = true;
        }

        private void FormulaInputChanged(object sender, TextChangedEventArgs e) { UpdateFormulaSummary(); }

        private void UpdateFormulaSummary()
        {
            double sales, general, daily, purchases, debts, customers, returns, suppliers, extra;
            if (!ReadInput("sales", out sales) || !ReadInput("generalExpenses", out general) || !ReadInput("dailyExpenses", out daily) ||
                !ReadInput("cashPurchases", out purchases) || !ReadInput("debts", out debts) || !ReadInput("customerPaymentsIn", out customers) ||
                !ReadInput("cashReturnsTotal", out returns) || !ReadInput("supplierPaymentsTotal", out suppliers) || !ParseNonNegative(_extraBalance.Text, out extra))
            { _formulaSummary.Text = "أدخل مبالغ صحيحة لحساب صافي الإغلاق."; return; }
            double customPositive = 0d, customNegative = 0d;
            foreach (var def in _customDefinitions)
            {
                var id = S(def, "id"); double amount;
                if (!_customInputs.ContainsKey(id) || !ParseSignedFinite(_customInputs[id].Text, out amount)) { _formulaSummary.Text = "أدخل قيمة صالحة في الحقول المخصصة."; return; }
                var subtract = IsSubtractDefinition(id);
                if (amount >= 0) { if (subtract) customNegative += amount; else customPositive += amount; }
                else { if (subtract) customPositive += Math.Abs(amount); else customNegative += Math.Abs(amount); }
            }
            var additions = sales + extra + customPositive + Math.Max(0d, customers) + _transfersIn;
            var deductions = general + daily + purchases + debts + customNegative + Math.Max(0d, returns) + Math.Max(0d, suppliers) + _transfersOut;
            if (!IsSafeAmount(additions) || !IsSafeAmount(deductions) || !IsSafeAmount(additions - deductions) || !IsSafeAmount(additions - deductions - _alreadyInCashbox))
            { _formulaSummary.Text = "تجاوز مجموع مبالغ الإغلاق الحد الآمن (1,000,000,000,000). راجع القيم المدخلة."; return; }
            var net = SafeRound(additions - deductions);
            var delta = SafeRound(net - _alreadyInCashbox);
            _formulaSummary.Text = "الإضافات: " + F(additions) + "   |   الخصميات: " + F(deductions) + "   |   صافي الإغلاق: " + F(net) + "   |   صافي قيد التسوية بعد الحركات المسجلة: " + F(delta);
        }

        private bool ReadInput(string key, out double value)
        {
            value = 0d;
            return _formulaInputs.ContainsKey(key) && ParseNonNegative(_formulaInputs[key].Text, out value);
        }

        private void UpdateDifference()
        {
            double actual;
            if (!ParseNonNegative(_actual.Text, out actual) || !IsSafeAmount(actual - _book))
            { _difference.Text = "أدخل قيمة جرد صحيحة ضمن الحد الآمن للمقارنة مع الرصيد الدفتري."; _difference.Foreground = Brushes.DarkOrange; return; }
            var delta = SafeRound(actual - _book);
            _difference.Text = Math.Abs(delta) < 0.005d ? "الجرد الفعلي مطابق للرصيد الدفتري." : delta > 0 ? "زيادة فعلية في الصندوق: " + F(delta) : "عجز فعلي في الصندوق: " + F(Math.Abs(delta));
            _difference.Foreground = Math.Abs(delta) < 0.005d ? Brushes.SeaGreen : delta > 0 ? Brushes.SeaGreen : Brushes.Firebrick;
        }

        private static bool ParseNonNegative(string text, out double value)
        {
            return MoneyMath.TryParseDoubleInput(text, out value) && value >= 0d && IsSafeAmount(value);
        }
        private static bool ParseSignedFinite(string text, out double value)
        {
            return MoneyMath.TryParseDoubleInput(text, out value) && IsSafeAmount(value);
        }
        private static bool IsSafeAmount(double value)
        {
            return !Double.IsNaN(value) && !Double.IsInfinity(value) && Math.Abs(value) <= MaxSafeAmount;
        }
        private static double SafeRound(double value)
        {
            if (!IsSafeAmount(value)) throw new InvalidOperationException("المبلغ يتجاوز الحد الآمن المسموح به (1,000,000,000,000).");
            return (double)MoneyMath.Round(value);
        }
        private static bool IsActiveCashLike(JObject account)
        {
            if (account == null || MoneyMath.B(account, "isDeleted") || MoneyMath.B(account, "isArchived") || (account["active"] != null && !MoneyMath.B(account, "active"))) return false;
            var category = S(account, "category");
            return category == "cashbox" || category == "bank" || category == "wallet";
        }
        private static string CategoryLabel(string category)
        {
            if (category == "cashbox") return "صندوق";
            if (category == "bank") return "بنك";
            if (category == "wallet") return "محفظة";
            return "حساب";
        }
        private static Border Section(string title)
        {
            return new Border { Background = new SolidColorBrush(Color.FromRgb(226, 232, 240)), Padding = new Thickness(9, 7, 9, 7), Margin = new Thickness(0, 12, 0, 5), Child = new TextBlock { Text = title, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(30, 64, 175)) } };
        }
        private static TextBlock Label(string title) { return new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 8, 2, 3), Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)) }; }
        private static Border Field(string label, string value)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = label, Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)), FontSize = 12 });
            stack.Children.Add(new TextBlock { Text = value, Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)), FontWeight = FontWeights.SemiBold, FontSize = 16, Margin = new Thickness(0, 2, 0, 0) });
            return new Border { Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Padding = new Thickness(7), Margin = new Thickness(2), Child = stack, MinWidth = 205 };
        }
        private static void Warn(string message) { MessageBox.Show(message, "بيانات الإغلاق غير صحيحة", MessageBoxButton.OK, MessageBoxImage.Warning); }
        private static string S(JObject o, string key) { return o == null || o[key] == null || o[key].Type == JTokenType.Null ? String.Empty : o[key].ToString(); }
        private static string F(double value) { return value.ToString("N2", CultureInfo.InvariantCulture); }

        private sealed class AccountChoice
        {
            public string Id { get; set; }
            public string Name { get; set; }
        }
    }
}
