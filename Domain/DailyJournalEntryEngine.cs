using System;
using System.Globalization;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Infrastructure;

namespace Rashidi.Accountant.Windows.Domain
{
    /// <summary>Port of the V31 manual note-only daily journal semantics. Saving/settling does not post cash or ledger transactions.</summary>
    public static class DailyJournalEntryEngine
    {
        public static JObject Build(string id, string name, double amount, string date, string time, string details, JObject existing)
        {
            var cleanName = (name ?? "").Trim(); var cleanDetails = (details ?? "").Trim();
            if (cleanName.Length == 0 || cleanDetails.Length == 0 || Double.IsNaN(amount) || Double.IsInfinity(amount) || amount <= 0)
                throw new InvalidOperationException("أدخل الاسم والتفاصيل ومبلغاً أكبر من صفر.");
            var canonicalDate = ServiceDailyInvoiceEngine.NormalizeDateStrict(date);
            DateTime parsed;
            if (canonicalDate.Length != 10 || !DateTime.TryParseExact(canonicalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                throw new InvalidOperationException("التاريخ مفقود أو غير صالح. أدخل تاريخاً بصيغة yyyy-MM-dd.");
            var normalizedTime = MoneyMath.NormalizeNumericText(time).Trim();
            TimeSpan parsedTime;
            var timeFormats = new[] { @"hh\:mm\:ss", @"h\:mm\:ss", @"hh\:mm", @"h\:mm" };
            if (!TimeSpan.TryParseExact(normalizedTime, timeFormats, CultureInfo.InvariantCulture, out parsedTime) || parsedTime < TimeSpan.Zero || parsedTime >= TimeSpan.FromDays(1))
                throw new InvalidOperationException("الوقت يجب أن يكون بصيغة HH:mm أو HH:mm:ss.");
            canonicalDate = parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var canonicalTime = parsedTime.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var cts = existing != null && MoneyMath.D(existing, "createdAtTimestamp") > 0
                ? (long)MoneyMath.D(existing, "createdAtTimestamp")
                : now;
            var entryId = String.IsNullOrWhiteSpace(id) ? "DJ-" + now + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) : id.Trim();
            var roundedAmount = (double)MoneyMath.Round(amount);
            var wasPaid = existing != null && (MoneyMath.B(existing, "isPaid") || String.Equals(S(existing, "status"), "paid", StringComparison.OrdinalIgnoreCase));
            var previousPaid = existing == null ? 0d : Math.Max(0d, MoneyMath.D(existing, "paidAmount"));
            // Older Android records may only carry isPaid/status and omit paidAmount.
            // Preserve the previously paid amount, but never mark an increased amount as paid automatically.
            if (wasPaid && previousPaid <= 0.005d && existing != null) previousPaid = MoneyMath.D(existing, "amount");
            var paidAmount = Math.Min(roundedAmount, previousPaid);
            var remainingAmount = Math.Max(0d, (double)MoneyMath.Round((roundedAmount - paidAmount)));
            var isPaid = remainingAmount <= 0.005d;
            var existingPaidAt = existing != null && existing["paidAt"] != null && existing["paidAt"].Type != JTokenType.Null ? existing["paidAt"] : null;
            var existingPaidDate = existing != null && existing["paidDate"] != null && existing["paidDate"].Type != JTokenType.Null ? existing["paidDate"] : null;
            var todayStr = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var paidAt = isPaid ? (JToken)(existingPaidAt ?? existingPaidDate ?? JValue.CreateString(todayStr)) : JValue.CreateNull();
            var paidDate = isPaid ? (JToken)(existingPaidDate ?? existingPaidAt ?? JValue.CreateString(todayStr)) : JValue.CreateNull();
            return new JObject {
                ["id"] = entryId, ["name"] = cleanName, ["amount"] = roundedAmount,
                ["type"] = "manual_note", ["accountId"] = JValue.CreateNull(), ["txId"] = JValue.CreateNull(),
                ["settlementTxId"] = existing == null ? JValue.CreateNull() : (JToken)(existing["settlementTxId"] ?? JValue.CreateNull()),
                ["status"] = isPaid ? "paid" : paidAmount > 0.005d ? "partially_paid" : "unpaid", ["isPaid"] = isPaid,
                ["date"] = canonicalDate, ["time"] = canonicalTime, ["paidAt"] = paidAt, ["paidDate"] = paidDate,
                ["paidAmount"] = paidAmount, ["remainingAmount"] = remainingAmount,
                ["paidReceiveAccountId"] = existing == null ? JValue.CreateNull() : (JToken)(existing["paidReceiveAccountId"] ?? JValue.CreateNull()), ["notes"] = cleanDetails, ["details"] = cleanDetails,
                ["isManualNoteV30"] = true, ["isManualJournalEntryV31"] = true, ["isNoteOnly"] = true,
                ["createdAt"] = existing != null && !String.IsNullOrWhiteSpace(S(existing, "createdAt")) ? S(existing, "createdAt") : canonicalDate,
                ["createdAtTimestamp"] = cts, ["updatedAtTimestamp"] = now, ["isArchived"] = false,
                ["isDeleted"] = false, ["updatedAt"] = now
            };
        }
        public static JObject Settle(JObject entry)
        {
            if (entry == null || MoneyMath.B(entry, "isDeleted") || MoneyMath.B(entry, "isArchived")) throw new InvalidOperationException("قيد اليومية غير موجود أو مؤرشف.");
            if (MoneyMath.B(entry, "isPaid") || String.Equals(S(entry, "status"), "paid", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("القيد مسدد مسبقاً.");
            var updated = (JObject)entry.DeepClone(); var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); var date = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            updated["status"] = "paid"; updated["isPaid"] = true; updated["paidAt"] = date; updated["paidDate"] = date;
            updated["paidAmount"] = MoneyMath.D(entry, "amount"); updated["remainingAmount"] = 0d;
            updated["updatedAtTimestamp"] = now; updated["updatedAt"] = now;
            // Deliberately no transaction or account/cashbox mutation: source daily journal is note-only.
            return updated;
        }
        public static JObject Archive(JObject entry)
        {
            if (entry == null) throw new ArgumentNullException("entry");
            var updated = (JObject)entry.DeepClone(); var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            updated["isArchived"] = true; updated["updatedAt"] = now; updated["updatedAtTimestamp"] = now; return updated;
        }
        private static string S(JObject o, string key) { return o == null || o[key] == null ? "" : o[key].ToString(); }
    }
}
