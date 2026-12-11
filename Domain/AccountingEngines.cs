using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Domain
{
    /// <summary>ترجمة مستقلة لبعض الدوال الحسابية النقية من محركات Kotlin. لا تدّعي تغطية كامل محرك Android.</summary>
    public static class MoneyMath
    {
        public static decimal Round(decimal value, int scale = 2) { return Math.Round(value, Math.Max(0, Math.Min(6, scale)), MidpointRounding.AwayFromZero); }
        public static double Safe(JToken token) { double x; return TryParseDoubleInput(token == null ? "" : token.ToString(), out x) ? x : 0d; }
        public static double D(JObject o, string key) { return o == null ? 0d : Safe(o[key]); }
        public static bool B(JObject o, string key) { return o != null && o[key] != null && (o[key].Type == JTokenType.Boolean ? o[key].Value<bool>() : String.Equals(o[key].ToString(), "true", StringComparison.OrdinalIgnoreCase)); }

        /// <summary>Normalizes Arabic/Persian numerals and decimal separators before invariant parsing.</summary>
        public static string NormalizeNumericText(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return String.Empty;
            var chars = value.Trim().ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                var c = chars[i];
                if (c >= '\u0660' && c <= '\u0669') chars[i] = (char)('0' + (c - '\u0660'));
                else if (c >= '\u06F0' && c <= '\u06F9') chars[i] = (char)('0' + (c - '\u06F0'));
                else if (c == '\u066B') chars[i] = '.';       // Arabic decimal separator
                else if (c == '\u066C' || c == '\u2009' || c == '\u202F') chars[i] = ','; // grouping
                else if (c == '\u2212' || c == '\uFE63') chars[i] = '-';
            }
            return new String(chars).Replace("٫", ".").Replace("٬", ",");
        }
        public static bool TryParseDoubleInput(string value, out double result)
        {
            var normalized = NormalizeNumericText(value);
            return Double.TryParse(normalized, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out result) && !Double.IsNaN(result) && !Double.IsInfinity(result);
        }
        public static bool TryParseDecimalInput(string value, out decimal result)
        {
            var normalized = NormalizeNumericText(value);
            return Decimal.TryParse(normalized, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out result);
        }
        public static bool TryParseIntInput(string value, out int result)
        {
            var normalized = NormalizeNumericText(value);
            return Int32.TryParse(normalized, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out result);
        }
    }

    public static class DoubleEntryAndBalanceEngine
    {
        public static double ResolveProductUnitCost(JObject product, JObject store, double fallbackCost = 0)
        {
            if (product == null) return fallbackCost;
            var method = store?["profitMethod"]?.ToString() ?? "weighted_average";
            double last = MoneyMath.D(product, "lastPurchasePrice"), purchase = MoneyMath.D(product, "purchasePrice"), avg = MoneyMath.D(product, "avgCost");
            return method == "last_purchase" ? (last > 0 ? last : purchase > 0 ? purchase : avg > 0 ? avg : fallbackCost) : (avg > 0 ? avg : purchase > 0 ? purchase : fallbackCost);
        }
        public static bool ValidateJournalLinesBalanced(JArray lines)
        {
            if (lines == null || lines.Count < 2) return false;
            decimal debit = 0, credit = 0;
            foreach (var t in lines)
            {
                var l = t as JObject; if (l == null) return false;
                var accountId = l["accountId"]?.ToString(); var d = (decimal)MoneyMath.D(l, "debit"); var c = (decimal)MoneyMath.D(l, "credit");
                if (String.IsNullOrWhiteSpace(accountId) || d < 0 || c < 0 || (d > 0 && c > 0) || (d == 0 && c == 0)) return false;
                debit += d; credit += c;
            }
            return debit > 0 && credit > 0 && Math.Abs(debit - credit) < 0.005m;
        }
        public static bool IsDebitPartyAccount(JObject account)
        {
            if (account == null) return false;
            var category = account["category"] == null ? "" : account["category"].ToString();
            var nature = account["nature"] == null ? "debit" : account["nature"].ToString();
            if (category == "customer" || category == "drawings") return true;
            if (!String.Equals(nature, "debit", StringComparison.OrdinalIgnoreCase)) return false;
            // Android only treats an explicitly custom_* category with debit nature as a debit party.
            // Unknown standard categories must not silently inherit customer/debt sign semantics.
            return category.StartsWith("custom_", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsInvertedDebitPartyTransaction(JObject transaction, IDictionary<string, JObject> accountsById)
        {
            if (transaction == null) return false;
            var supplierCash = MoneyMath.B(transaction, "supplierCashLahuAlayhV39");
            if (supplierCash)
            {
                var partyId = transaction["partyId"] == null ? "" : transaction["partyId"].ToString();
                JObject party;
                var hasCustomerParty = partyId.Length > 0 && accountsById != null && accountsById.TryGetValue(partyId, out party) &&
                    (String.Equals((string)party["category"], "customer", StringComparison.OrdinalIgnoreCase) || String.Equals((string)party["category"], "customers", StringComparison.OrdinalIgnoreCase)) && partyId != "ACC-CUST-CASH";
                if (!hasCustomerParty)
                {
                    var lines = transaction["lines"] as JArray ?? new JArray();
                    hasCustomerParty = lines.OfType<JObject>().Any(line =>
                    {
                        var id = line["accountId"] == null ? "" : line["accountId"].ToString();
                        JObject account;
                        return id.Length > 0 && id != "ACC-CUST-CASH" && accountsById != null && accountsById.TryGetValue(id, out account) &&
                            (String.Equals((string)account["category"], "customer", StringComparison.OrdinalIgnoreCase) || String.Equals((string)account["category"], "customers", StringComparison.OrdinalIgnoreCase));
                    });
                }
                if (hasCustomerParty) return true;
            }
            var mode = transaction["lahuAlayhMode"];
            if (mode == null || mode.Type == JTokenType.Null) return false;
            var explicitPartyId = transaction["partyId"] == null ? "" : transaction["partyId"].ToString();
            JObject explicitParty;
            if (explicitPartyId.Length > 0 && accountsById != null && accountsById.TryGetValue(explicitPartyId, out explicitParty))
                return IsDebitPartyAccount(explicitParty);
            var txLines = transaction["lines"] as JArray ?? new JArray();
            return txLines.OfType<JObject>().Any(line =>
            {
                var id = line["accountId"] == null ? "" : line["accountId"].ToString();
                JObject account;
                return id.Length > 0 && accountsById != null && accountsById.TryGetValue(id, out account) && IsDebitPartyAccount(account);
            });
        }

        public static double ComputeSignedLineDelta(JObject account, JObject transaction, double debit, double credit, bool invertedDebitPartyTransaction, bool? debitPartyOverride = null)
        {
            if (account == null) return 0;
            var category = account["category"] == null ? "" : account["category"].ToString();
            var nature = account["nature"] == null ? "debit" : account["nature"].ToString();
            var debitParty = debitPartyOverride ?? IsDebitPartyAccount(account);
            var mode = transaction == null ? null : transaction["lahuAlayhMode"];
            var hasLahuAlayhMode = mode != null && mode.Type != JTokenType.Null;
            var supplierCash = MoneyMath.B(transaction, "supplierCashLahuAlayhV39");
            if (debitParty && (!hasLahuAlayhMode || !invertedDebitPartyTransaction)) return credit - debit;
            if (category == "capital" && invertedDebitPartyTransaction && (!supplierCash || !String.IsNullOrWhiteSpace(transaction == null || transaction["partyId"] == null ? "" : transaction["partyId"].ToString()))) return debit - credit;
            if (supplierCash && (category == "cashbox" || category == "bank" || category == "wallet")) return credit - debit;
            if (category == "bank" || category == "wallet" || String.Equals(nature, "debit", StringComparison.OrdinalIgnoreCase)) return debit - credit;
            return credit - debit;
        }

        public static Dictionary<string, double> ComputeAccountBalances(IEnumerable<JObject> accounts, IEnumerable<JObject> transactions, bool includeArchivedTransactions = false)
        {
            var list = (accounts ?? Enumerable.Empty<JObject>()).Where(a => a != null && !MoneyMath.B(a, "isDeleted")).ToList();
            var byId = list.Where(a => !String.IsNullOrWhiteSpace(a["id"] == null ? "" : a["id"].ToString()))
                .GroupBy(a => a["id"].ToString(), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var txList = (transactions ?? Enumerable.Empty<JObject>()).Where(tx => tx != null && !MoneyMath.B(tx, "isDeleted") && (includeArchivedTransactions || !MoneyMath.B(tx, "isArchived")) && !MoneyMath.B(tx, "openingBalanceAlreadyCarriedForward") && String.IsNullOrWhiteSpace(tx["annualClosingId"] == null ? "" : tx["annualClosingId"].ToString())).ToList();
            var explicitOpeningTargets = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tx in txList)
            {
                var type = tx["type"] == null ? "" : tx["type"].ToString();
                if (!String.Equals(type, "opening", StringComparison.OrdinalIgnoreCase) && !String.Equals(type, "opening_balance", StringComparison.OrdinalIgnoreCase)) continue;
                var targetId = tx["partyId"] == null ? "" : tx["partyId"].ToString();
                if (String.IsNullOrWhiteSpace(targetId))
                {
                    var counterId = tx["counterAccountId"] == null ? "" : tx["counterAccountId"].ToString();
                    var lines = tx["lines"] as JArray ?? new JArray();
                    targetId = lines.OfType<JObject>().Select(line => line["accountId"] == null ? "" : line["accountId"].ToString()).FirstOrDefault(accountId => accountId.Length > 0 && accountId != counterId) ?? "";
                }
                if (targetId.Length > 0) explicitOpeningTargets.Add(targetId);
            }
            var balances = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var pair in byId)
                balances[pair.Key] = explicitOpeningTargets.Contains(pair.Key) ? 0d : MoneyMath.D(pair.Value, "openingBalance");

            foreach (var tx in txList)
            {
                var lines = tx["lines"] as JArray;
                if (lines == null) continue;
                var inverted = IsInvertedDebitPartyTransaction(tx, byId);
                foreach (var line in lines.OfType<JObject>())
                {
                    var id = line["accountId"] == null ? "" : line["accountId"].ToString();
                    JObject account;
                    if (!byId.TryGetValue(id, out account) || !balances.ContainsKey(id)) continue;
                    var delta = ComputeSignedLineDelta(account, tx, MoneyMath.D(line, "debit"), MoneyMath.D(line, "credit"), inverted);
                    balances[id] += delta;
                }
            }
            return balances;
        }
        public static string BalanceStatus(double balance) { return balance > 0.005 ? "له" : balance < -0.005 ? "عليه" : "متزن"; }
    }

    public static class WeightedAverageInventoryEngine
    {
        private const double QtyEpsilon = 1e-6, ValueEpsilon = 0.005, UnitEpsilon = 1e-6;
        public static double? RecalculateAverageCost(double currentQuantity, double currentAverageCost, double quantityDelta, double inventoryValueDelta, bool allowNegativeStock)
        {
            if (Double.IsNaN(currentQuantity) || Double.IsInfinity(currentQuantity) || Double.IsNaN(currentAverageCost) || Double.IsInfinity(currentAverageCost) || Double.IsNaN(quantityDelta) || Double.IsInfinity(quantityDelta) || Double.IsNaN(inventoryValueDelta) || Double.IsInfinity(inventoryValueDelta) || currentAverageCost < -UnitEpsilon) return null;
            if (!allowNegativeStock && currentQuantity < -QtyEpsilon) return null;
            var currentCost = Math.Max(0, currentAverageCost); var currentQty = allowNegativeStock ? currentQuantity : Math.Max(0, currentQuantity);
            var nextQty = (decimal)currentQty + (decimal)quantityDelta;
            if (!allowNegativeStock && nextQty < (decimal)-QtyEpsilon) return null;
            if ((double)nextQty <= QtyEpsilon) return currentCost;
            if (currentQty < -QtyEpsilon && quantityDelta > QtyEpsilon)
            {
                if (inventoryValueDelta < -ValueEpsilon) return allowNegativeStock ? currentCost : (double?)null;
                var incoming = (double)((decimal)Math.Max(0, inventoryValueDelta) / (decimal)quantityDelta);
                return incoming > UnitEpsilon ? incoming : Math.Abs(inventoryValueDelta) <= ValueEpsilon ? 0d : Math.Max(0, incoming);
            }
            var nextValue = (decimal)currentQty * (decimal)currentCost + (decimal)inventoryValueDelta;
            if ((double)nextQty > QtyEpsilon && (double)nextValue < -ValueEpsilon) return allowNegativeStock ? currentCost : (double?)null;
            if ((double)nextValue <= ValueEpsilon) return nextValue > 0 ? Math.Max(0, (double)(nextValue / nextQty)) : 0d;
            return Math.Max(0, (double)(nextValue / nextQty));
        }
        public static double ApplyStockDelta(double currentQuantity, double delta, bool allowNegativeStock)
        {
            if (Double.IsNaN(currentQuantity) || Double.IsInfinity(currentQuantity)) return 0;
            if (Double.IsNaN(delta) || Double.IsInfinity(delta)) return currentQuantity;
            var v = (double)MoneyMath.Round((decimal)currentQuantity + (decimal)delta, 6);
            return allowNegativeStock ? v : Math.Max(0, v);
        }
        public static double ComputePurchaseReturnCostValue(double subtotal, double discount, double tax, bool taxIncluded, double originalQty, double originalLineTotal, double returnQty)
        {
            if (originalQty <= QtyEpsilon || returnQty <= QtyEpsilon) return 0;
            decimal ratio = 1m;
            if (subtotal > QtyEpsilon)
            {
                var numerator = (decimal)subtotal - (decimal)Math.Max(0, discount) - (taxIncluded ? (decimal)Math.Max(0, tax) : 0m);
                ratio = numerator > 0 ? numerator / (decimal)subtotal : 0m;
            }
            return (double)MoneyMath.Round((decimal)Math.Max(0, originalLineTotal) / (decimal)originalQty * (decimal)returnQty * ratio, 6);
        }
        public static double ComputeSaleReturnCostValue(double unitCost, double returnQty)
        {
            if (unitCost <= UnitEpsilon || returnQty <= QtyEpsilon) return 0;
            return (double)MoneyMath.Round((decimal)Math.Max(0, unitCost) * (decimal)returnQty, 6);
        }
    }

    public static class CompositeProductEngine
    {
        public static string ValidateComponents(JArray components, IList<JObject> products, string currentProductId = "")
        {
            if (components == null || components.Count == 0) return "أضف مكوناً أساسياً واحداً على الأقل للصنف المركّب.";
            var ids = components.OfType<JObject>().Select(x => x["productId"]?.ToString() ?? "").ToList();
            if (ids.Where(x => x.Length > 0).Distinct().Count() != ids.Count) return "لا تكرر المكون نفسه أكثر من مرة؛ اجمع كميته في سطر واحد.";
            foreach (var c in components.OfType<JObject>())
            {
                var id = c["productId"]?.ToString() ?? ""; var qty = MoneyMath.D(c, "quantity");
                if (id.Length == 0 || Double.IsNaN(qty) || Double.IsInfinity(qty) || qty <= 0) return "كل مكون يجب أن يكون صنفاً أساسياً وكمية سحب صحيحة أكبر من الصفر.";
                if (id == currentProductId) return "لا يمكن إضافة الصنف المركّب إلى مكوناته.";
                var p = products.FirstOrDefault(x => x["id"]?.ToString() == id && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived"));
                if (p == null) return "أحد مكونات الصنف غير موجود.";
                if (MoneyMath.B(p, "isComposite")) return "لا يمكن استخدام صنف مركّب كمكون أساسي.";
            }
            return null;
        }
        public static double ResolveCost(JObject product, IList<JObject> products, JObject store)
        {
            if (product == null) return 0d;
            if (!MoneyMath.B(product, "isComposite")) return DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, store);
            var comps = product["compositeComponents"] as JArray;
            if (comps == null || !String.IsNullOrWhiteSpace(ValidateComponents(comps, products, (string)product["id"]))) return 0d;
            double total = 0d;
            foreach (var c in comps.OfType<JObject>())
            {
                var p = products.FirstOrDefault(x => String.Equals(x["id"]?.ToString(), c["productId"]?.ToString(), StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isComposite"));
                if (p == null) return 0d;
                total += MoneyMath.D(c, "quantity") * DoubleEntryAndBalanceEngine.ResolveProductUnitCost(p, store);
            }
            return Double.IsNaN(total) || Double.IsInfinity(total) ? 0d : total;
        }
        public static double AvailableQuantity(JObject product, IList<JObject> products, string warehouseId)
        {
            if (product == null || MoneyMath.B(product, "isDeleted") || MoneyMath.B(product, "isArchived")) return 0d;
            if (!MoneyMath.B(product, "isComposite")) return WarehouseQty(product, warehouseId);
            var comps = product["compositeComponents"] as JArray; if (comps == null || comps.Count == 0) return 0d;
            var possible = new List<double>();
            foreach (var c in comps.OfType<JObject>())
            {
                var p = products.FirstOrDefault(x => String.Equals(x["id"]?.ToString(), c["productId"]?.ToString(), StringComparison.Ordinal) && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived") && !MoneyMath.B(x, "isComposite"));
                var q = MoneyMath.D(c, "quantity");
                if (p == null || q <= 0d || Double.IsNaN(q) || Double.IsInfinity(q)) return 0d;
                possible.Add(Math.Floor((WarehouseQty(p, warehouseId) + 1e-9) / q));
            }
            return possible.Count == 0 ? 0d : possible.Min();
        }
        public static Dictionary<string, double> AggregateStockRequirements(IEnumerable<JObject> invoiceItems, IList<JObject> products)
        {
            var result = new Dictionary<string, double>(StringComparer.Ordinal); var byId = products.ToDictionary(p => p["id"]?.ToString() ?? "", p => p, StringComparer.Ordinal);
            foreach (var item in invoiceItems ?? Enumerable.Empty<JObject>())
            {
                var id = item["productId"]?.ToString() ?? ""; var qty = MoneyMath.D(item, "qty"); JObject p;
                if (byId.TryGetValue(id, out p) && MoneyMath.B(p, "isComposite"))
                { foreach (var c in (p["compositeComponents"] as JArray ?? new JArray()).OfType<JObject>()) { var cid = c["productId"]?.ToString() ?? ""; double v; result.TryGetValue(cid, out v); result[cid] = v + qty * MoneyMath.D(c, "quantity"); } }
                else { double v; result.TryGetValue(id, out v); result[id] = v + qty; }
            }
            return result;
        }
        private static double WarehouseQty(JObject p, string warehouseId)
        {
            // Android CompositeProductEngine uses currentQty for the ALL scope; a warehouse
            // map is only consulted when a specific warehouse is selected.
            if (String.Equals(warehouseId, "ALL", StringComparison.OrdinalIgnoreCase))
                return Math.Max(0d, MoneyMath.D(p, "currentQty"));
            var map = p?["warehouseQty"] as JObject;
            if (map != null && map[warehouseId] != null) return Math.Max(0d, MoneyMath.Safe(map[warehouseId]));
            return warehouseId == "WH-MAIN" ? Math.Max(0d, MoneyMath.D(p, "currentQty")) : 0d;
        }
    }
}
