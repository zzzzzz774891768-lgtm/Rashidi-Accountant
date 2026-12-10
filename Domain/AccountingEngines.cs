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
        public static double Safe(JToken token) { double x; return Double.TryParse(token == null ? "" : token.ToString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out x) && !Double.IsNaN(x) && !Double.IsInfinity(x) ? x : 0d; }
        public static double D(JObject o, string key) { return o == null ? 0d : Safe(o[key]); }
        public static bool B(JObject o, string key) { return o != null && o[key] != null && (o[key].Type == JTokenType.Boolean ? o[key].Value<bool>() : String.Equals(o[key].ToString(), "true", StringComparison.OrdinalIgnoreCase)); }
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
        public static double ComputeSignedLineDelta(JObject account, JObject transaction, double debit, double credit, bool hasCustomerLineInTx, bool? debitPartyOverride = null)
        {
            if (account == null) return 0;
            var category = account["category"]?.ToString() ?? ""; var nature = account["nature"]?.ToString() ?? "debit";
            bool debitParty = debitPartyOverride ?? (category == "customer" || category == "drawings" || (nature == "debit" && category.StartsWith("custom_", StringComparison.Ordinal)));
            var lahuAlayh = transaction?["lahuAlayhMode"] == null || transaction["lahuAlayhMode"].Type == JTokenType.Null;
            bool supplierCash = MoneyMath.B(transaction, "supplierCashLahuAlayhV39");
            if (debitParty && (lahuAlayh || !hasCustomerLineInTx)) return credit - debit;
            if (category == "capital" && hasCustomerLineInTx && !lahuAlayh && (!supplierCash || !String.IsNullOrWhiteSpace(transaction["partyId"]?.ToString()))) return debit - credit;
            if (supplierCash && new[] { "cashbox", "bank", "wallet" }.Contains(category)) return credit - debit;
            if (category == "bank" || category == "wallet") return debit - credit;
            if (nature == "debit") return debit - credit;
            return credit - debit;
        }
        public static Dictionary<string, double> ComputeAccountBalances(IEnumerable<JObject> accounts, IEnumerable<JObject> transactions)
        {
            var list = (accounts ?? Enumerable.Empty<JObject>()).Where(a => a != null).ToList();
            var byId = list.ToDictionary(a => a["id"]?.ToString() ?? "", a => a, StringComparer.Ordinal);
            var balances = list.ToDictionary(a => a["id"]?.ToString() ?? "", a => MoneyMath.D(a, "openingBalance"), StringComparer.Ordinal);
            foreach (var tx in transactions ?? Enumerable.Empty<JObject>())
            {
                if (MoneyMath.B(tx, "isDeleted") || MoneyMath.B(tx, "isArchived")) continue;
                var lines = tx["lines"] as JArray; if (lines == null) continue;
                bool hasCustomer = lines.OfType<JObject>().Any(l => { JObject a; return byId.TryGetValue(l["accountId"]?.ToString() ?? "", out a) && (a["category"]?.ToString() == "customer" || a["category"]?.ToString() == "customers"); });
                foreach (var line in lines.OfType<JObject>())
                {
                    var id = line["accountId"]?.ToString() ?? ""; JObject account;
                    if (!byId.TryGetValue(id, out account) || !balances.ContainsKey(id)) continue;
                    var delta = ComputeSignedLineDelta(account, tx, MoneyMath.D(line, "debit"), MoneyMath.D(line, "credit"), hasCustomer);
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
                if (id.Length == 0 || qty <= 0) return "كل مكون يجب أن يكون صنفاً أساسياً وكمية سحب أكبر من الصفر.";
                if (id == currentProductId) return "لا يمكن إضافة الصنف المركّب إلى مكوناته.";
                var p = products.FirstOrDefault(x => x["id"]?.ToString() == id && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived"));
                if (p == null) return "أحد مكونات الصنف غير موجود.";
                if (MoneyMath.B(p, "isComposite")) return "لا يمكن استخدام صنف مركّب كمكون أساسي.";
            }
            return null;
        }
        public static double ResolveCost(JObject product, IList<JObject> products, JObject store)
        {
            var comps = product?["compositeComponents"] as JArray; if (comps == null) return DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, store);
            double total = 0; foreach (var c in comps.OfType<JObject>()) { var p = products.FirstOrDefault(x => x["id"]?.ToString() == c["productId"]?.ToString()); if (p == null) return 0; total += MoneyMath.D(c, "quantity") * DoubleEntryAndBalanceEngine.ResolveProductUnitCost(p, store); } return total;
        }
        public static double AvailableQuantity(JObject product, IList<JObject> products, string warehouseId)
        {
            if (!MoneyMath.B(product, "isComposite")) return WarehouseQty(product, warehouseId);
            var comps = product["compositeComponents"] as JArray; if (comps == null || comps.Count == 0) return 0;
            var possible = new List<double>(); foreach (var c in comps.OfType<JObject>()) { var p = products.FirstOrDefault(x => x["id"]?.ToString() == c["productId"]?.ToString()); var q = MoneyMath.D(c, "quantity"); if (p == null || q <= 0) return 0; possible.Add(Math.Floor((WarehouseQty(p, warehouseId) + 1e-9) / q)); } return possible.Count == 0 ? 0 : possible.Min();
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
            var map = p?["warehouseQty"] as JObject;
            if (map != null && map[warehouseId] != null) return MoneyMath.Safe(map[warehouseId]);
            return warehouseId == "WH-MAIN" ? MoneyMath.D(p, "currentQty") : 0d;
        }
    }
}
