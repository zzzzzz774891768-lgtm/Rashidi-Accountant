using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class MainWindow
    {
        public void OpenSmartRecap()
        {
            if (!HasPermission("view_smart_recap"))
            {
                MessageBox.Show("لا تملك صلاحية عرض الملخص الذكي.", "الملخص الذكي", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            // تُقرأ الصلاحيات على خيط الواجهة ثم يُبنى الملخص في الخلفية.
            var profit = HasPermission("view_report_profit");
            var cash = HasPermission("manage_cashboxes");
            var cost = HasPermission("view_product_cost");
            var capital = HasPermission("view_capital_report");
            var customers = HasPermission("view_customers");
            var suppliers = HasPermission("view_suppliers");
            var products = HasPermission("view_products");
            new SmartRecapWindow((monthly, back) => BuildRecapSlides(monthly, back, profit, cash, cost, capital, customers, suppliers, products)) { Owner = this }.ShowDialog();
        }

        /// <summary>رأس المال كما كان في تاريخ سابق: أرصدة وكميات ذلك اليوم بتكلفة الوحدة الحالية.</summary>
        private double CapitalAsOf(DateTime date, JObject store)
        {
            var cutoff = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            Func<JObject, bool> upTo = x => String.CompareOrdinal(ServiceDailyInvoiceEngine.NormalizeDate((string)x["date"]), cutoff) <= 0;
            var accounts = ReadObjects("accounts", CancellationToken.None).Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")).ToList();
            var balances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, ReadObjects("transactions", CancellationToken.None).Where(upTo).ToList(),
                false, ReadObjects("invoices", CancellationToken.None).Where(upTo).ToList(), store, (store["annualClosings"] as JArray)?.OfType<JObject>());
            var total = 0d;
            foreach (var account in accounts)
            {
                var category = (string)account["category"];
                double balance;
                if (!balances.TryGetValue((string)account["id"] ?? "", out balance)) continue;
                if (category == "cashbox" || category == "bank" || category == "wallet") total += balance;
                else if (category == "customer") total += Math.Max(0d, -balance);
                else if (category == "supplier") total += Math.Max(0d, -balance) - Math.Max(0d, balance);
            }
            var later = ReadObjects("stockMovements", CancellationToken.None).Where(x => !MoneyMath.B(x, "isDeleted") && !upTo(x))
                .ToLookup(x => (string)x["productId"] ?? "");
            foreach (var product in ReadObjects("products", CancellationToken.None))
            {
                if (MoneyMath.B(product, "isDeleted") || MoneyMath.B(product, "isArchived") || MoneyMath.B(product, "isComposite")) continue;
                var quantity = MoneyMath.D(product, "currentQty") - later[(string)product["id"] ?? ""].Sum(x => MoneyMath.D(x, "qtyChange"));
                total += quantity * DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, store);
            }
            return total;
        }

        private void ShowMainCashBalance(Pages.DashboardView dashboard)
        {
            if (!HasPermission("manage_cashboxes")) { dashboard.SetMainCash(null); return; }
            var accounts = ReadObjects("accounts", CancellationToken.None).Where(a => (string)a["id"] == "ACC-CASH-MAIN").ToList();
            var store = ReadStore() ?? new JObject();
            var balances = DoubleEntryAndBalanceEngine.ComputeAccountBalances(accounts, ReadObjects("transactions", CancellationToken.None), false,
                ReadObjects("invoices", CancellationToken.None), store, (store["annualClosings"] as JArray)?.OfType<JObject>());
            double balance;
            balances.TryGetValue("ACC-CASH-MAIN", out balance);
            dashboard.SetMainCash("رصيد الصندوق الرئيسي: " + balance.ToString("#,##0.##", CultureInfo.InvariantCulture) + " " + (string)store["currency"]);
        }

        private Tuple<string, List<RecapSlide>> BuildRecapSlides(bool monthly, int back, bool canProfit, bool canCash,
            bool canCost, bool canCapital, bool canCustomers, bool canSuppliers, bool canProducts)
        {
            var store = ReadStore() ?? new JObject();
            DateTime from, to, previousFrom, previousTo;
            SmartRecapDeck.Period(monthly, back, DateTime.Today, (string)store["smartRecapWeekEndDay"], out from, out to);
            SmartRecapDeck.Previous(monthly, from, to, out previousFrom, out previousTo);
            Func<DateTime, string> iso = d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var data = BuildStatisticsSnapshot(iso(from), iso(to), CancellationToken.None);
            var previous = BuildStatisticsSnapshot(iso(previousFrom), iso(previousTo), CancellationToken.None);
            var invoices = ReadObjects("invoices", CancellationToken.None);
            var items = SmartRecapDeck.Products(invoices, ReadObjects("products", CancellationToken.None), from, to);
            int invoiceCount, rank, periods;
            SmartRecapDeck.SalesBetween(invoices, from, to, out invoiceCount);
            SmartRecapDeck.Rank(invoices, monthly, from, to, out rank, out periods);

            Func<double, string> money = v => v.ToString("#,##0.##", CultureInfo.InvariantCulture);
            Func<bool, double, string> guarded = (allowed, v) => allowed ? money(v) : "••••";
            var growth = previous.NSales > 0.005d
                ? ((data.NSales - previous.NSales) / previous.NSales * 100d).ToString("+0.0;-0.0;0", CultureInfo.InvariantCulture) + "%"
                : "لا توجد مبيعات سابقة للمقارنة";
            var top = items.OrderByDescending(x => x.Quantity).ThenByDescending(x => x.Sales).Take(3).ToList();
            var best = items.OrderByDescending(x => x.Profit).FirstOrDefault();
            var capital = data.NLiquidity + data.NInventory + data.NCustomerDebt + data.NSupplierAdvances - data.NSupplierDue;

            var previousCapital = CapitalAsOf(previousTo, store);
            var difference = capital - previousCapital;
            var slides = new List<RecapSlide>
            {
                new RecapSlide { Title = "01 · الأداء العام", Body = "صافي المبيعات: " + money(data.NSales) + "\nعدد فواتير البيع: " + invoiceCount +
                    "\nالفترة السابقة: " + money(previous.NSales) + "\nالنمو / التراجع: " + growth },
                new RecapSlide { Title = "02 · الأكثر حركة", Body = !canProducts ? "يلزم صلاحية عرض الأصناف." : top.Count == 0 ? "لا توجد أصناف مباعة في هذه الفترة." :
                    String.Join("\n", top.Select((x, i) => (i + 1) + ". " + x.Name + " — " + x.Quantity.ToString("0.##", CultureInfo.InvariantCulture))) },
                new RecapSlide { Title = "03 · الأكثر ربحاً", Body = !(canProfit && canCost && canProducts) ? "يلزم صلاحية الأرباح والتكلفة والأصناف." : best == null ? "لا توجد بيانات كافية." :
                    best.Name + "\nربح الصنف: " + money(best.Profit) + "\nصافي مبيعاته: " + money(best.Sales) + "\nتكلفة الكمية: " + money(best.Cost) },
                new RecapSlide { Title = "04 · ترتيب الفترة", Body = "#" + rank + " من أصل " + periods + " فترة\nالمقارنة حسب صافي المبيعات بعد المرتجعات." },
                new RecapSlide { Title = "05 · خلاصة الربح والخسارة", Body = "مجمل ربح المبيعات: " + guarded(canProfit && canCost, data.NGross) +
                    "\nالمصروفات: " + guarded(canProfit, data.NExpenses) + "\n" + (data.NNet >= 0d ? "صافي الربح: " : "صافي الخسارة: ") + guarded(canProfit, data.NNet) +
                    "\nهامش الربح: " + (canProfit && data.NSales > 0.005d ? (data.NNet / data.NSales * 100d).ToString("0.0", CultureInfo.InvariantCulture) + "%" : "—") },
                new RecapSlide { Title = "06 · الملخص الحسابي والسيولة (الأرصدة الحالية)", Body = "الصناديق: " + guarded(canCash, data.NCashboxes) +
                    "\nالبنوك: " + guarded(canCash, data.NBanks) + "\nالمحافظ: " + guarded(canCash, data.NWallets) +
                    "\nإجمالي السيولة: " + guarded(canCash, data.NLiquidity) + "\nالبضاعة بالتكلفة: " + guarded(canCost, data.NInventory) +
                    "\nديون العملاء لنا: " + guarded(canCustomers, data.NCustomerDebt) + "\nلنا عند الموردين: " + guarded(canSuppliers, data.NSupplierAdvances) +
                    "\nمستحقات الموردين علينا: " + guarded(canSuppliers, data.NSupplierDue) + "\nرأس المال الحالي: " + guarded(canCapital && canCash && canCost, capital) +
                    "\nرأس المال في الفترة السابقة: " + guarded(canCapital && canCash && canCost, previousCapital) +
                    "\nالفرق: " + guarded(canCapital && canCash && canCost, difference) },
                new RecapSlide { Title = "07 · التوصية", Body = !canProducts || top.Count == 0 ? "سجّل المبيعات والمصروفات أولاً بأول حتى تبقى المؤشرات دقيقة." :
                    "راجع مخزون «" + top[0].Name + "» لأنه الأكثر حركة في هذه الفترة، وقارن أداءه بالفترة القادمة." }
            };
            var label = (monthly ? "الملخص الشهري" : "الملخص الأسبوعي") + ": من " + iso(from) + " إلى " + iso(to);
            return Tuple.Create(label, slides);
        }
    }
}
