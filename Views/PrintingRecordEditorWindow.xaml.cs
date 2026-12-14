using System;
using System.Globalization;
using System.Windows;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class PrintingRecordEditorWindow : Window
    {
        private readonly JObject _existing;
        public JObject Record { get; private set; }
        public PrintingRecordEditorWindow(JObject existing = null)
        {
            InitializeComponent();
            _existing = existing == null ? null : (JObject)existing.DeepClone();
            dpDate.SelectedDate = DateTime.Today;
            if (_existing != null)
            {
                txtPrice.Text = Money(_existing["price"]);
                txtPaperCount.Text = Math.Max(1, (int?)_existing["paperCount"] ?? 1).ToString(CultureInfo.InvariantCulture);
                txtNotes.Text = (string)_existing["notes"] ?? String.Empty;
                DateTime date; if (DateTime.TryParse((string)_existing["date"], CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) dpDate.SelectedDate = date;
            }
        }
        private static string Money(JToken token) { return token == null ? "0" : token.ToString(); }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                decimal price; int papers;
                if (!MoneyMath.TryParseDecimalInput(txtPrice.Text, out price) || price <= 0m)
                    throw new InvalidOperationException("المبلغ يجب أن يكون أكبر من صفر.");
                if (!MoneyMath.TryParseIntInput(txtPaperCount.Text, out papers) || papers < 1)
                    throw new InvalidOperationException("عدد الأوراق يجب أن يكون واحداً على الأقل.");
                Record = _existing == null ? new JObject() : (JObject)_existing.DeepClone();
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (_existing == null) Record["id"] = "PRN-" + now.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
                Record["price"] = Decimal.ToDouble(Math.Round(price, 2, MidpointRounding.AwayFromZero));
                Record["paperCount"] = papers; Record["notes"] = txtNotes.Text.Trim();
                Record["date"] = (dpDate.SelectedDate ?? DateTime.Today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                Record["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                Record["dailyInvoiceId"] = "INV-PRG-DAILY-" + (string)Record["date"];
                Record["isDeleted"] = false; Record["updatedAt"] = now;
                DialogResult = true;
            }
            catch (Exception ex) { txtError.Text = "تعذّر حفظ البيانات: تحقّق من الحقول المطلوبة ثم حاول مرة أخرى."; Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("حفظ بيانات", ex, txtError.Text); }
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
    }
}
