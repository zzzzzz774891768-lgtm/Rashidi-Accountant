using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Infrastructure;

namespace Rashidi.Accountant.Windows.Domain
{
    /// <summary>
    /// Builds the Android-compatible daily programming/printing invoice from its source records.
    /// The invoice and its balanced journal transaction are always rebuilt from source records;
    /// they are never incrementally appended, which prevents duplicate invoice lines.
    /// </summary>
    public static class ServiceDailyInvoiceEngine
    {
        public static string NormalizeDateStrict(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return String.Empty;
            var chars = value.Trim().ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (chars[i] >= '\u0660' && chars[i] <= '\u0669') chars[i] = (char)('0' + (chars[i] - '\u0660'));
                else if (chars[i] >= '\u06F0' && chars[i] <= '\u06F9') chars[i] = (char)('0' + (chars[i] - '\u06F0'));
            }
            var raw = new string(chars);
            DateTime parsed;
            if (DateTime.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out parsed))
                return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            // Accept known ISO timestamps only. Do not use culture-dependent TryParse for
            // ambiguous values such as 03/04/2026 or corrupt/blank input.
            var isoFormats = new[] {
                "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
                "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
                "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF"
            };
            DateTimeOffset offsetValue;
            var offsetFormats = new[] { "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK" };
            if (DateTimeOffset.TryParseExact(raw, offsetFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out offsetValue))
                return raw.Substring(0, 10);
            if (DateTime.TryParseExact(raw, isoFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out parsed))
                return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return String.Empty;
        }

        public static string NormalizeDate(string value)
        {
            // Empty and malformed dates remain empty. Callers that create dated records
            // must validate explicitly instead of silently assigning today's date.
            return NormalizeDateStrict(value);
        }

        public static IList<LocalMutation> BuildMutations(string date, IEnumerable<JObject> serviceOrders,
            IEnumerable<JObject> printingRecords, IEnumerable<JObject> accounts, IEnumerable<JObject> invoices,
            IEnumerable<JObject> transactions, JObject store, string userName)
        {
            var cleanDate = NormalizeDateStrict(date);
            if (cleanDate.Length != 10) throw new InvalidOperationException("تاريخ تجميع خدمات اليوم غير صالح؛ لم يتم إنشاء فاتورة أو قيد بتاريخ بديل.");
            var invoiceId = "INV-PRG-DAILY-" + cleanDate;
            var transactionId = "TX-PRG-DAILY-" + cleanDate;
            var invoiceList = (invoices ?? Enumerable.Empty<JObject>()).Where(x => x != null).ToList();
            var transactionList = (transactions ?? Enumerable.Empty<JObject>()).Where(x => x != null).ToList();
            var accountList = (accounts ?? Enumerable.Empty<JObject>()).Where(x => x != null &&
                !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && (x["active"] == null || MoneyMath.B(x, "active"))).ToList();

            var items = new JArray();
            foreach (var order in (serviceOrders ?? Enumerable.Empty<JObject>()).Where(x => x != null))
            {
                if (MoneyMath.B(order, "isDeleted") || MoneyMath.B(order, "isArchived") ||
                    !String.Equals((string)order["status"], "delivered", StringComparison.OrdinalIgnoreCase)) continue;
                var serviceDate = NormalizeDate(String.IsNullOrWhiteSpace((string)order["deliveredDate"]) ? (string)order["date"] : (string)order["deliveredDate"]);
                var price = MoneyMath.D(order, "price");
                var qty = Math.Max(1, (int)Math.Round(MoneyMath.D(order, "qty")));
                if (serviceDate != cleanDate || price <= 0) continue;
                var orderId = (string)order["id"] ?? String.Empty;
                var customer = (string)order["custName"] ?? String.Empty;
                var category = (string)order["category"] ?? "خدمة";
                var title = (string)order["title"] ?? String.Empty;
                var itemName = "خدمة: " + category + (title.Length == 0 ? String.Empty : " - " + title) +
                    (customer.Length == 0 ? String.Empty : " (" + customer + ")");
                items.Add(new JObject
                {
                    ["productId"] = "SRV-ITEM-" + orderId, ["name"] = itemName, ["unit"] = "خدمة",
                    ["qty"] = qty, ["price"] = price, ["cost"] = 0d, ["discount"] = 0d,
                    ["total"] = Math.Round(price * qty, 2, MidpointRounding.AwayFromZero),
                    ["sourceRecordId"] = orderId, ["sourceType"] = "service_order", ["barcode"] = String.Empty
                });
            }

            foreach (var record in (printingRecords ?? Enumerable.Empty<JObject>()).Where(x => x != null))
            {
                if (MoneyMath.B(record, "isDeleted") || MoneyMath.B(record, "isArchived")) continue;
                var recordDate = NormalizeDate((string)record["date"]);
                var price = MoneyMath.D(record, "price");
                if (recordDate != cleanDate || price <= 0) continue;
                var id = (string)record["id"] ?? String.Empty;
                var papers = Math.Max(1, (int)Math.Round(MoneyMath.D(record, "paperCount")));
                var notes = (string)record["notes"] ?? String.Empty;
                items.Add(new JObject
                {
                    ["productId"] = "PRN-ITEM-" + id,
                    ["name"] = "طباعة وتصوير (" + papers.ToString(CultureInfo.InvariantCulture) + " ورقة)" +
                        (notes.Length == 0 ? String.Empty : " - " + notes),
                    ["unit"] = "عملية", ["qty"] = 1d, ["price"] = price, ["cost"] = 0d,
                    ["discount"] = 0d, ["total"] = Math.Round(price, 2, MidpointRounding.AwayFromZero),
                    ["sourceRecordId"] = id, ["sourceType"] = "printing_copy", ["barcode"] = String.Empty
                });
            }

            var changes = new List<LocalMutation>();
            if (items.Count == 0)
            {
                if (invoiceList.Any(x => (string)x["id"] == invoiceId)) changes.Add(LocalMutation.Delete("invoices", invoiceId));
                if (transactionList.Any(x => (string)x["id"] == transactionId)) changes.Add(LocalMutation.Delete("transactions", transactionId));
                return changes;
            }

            var total = Math.Round(items.OfType<JObject>().Sum(x => MoneyMath.D(x, "total")), 2, MidpointRounding.AwayFromZero);
            var cashId = ResolveCashbox(accountList, store);
            if (!accountList.Any(x => (string)x["id"] == cashId && (string)x["category"] == "cashbox"))
                throw new InvalidOperationException("لا يوجد صندوق نقدي نشط لترحيل إيرادات خدمات اليوم. اختر صندوقاً افتراضياً نشطاً من الإعدادات.");
            if (!accountList.Any(x => (string)x["id"] == "ACC-REV-SALES"))
                throw new InvalidOperationException("حساب إيرادات المبيعات النظامي 4101 غير موجود أو غير نشط؛ لم تُحفظ فاتورة خدمات اليوم.");
            if (!accountList.Any(x => (string)x["id"] == "ACC-CUST-CASH"))
                throw new InvalidOperationException("حساب العميل النقدي العام 1200 غير موجود أو غير نشط؛ لم تُحفظ فاتورة خدمات اليوم.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            var invoice = new JObject
            {
                ["id"] = invoiceId, ["number"] = "SRV-" + cleanDate, ["kind"] = "sale",
                ["isWholesaleSaleV31"] = false, ["isProgrammingAndPrintingDailyInvoiceV31"] = true,
                ["date"] = cleanDate, ["time"] = time, ["partyId"] = "ACC-CUST-CASH",
                ["partyName"] = "عميل نقدي عام", ["paymentMethod"] = "cash", ["receiveAccountId"] = cashId,
                ["warehouseId"] = "WH-MAIN", ["items"] = items, ["subtotal"] = total,
                ["discount"] = 0d, ["tax"] = 0d, ["taxIncluded"] = false, ["total"] = total,
                ["paidAmount"] = total, ["remainingAmount"] = 0d, ["totalCost"] = 0d,
                ["grossProfit"] = total, ["txId"] = transactionId, ["paymentTxId"] = transactionId,
                ["status"] = "active", ["notes"] = "فاتورة خدمات اليوم الموحدة (البرمجة + الصيانة + الطباعة + التصوير) لتاريخ " + cleanDate,
                ["createdBy"] = userName ?? String.Empty, ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now
            };
            var lines = new JArray
            {
                new JObject { ["accountId"] = cashId, ["debit"] = total, ["credit"] = 0d, ["memo"] = "تحصيل نقدي خدمات اليوم " + cleanDate },
                new JObject { ["accountId"] = "ACC-REV-SALES", ["debit"] = 0d, ["credit"] = total, ["memo"] = "إيرادات خدمات البرمجة والطباعة " + cleanDate }
            };
            var transaction = new JObject
            {
                ["id"] = transactionId, ["date"] = cleanDate, ["time"] = time,
                ["type"] = "sale_invoice", ["typeLabel"] = "فاتورة مبيعات خدمات اليوم",
                ["fromAccountId"] = "ACC-REV-SALES", ["toAccountId"] = cashId,
                ["partyId"] = "ACC-CUST-CASH", ["amount"] = total,
                ["description"] = "إجمالي فاتورة خدمات اليوم (برمجة وصيانة وطباعة وتصوير) #" + cleanDate,
                ["user"] = userName ?? String.Empty, ["docRef"] = "SRV-" + cleanDate,
                ["invoiceId"] = invoiceId, ["lines"] = lines,
                ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now
            };
            if (!DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines))
                throw new InvalidOperationException("تعذر إنشاء قيد خدمات اليوم المتوازن؛ لم يتم حفظ السجلات.");
            changes.Add(LocalMutation.Upsert("invoices", invoiceId, invoice));
            changes.Add(LocalMutation.Upsert("transactions", transactionId, transaction));
            return changes;
        }

        private static string ResolveCashbox(IList<JObject> accounts, JObject store)
        {
            var preferred = (string)store?["defaultCashboxId"];
            var candidate = accounts.FirstOrDefault(x => (string)x["id"] == preferred && (string)x["category"] == "cashbox");
            if (candidate == null) candidate = accounts.FirstOrDefault(x => (string)x["id"] == "ACC-CASH-MAIN" && (string)x["category"] == "cashbox");
            if (candidate == null) candidate = accounts.FirstOrDefault(x => (string)x["category"] == "cashbox");
            if (candidate == null) throw new InvalidOperationException("لا يوجد أي صندوق نقدي نشط في دليل الحسابات.");
            return (string)candidate["id"];
        }
    }
}
