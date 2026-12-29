using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Domain
{
    public sealed class DailyCustomerRow
    {
        public JObject Entry;
        public List<JObject> Movements = new List<JObject>();
        public string Name, Details, Mode, Date, Direction;
        public decimal Original, AlayhTotal, LahuTotal, Paid, Remaining;
        public bool IsSettled { get { return Direction == "settled"; } }
        public string Status
        {
            get { return IsSettled ? "مسدد كامل" : Direction == "lahu" ? "له" : Paid > 0m ? "سداد جزئي - عليه" : "عليه"; }
        }
    }

    /// <summary>العملاء اليوميون بنفس معرفات وصيغ تطبيق أندرويد (DailyCustomersMeta).</summary>
    public static class DailyCustomersEngine
    {
        public const string AccountId = "ACC-DAILY-CUSTOMERS";
        public const string AccountCode = "1109";
        public const string AccountName = "العملاء اليوميين";
        public const string EntryDocRef = "DCUST_ENTRY";
        public const string PayDocRefPrefix = "DCUST_PAY:";
        public const string SaleDocRefPrefix = "DCUST_SALE:";
        public const string CashAccountId = "ACC-CASH-MAIN";
        public const string CapitalAccountId = "ACC-CAP-MAIN";
        public const string SalesAccountId = "ACC-REV-SALES";

        public static bool IsDailyCustomerTransaction(JObject tx)
        {
            var docRef = tx == null ? "" : (string)tx["docRef"] ?? "";
            return docRef == EntryDocRef || docRef.StartsWith(PayDocRefPrefix, StringComparison.Ordinal);
        }

        public static void ParseDescription(string description, out string name, out string details)
        {
            var raw = (description ?? "").Trim();
            var index = raw.IndexOf(" | ", StringComparison.Ordinal);
            name = index >= 0 ? raw.Substring(0, index).Trim() : raw;
            details = index >= 0 ? raw.Substring(index + 3).Trim() : "";
            if (name.Length == 0) name = "عميل يومي";
        }

        public static string EntryDescription(string name, string details)
        {
            var n = (name ?? "").Trim(); var d = (details ?? "").Trim();
            return d.Length == 0 ? n : n + " | " + d;
        }

        public static string PaymentDescription(string name, string note, string mode)
        {
            var text = (mode == "alayh" ? "إضافة عليه: " : "سداد: ") + name;
            var n = (note ?? "").Trim();
            return n.Length == 0 ? text : text + " | " + n;
        }

        public static JArray Lines(string debitAccount, string creditAccount, decimal amount, string memo)
        {
            return new JArray(
                new JObject { ["accountId"] = debitAccount, ["debit"] = (double)amount, ["credit"] = 0d, ["memo"] = memo },
                new JObject { ["accountId"] = creditAccount, ["debit"] = 0d, ["credit"] = (double)amount, ["memo"] = memo });
        }

        private static bool Active(JObject tx) { return !MoneyMath.B(tx, "isDeleted") && !MoneyMath.B(tx, "isArchived"); }
        private static decimal Amount(JObject tx) { return MoneyMath.Round(Math.Abs(MoneyMath.D(tx, "amount"))); }
        private static long Stamp(JObject tx) { return (long)MoneyMath.D(tx, "timestamp"); }

        public static List<DailyCustomerRow> BuildRows(IEnumerable<JObject> transactions)
        {
            var active = (transactions ?? Enumerable.Empty<JObject>()).Where(x => x != null && Active(x)).ToList();
            var payments = active.Where(x => ((string)x["docRef"] ?? "").StartsWith(PayDocRefPrefix, StringComparison.Ordinal))
                .ToLookup(x => ((string)x["docRef"]).Substring(PayDocRefPrefix.Length), StringComparer.Ordinal);
            var rows = new List<DailyCustomerRow>();
            foreach (var entry in active.Where(x => (string)x["docRef"] == EntryDocRef)
                .OrderByDescending(x => (string)x["date"] ?? "", StringComparer.Ordinal).ThenByDescending(Stamp))
            {
                var row = new DailyCustomerRow { Entry = entry, Date = (string)entry["date"] ?? "" };
                ParseDescription((string)entry["description"], out row.Name, out row.Details);
                row.Mode = (string)entry["lahuAlayhMode"] == "lahu" ? "lahu" : "alayh";
                row.Original = Amount(entry);
                row.Movements = payments[(string)entry["id"] ?? ""]
                    .OrderByDescending(x => (string)x["date"] ?? "", StringComparer.Ordinal).ThenByDescending(Stamp).ToList();
                var linkedAlayh = row.Movements.Where(x => (string)x["lahuAlayhMode"] == "alayh").Sum(x => Amount(x));
                var linkedLahu = row.Movements.Where(x => (string)x["lahuAlayhMode"] != "alayh").Sum(x => Amount(x));
                row.AlayhTotal = (row.Mode == "alayh" ? row.Original : 0m) + linkedAlayh;
                row.LahuTotal = (row.Mode == "lahu" ? row.Original : 0m) + linkedLahu;
                var net = row.AlayhTotal - row.LahuTotal;
                row.Remaining = Math.Abs(net);
                row.Direction = net > 0.005m ? "alayh" : net < -0.005m ? "lahu" : "settled";
                row.Paid = row.Mode == "alayh" ? linkedLahu : linkedAlayh;
                rows.Add(row);
            }
            return rows;
        }

        /// <summary>يقبل الأرقام العربية والفارسية والفاصلة العشرية العربية.</summary>
        public static string NormalizeDigits(string text)
        {
            var chars = (text ?? "").Trim().ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                var c = chars[i];
                if (c >= '\u0660' && c <= '\u0669') chars[i] = (char)('0' + (c - '\u0660'));
                else if (c >= '\u06F0' && c <= '\u06F9') chars[i] = (char)('0' + (c - '\u06F0'));
                else if (c == '\u066B') chars[i] = '.';
            }
            return new string(chars).Replace("\u066C", "").Replace(",", "");
        }

        public static bool TryParseNumber(string text, out decimal value)
        {
            return Decimal.TryParse(NormalizeDigits(text), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
                && value >= 0m && value <= 999999999999m;
        }
    }
}
