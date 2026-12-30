using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    /// <summary>تذكير المستحقات: تُفتح محادثة واتساب لكل عميل محدد بالتتابع، والإرسال يبقى بيد المستخدم.</summary>
    public sealed class DebtReminderWindow : Window
    {
        private const string DefaultTemplate = "تذكير ودي من {store}: عزيزي {name}، المبلغ المستحق عليكم حاليًا هو {balance}.";

        private sealed class Debtor
        {
            public string Name, Phone, Balance;
            public CheckBox Box;
        }

        private readonly List<Debtor> _debtors = new List<Debtor>();
        private readonly TextBlock _status = new TextBlock { Margin = new Thickness(0, 6, 0, 6), TextWrapping = TextWrapping.Wrap };
        private readonly JObject _store;

        public DebtReminderWindow(AccountingWorkspaceService workspace)
        {
            Title = "تذكير المستحقات عبر واتساب"; Width = 560; Height = 620; MinWidth = 420; MinHeight = 380;
            MaxHeight = SystemParameters.WorkArea.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FlowDirection = FlowDirection.RightToLeft; FontFamily = new FontFamily("Segoe UI");

            _store = workspace.ReadStore() ?? new JObject();
            var accounts = workspace.ReadCollection("accounts").ToList();
            var balances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, workspace.ReadCollection("transactions"), false,
                workspace.ReadCollection("invoices"), _store, (_store["annualClosings"] as JArray)?.OfType<JObject>());

            var list = new StackPanel();
            foreach (var account in accounts.OrderBy(x => (string)x["name"], StringComparer.CurrentCulture))
            {
                var id = (string)account["id"] ?? "";
                if ((string)account["category"] != "customer" || id == "ACC-CUST-CASH" || id == DailyCustomersEngine.AccountId ||
                    MoneyMath.B(account, "isDeleted") || MoneyMath.B(account, "isArchived") ||
                    (account["active"] != null && !MoneyMath.B(account, "active"))) continue;
                double balance;
                // الرصيد المستحق على العميل سالب في محرك الأرصدة.
                if (!balances.TryGetValue(id, out balance) || balance > -0.005d) continue;
                var phone = (string)account["whatsapp"];
                if (String.IsNullOrWhiteSpace(phone)) phone = (string)account["phone"];
                var debtor = new Debtor
                {
                    Name = (string)account["name"], Phone = Digits(phone),
                    Balance = ((-balance).ToString("#,##0.##", CultureInfo.InvariantCulture) + " " + (string)_store["currency"]).Trim()
                };
                debtor.Box = new CheckBox
                {
                    Content = debtor.Name + " — " + debtor.Balance + (debtor.Phone == null ? "  (لا يوجد رقم صالح)" : ""),
                    IsEnabled = debtor.Phone != null, IsChecked = debtor.Phone != null, Margin = new Thickness(4, 5, 4, 5)
                };
                _debtors.Add(debtor);
                list.Children.Add(debtor.Box);
            }

            var root = new DockPanel { Margin = new Thickness(12) };
            DockPanel.SetDock(_status, Dock.Top); root.Children.Add(_status);
            var buttons = new WrapPanel();
            buttons.Children.Add(Make("فتح تذكير العميل التالي", OpenNext));
            buttons.Children.Add(Make("تحديد الكل", () => Check(true)));
            buttons.Children.Add(Make("إلغاء التحديد", () => Check(false)));
            DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons);
            root.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Content = root;
            _status.Text = _debtors.Count == 0 ? "لا يوجد عملاء عليهم مبالغ مستحقة." :
                "عملاء عليهم مستحقات: " + _debtors.Count + ". اضغط «التالي»، ثم اضغط إرسال داخل واتساب، وارجع لفتح العميل الذي بعده.";
        }

        private void Check(bool value)
        {
            foreach (var debtor in _debtors.Where(x => x.Box.IsEnabled)) debtor.Box.IsChecked = value;
        }

        private string Digits(string phone)
        {
            var digits = new string(DailyCustomersEngine.NormalizeDigits(phone).Where(c => c >= '0' && c <= '9').ToArray());
            while (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits.Substring(2);
            var country = new string(((string)_store["whatsappCountryCode"] ?? "967").Where(Char.IsDigit).ToArray());
            if (country.Length == 0) country = "967";
            if (digits.StartsWith("0", StringComparison.Ordinal) && digits.Length >= 9) digits = digits.Substring(1);
            if (!digits.StartsWith(country, StringComparison.Ordinal) && digits.Length == 9) digits = country + digits;
            return digits.Length < 9 ? null : digits;
        }

        private void OpenNext()
        {
            var debtor = _debtors.FirstOrDefault(x => x.Box.IsEnabled && x.Box.IsChecked == true);
            if (debtor == null) { _status.Text = "لم يبقَ عملاء محددون."; return; }
            var template = (string)_store["whatsappDebtReminderTemplateV60"];
            if (String.IsNullOrWhiteSpace(template)) template = DefaultTemplate;
            var storeName = (string)_store["name"] ?? (string)_store["storeName"] ?? "المحل";
            var message = template.Replace("{store}", storeName).Replace("{name}", debtor.Name).Replace("{balance}", debtor.Balance)
                .Replace("{signature}", (string)_store["whatsappSignatureV70"] ?? "");
            using (var launched = Process.Start(new ProcessStartInfo("https://wa.me/" + debtor.Phone + "?text=" + Uri.EscapeDataString(message)) { UseShellExecute = true })) { }
            debtor.Box.IsChecked = false;
            debtor.Box.Content = debtor.Name + " — " + debtor.Balance + "  ✓ فُتحت المحادثة";
            _status.Text = "المتبقي المحدد: " + _debtors.Count(x => x.Box.IsChecked == true);
        }

        private static Button Make(string text, Action click)
        {
            var button = new Button { Content = text, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(3), MinHeight = 30 };
            button.Click += (s, e) =>
            {
                try { click(); }
                catch (Exception ex) { ErrorReporter.ReportOperational("تعذر فتح واتساب", ex, "تعذر فتح واتساب. لم يتغيّر أي شيء في بياناتك."); }
            };
            return button;
        }
    }
}
