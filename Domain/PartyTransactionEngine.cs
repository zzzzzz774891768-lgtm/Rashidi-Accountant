using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Domain
{
    /// <summary>
    /// C# translation of recordBalancedPartyLahuAlayhV39's journal direction rules.
    /// Only builds a balanced TransactionRecord; it never mutates a balance directly.
    /// </summary>
    public static class PartyTransactionEngine
    {
        private static readonly string[] CashLike = { "cashbox", "bank", "wallet" };

        public static JObject Build(IList<JObject> accounts, string targetAccountId, string mode, double amount,
            string counterAccountId, string date, string notes, string userName, string uid, bool isOpening = false)
        {
            accounts = accounts ?? new List<JObject>();
            if (amount <= 0 || Double.IsNaN(amount) || Double.IsInfinity(amount) || amount > 1000000000000d)
                throw new InvalidOperationException("المبلغ يجب أن يكون أكبر من صفر وأقل من الحد المسموح.");
            if (mode != "lahu" && mode != "alayh") throw new InvalidOperationException("نوع الحركة يجب أن يكون lahu أو alayh.");
            var target = accounts.FirstOrDefault(a => S(a, "id") == targetAccountId && Active(a));
            if (target == null) throw new InvalidOperationException("الحساب المحدد غير موجود أو غير نشط.");
            var primaryCash = accounts.FirstOrDefault(a => Active(a) && S(a, "category") == "cashbox");
            var counterId = counterAccountId;
            if (String.IsNullOrWhiteSpace(counterId) || counterId == targetAccountId || !accounts.Any(a => Active(a) && S(a, "id") == counterId))
            {
                counterId = primaryCash != null && S(primaryCash, "id") != targetAccountId
                    ? S(primaryCash, "id")
                    : (accounts.FirstOrDefault(a => Active(a) && S(a, "id") == "ACC-CAP-MAIN" && S(a, "id") != targetAccountId)
                       ?? accounts.FirstOrDefault(a => Active(a) && S(a, "category") == "capital" && S(a, "id") != targetAccountId)) == null
                        ? "" : S(accounts.FirstOrDefault(a => Active(a) && (S(a, "id") == "ACC-CAP-MAIN" || S(a, "category") == "capital") && S(a, "id") != targetAccountId), "id");
            }
            if (String.IsNullOrWhiteSpace(counterId)) throw new InvalidOperationException("لا يوجد حساب مقابل نشط للحركة.");
            var counter = accounts.FirstOrDefault(a => Active(a) && S(a, "id") == counterId);
            var category = S(target, "category");
            var bankWallet = category == "bank" || category == "wallet";
            var isCashOpening = isOpening && CashLike.Contains(category);

            if (isOpening)
            {
                // Mandatory opening-balance counterpart for all account categories.
                counter = accounts.FirstOrDefault(a => Active(a) && S(a, "id") == "ACC-CAP-RETAINED");
                if (counter == null || S(counter, "id") == targetAccountId)
                    throw new InvalidOperationException("حساب الأرباح المحتجزة والأرصدة الافتتاحية (3104) غير متاح؛ لا يمكن ترحيل الرصيد الافتتاحي.");
                counterId = S(counter, "id");
            }

            if (bankWallet && !isOpening && (counter == null || S(counter, "category") != "cashbox"))
            {
                counter = accounts.FirstOrDefault(a => Active(a) && S(a, "category") == "cashbox" && S(a, "id") != targetAccountId);
                if (counter == null) throw new InvalidOperationException("حركات البنك والمحفظة العادية يجب أن تقابل صندوقاً نشطاً.");
                counterId = S(counter, "id");
            }
            if (isCashOpening && (counter == null || S(counter, "id") != "ACC-CAP-RETAINED"))
                throw new InvalidOperationException("يجب أن يقابل الرصيد الافتتاحي للصندوق حساب الأرباح المحتجزة (3104).");

            var effectiveMode = isCashOpening ? "lahu" : bankWallet && !isOpening ? (mode == "alayh" ? "lahu" : "alayh") : mode;
            var isLahu = effectiveMode == "lahu";
            var creditNature = S(target, "nature") == "credit";
            var counterIsCash = counter != null && CashLike.Contains(S(counter, "category"));
            var lines = new JArray();
            Action<string, double, double, string> add = (id, debit, credit, memo) => lines.Add(new JObject {
                ["accountId"] = id, ["debit"] = debit, ["credit"] = credit, ["memo"] = memo ?? ""
            });
            string type, label;
            bool supplierCash = false;

            if (CashLike.Contains(category))
            {
                var contra = counterId == targetAccountId ? "ACC-CAP-MAIN" : counterId;
                if (isLahu)
                {
                    type = isOpening ? "opening" : "voucher_receipt";
                    label = isOpening ? "رصيد افتتاحي (له)" : bankWallet && mode == "alayh" ? "إيداع / تحويل من الصندوق إلى البنك/المحفظة (عليه)" : "سند قبض / قيد (له)";
                    add(targetAccountId, amount, 0, String.IsNullOrWhiteSpace(notes) ? label : notes);
                    add(contra, 0, amount, String.IsNullOrWhiteSpace(notes) ? "مقابل " + label : notes);
                }
                else
                {
                    type = isOpening ? "opening" : "voucher_payment";
                    label = isOpening ? "رصيد افتتاحي (عليه)" : bankWallet && mode == "lahu" ? "سحب / تحويل من البنك/المحفظة إلى الصندوق (له)" : "سند صرف / قيد (عليه)";
                    add(contra, amount, 0, String.IsNullOrWhiteSpace(notes) ? "مقابل " + label : notes);
                    add(targetAccountId, 0, amount, String.IsNullOrWhiteSpace(notes) ? label : notes);
                }
            }
            else if (category == "expense" || category == "daily_expense")
            {
                if (!isLahu)
                {
                    type = isOpening ? "opening" : category == "daily_expense" ? "daily_expense" : "expense";
                    label = isOpening ? "رصيد افتتاحي (مصروف)" : "مصروف — " + S(target, "name");
                    add(targetAccountId, amount, 0, String.IsNullOrWhiteSpace(notes) ? label : notes);
                    add(counterId, 0, amount, String.IsNullOrWhiteSpace(notes) ? "الطرف المقابل لـ " + label : notes);
                }
                else
                {
                    type = isOpening ? "opening" : "expense_refund";
                    label = isOpening ? "رصيد افتتاحي (استرداد مصروف)" : "استرداد مصروف — " + S(target, "name");
                    add(counterId, amount, 0, String.IsNullOrWhiteSpace(notes) ? "الطرف المقابل لـ " + label : notes);
                    add(targetAccountId, 0, amount, String.IsNullOrWhiteSpace(notes) ? label : notes);
                }
            }
            else if (!creditNature)
            {
                supplierCash = counterIsCash;
                if (isLahu)
                {
                    type = isOpening ? "opening" : "customer_payout";
                    label = isOpening ? "رصيد افتتاحي (له)" : "قيد لـه — " + S(target, "name");
                    add(targetAccountId, amount, 0, String.IsNullOrWhiteSpace(notes) ? label + " (التزام له)" : notes);
                    add(counterId, 0, amount, String.IsNullOrWhiteSpace(notes) ? "الطرف المقابل لـ " + label : notes);
                }
                else
                {
                    type = isOpening ? "opening" : "customer_payment";
                    label = isOpening ? "رصيد افتتاحي (عليه)" : "قيد عليـه — " + S(target, "name");
                    add(counterId, amount, 0, String.IsNullOrWhiteSpace(notes) ? "الطرف المقابل لـ " + label : notes);
                    add(targetAccountId, 0, amount, String.IsNullOrWhiteSpace(notes) ? label + " (أصل عليه)" : notes);
                }
            }
            else
            {
                if (isLahu)
                {
                    type = isOpening ? "opening" : category == "supplier" ? "supplier_credit_lahu" : "capital_add";
                    label = isOpening ? "رصيد افتتاحي (له)" : "قيد لـه — " + S(target, "name");
                    add(counterId, amount, 0, String.IsNullOrWhiteSpace(notes) ? "الطرف المقابل لـ " + label : notes);
                    add(targetAccountId, 0, amount, String.IsNullOrWhiteSpace(notes) ? label + " (له)" : notes);
                }
                else
                {
                    type = isOpening ? "opening" : category == "supplier" ? "supplier_payment" : "capital_withdraw";
                    label = isOpening ? "رصيد افتتاحي (عليه)" : "قيد عليـه — " + S(target, "name");
                    add(targetAccountId, amount, 0, String.IsNullOrWhiteSpace(notes) ? label + " (عليه)" : notes);
                    add(counterId, 0, amount, String.IsNullOrWhiteSpace(notes) ? "الطرف المقابل لـ " + label : notes);
                }
            }

            if (!DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines)) throw new InvalidOperationException("القيد المحاسبي غير متوازن؛ تم إلغاء العملية.");
            DateTime d;
            if (!DateTime.TryParseExact(date ?? "", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out d))
                throw new InvalidOperationException("التاريخ يجب أن يكون بصيغة yyyy-MM-dd.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var suffix = Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
            return new JObject {
                ["id"] = "TX-" + now + "-" + suffix, ["date"] = d.ToString("yyyy-MM-dd"), ["time"] = DateTime.Now.ToString("HH:mm:ss"),
                ["timestamp"] = now, ["type"] = type, ["typeLabel"] = label,
                ["fromAccountId"] = isLahu ? counterId : targetAccountId, ["toAccountId"] = isLahu ? targetAccountId : counterId,
                ["partyId"] = targetAccountId, ["counterAccountId"] = counterId, ["amount"] = MoneyMath.Round((decimal)amount),
                ["description"] = String.IsNullOrWhiteSpace(notes) ? label + " — " + S(target, "name") : notes,
                ["user"] = userName ?? "", ["createdByUid"] = uid ?? "", ["docRef"] = "VCH-" + suffix.Substring(0, 6),
                ["invoiceId"] = JValue.CreateNull(), ["dailyClosingId"] = JValue.CreateNull(), ["djEntryId"] = JValue.CreateNull(),
                ["lahuAlayhMode"] = bankWallet && !isOpening ? mode : effectiveMode,
                ["supplierCashLahuAlayhV39"] = supplierCash, ["syncStatus"] = "pending", ["lines"] = lines,
                ["isArchived"] = false, ["isDeleted"] = false, ["annualClosingId"] = JValue.CreateNull(), ["closedFiscalYear"] = JValue.CreateNull(), ["updatedAt"] = now
            };
        }

        private static bool Active(JObject a) { return a != null && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived") && (a["active"] == null || MoneyMath.B(a, "active")); }
        private static string S(JObject o, string k) { return o == null || o[k] == null || o[k].Type == JTokenType.Null ? "" : o[k].ToString(); }
    }
}
