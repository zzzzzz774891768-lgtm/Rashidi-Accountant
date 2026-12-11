using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class InvoiceReturnWindow : Window
    {
        private readonly JObject _invoice;
        private readonly ObservableCollection<InvoiceReturnLine> _lines = new ObservableCollection<InvoiceReturnLine>();
        public System.Collections.Generic.IDictionary<string, double> RequestedQuantities { get; private set; }

        public InvoiceReturnWindow(JObject invoice)
        {
            if (invoice == null) throw new ArgumentNullException("invoice");
            _invoice = (JObject)invoice.DeepClone();
            InitializeComponent();
            var kind = _invoice["kind"] == null ? "sale" : _invoice["kind"].ToString();
            var items = (_invoice["items"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            var returned = _invoice["returnedQuantities"] as JObject ?? new JObject();
            foreach (var group in items.GroupBy(x => x["productId"] == null ? String.Empty : x["productId"].ToString()).Where(x => x.Key.Length > 0))
            {
                var qty = group.Sum(x => MoneyMath.D(x, "qty"));
                var done = MoneyMath.D(returned, group.Key);
                var available = Math.Max(0d, qty - done);
                _lines.Add(new InvoiceReturnLine
                {
                    ProductId = group.Key,
                    Name = group.First()["name"] == null ? group.Key : group.First()["name"].ToString(),
                    OriginalQuantity = qty,
                    AlreadyReturned = done,
                    ReturnableQuantity = available,
                    ReturnNow = available
                });
            }
            var total = MoneyMath.D(_invoice, "total");
            var remaining = MoneyMath.D(_invoice, "remainingAmount");
            var paid = MoneyMath.D(_invoice, "paidAmount");
            txtInvoiceSummary.Text = (kind == "purchase" ? "فاتورة مشتريات" : "فاتورة مبيعات") + " رقم " + (_invoice["number"]?.ToString() ?? _invoice["id"]?.ToString()) +
                "  •  " + (_invoice["date"]?.ToString() ?? "") + "  •  الإجمالي " + total.ToString("N2") + "  •  المدفوع " + paid.ToString("N2") + "  •  المتبقي " + remaining.ToString("N2");
            gridLines.ItemsSource = _lines;
            gridLines.CellEditEnding += GridLines_CellEditEnding;
            UpdateTotals();
        }

        private void GridLines_CellEditEnding(object sender, System.Windows.Controls.DataGridCellEditEndingEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(UpdateTotals), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void UpdateTotals()
        {
            var count = 0d;
            foreach (var line in _lines) if (line.ReturnNow > 0) count += line.ReturnNow;
            txtReturnTotals.Text = "إجمالي الكميات المختارة: " + count.ToString("N3");
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            gridLines.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Cell, true);
            gridLines.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true);
            foreach (var line in _lines)
            {
                if (Double.IsNaN(line.ReturnNow) || Double.IsInfinity(line.ReturnNow) || line.ReturnNow < 0 || line.ReturnNow > line.ReturnableQuantity + 0.000001d)
                {
                    MessageBox.Show("تحقق من كمية الإرجاع للصنف «" + line.Name + "». يجب ألا تكون سالبة أو أكبر من الكمية المتبقية.", "كمية مرتجع غير صحيحة", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            RequestedQuantities = _lines.Where(x => x.ReturnNow > 0.000001d).ToDictionary(x => x.ProductId, x => x.ReturnNow, StringComparer.Ordinal);
            if (RequestedQuantities.Count == 0)
            {
                MessageBox.Show("أدخل كمية واحدة على الأقل لإرجاعها.", "لا توجد كميات", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            DialogResult = true;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
    }

    public sealed class InvoiceReturnLine
    {
        public string ProductId { get; set; }
        public string Name { get; set; }
        public double OriginalQuantity { get; set; }
        public double AlreadyReturned { get; set; }
        public double ReturnableQuantity { get; set; }
        public double ReturnNow { get; set; }
    }
}
