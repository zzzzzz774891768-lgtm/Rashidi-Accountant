using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Infrastructure;

namespace Rashidi.Accountant.Windows.Domain
{
    /// <summary>Single-item stock count adjustment ported from AllRepositories.adjustProductStockAudit.</summary>
    public static class StockAdjustmentEngine
    {
        public static IList<LocalMutation> Build(string productId, string warehouseId, double newQty, string reason,
            IList<JObject> products, IList<JObject> warehouses, IList<JObject> accounts, JObject store, bool canManageAccounts, string userName)
        {
            if (String.IsNullOrWhiteSpace(productId)) throw new InvalidOperationException("حدد الصنف المراد جرده.");
            if (Double.IsNaN(newQty) || Double.IsInfinity(newQty) || newQty < 0 || newQty > 1000000000000d) throw new InvalidOperationException("كمية الجرد يجب أن تكون غير سالبة وضمن الحد الآمن.");
            var product = (products ?? new List<JObject>()).FirstOrDefault(p => S(p, "id") == productId && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived"));
            if (product == null) throw new InvalidOperationException("الصنف غير موجود أو مؤرشف.");
            if (MoneyMath.B(product, "isComposite")) throw new InvalidOperationException("لا تجرد الصنف المركّب مباشرة؛ جرد مكوناته الأساسية.");
            var wh = String.IsNullOrWhiteSpace(warehouseId) ? "WH-MAIN" : warehouseId.Trim();
            var activeWarehouses = (warehouses ?? new List<JObject>()).Where(w => !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived")).ToList();
            if (activeWarehouses.Count > 0 && !activeWarehouses.Any(w => S(w, "id") == wh)) throw new InvalidOperationException("المخزن المحدد غير موجود أو محذوف.");
            var map = product["warehouseQty"] as JObject;
            var qtyMap = new JObject();
            if (map != null)
            {
                foreach (var prop in map.Properties())
                {
                    if (prop.Value != null && prop.Value.Type != JTokenType.Null)
                        qtyMap[prop.Name] = MoneyMath.Safe(prop.Value);
                }
            }
            if (qtyMap.Properties().Count() == 0) qtyMap["WH-MAIN"] = MoneyMath.D(product, "currentQty");
            var oldQty = MoneyMath.D(qtyMap, wh);
            var totalQty = qtyMap.Properties().Sum(p => MoneyMath.Safe(p.Value));
            var diff = newQty - oldQty;
            if (Math.Abs(diff) <= 0.000001) throw new InvalidOperationException("الرصيد مطابق للجرد ولا يحتاج إلى تسوية.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var storeObj = store ?? new JObject();
            var resolvedUnitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, storeObj, 0d);
            var avgCost = MoneyMath.D(product, "avgCost");
            var allowNegative = MoneyMath.B(storeObj, "allowNegativeStock");
            // Match Android's configured product unit cost for a surplus. A shortage reduces
            // on-hand stock at its current weighted average cost; keeping this same unit cost
            // for the adjustment record, stock value delta, journal and WAC prevents a ledger
            // amount that disagrees with the resulting inventory valuation.
            var adjustmentUnitCost = diff > 0d
                ? resolvedUnitCost
                : (avgCost > 0d ? avgCost : resolvedUnitCost);
            var valueDelta = diff * adjustmentUnitCost;
            if (Double.IsNaN(valueDelta) || Double.IsInfinity(valueDelta) || Math.Abs(valueDelta) > 1000000000000d)
                throw new InvalidOperationException("قيمة تسوية الجرد تتجاوز الحد المالي الآمن.");
            var isUpwardRecoveryFromNegativeStock = !allowNegative && totalQty < -0.000001d && diff > 0d;
            var nextAvg = WeightedAverageInventoryEngine.RecalculateAverageCost(totalQty, avgCost, diff, valueDelta,
                allowNegative || isUpwardRecoveryFromNegativeStock);
            if (!nextAvg.HasValue) throw new InvalidOperationException("لا يمكن اعتماد التسوية لأن رصيد الصنف الإجمالي سيصبح سالباً أو غير صالح.");

            qtyMap[wh] = newQty;
            var nextTotalQty = qtyMap.Properties().Sum(p => MoneyMath.Safe(p.Value));
            var nextProduct = (JObject)product.DeepClone();
            nextProduct["warehouseQty"] = qtyMap;
            nextProduct["currentQty"] = MoneyMath.Round(nextTotalQty, 6);
            nextProduct["avgCost"] = nextAvg.Value;
            nextProduct["updatedAt"] = now;

            var suffix = Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
            var adjId = "ADJ-" + now.ToString(CultureInfo.InvariantCulture) + "-" + suffix;
            var date = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            var cleanReason = String.IsNullOrWhiteSpace(reason) ? "تسوية جرد مخزني" : reason.Trim();
            var memo = (diff > 0 ? "زيادة" : "عجز") + " جرد للصنف " + S(product, "name") + " في المخزن " + wh;
            var impact = Math.Abs(MoneyMath.RoundDouble(valueDelta, 2));
            var activeAccounts = (accounts ?? new List<JObject>()).Where(a => !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")).ToList();
            var hasInventory = activeAccounts.Any(a => S(a, "id") == "ACC-ASSET-INV");
            var expenseAccount = activeAccounts.FirstOrDefault(a => S(a, "id") == "ACC-EXP-INVADJ");
            var revenueAccount = activeAccounts.FirstOrDefault(a => S(a, "id") == "ACC-REV-OTHER");
            var mutations = new List<LocalMutation>();
            if (!hasInventory) throw new InvalidOperationException("الحساب ACC-ASSET-INV غير موجود. حدّث دليل الحسابات قبل اعتماد الجرد.");
            if (diff < 0 && expenseAccount == null)
            {
                if (!canManageAccounts) throw new InvalidOperationException("الحساب ACC-EXP-INVADJ غير موجود، ولا تملك صلاحية إنشاء حسابات الدليل.");
                expenseAccount = new JObject { ["id"] = "ACC-EXP-INVADJ", ["code"] = "5210", ["name"] = "خسائر تالف وعجز المخزون", ["category"] = "expense", ["nature"] = "debit", ["active"] = true, ["updatedAt"] = now };
                mutations.Add(LocalMutation.Upsert("accounts", "ACC-EXP-INVADJ", expenseAccount));
            }
            if (diff > 0 && revenueAccount == null)
            {
                if (!canManageAccounts) throw new InvalidOperationException("الحساب ACC-REV-OTHER غير موجود، ولا تملك صلاحية إنشاء حسابات الدليل.");
                revenueAccount = new JObject { ["id"] = "ACC-REV-OTHER", ["code"] = "4104", ["name"] = "إيرادات أخرى وفائض جرد", ["category"] = "revenue", ["nature"] = "credit", ["active"] = true, ["updatedAt"] = now };
                mutations.Add(LocalMutation.Upsert("accounts", "ACC-REV-OTHER", revenueAccount));
            }

            string txId = null;
            if (impact > 0.005)
            {
                var lines = diff > 0
                    ? new JArray(new JObject { ["accountId"] = "ACC-ASSET-INV", ["debit"] = impact, ["credit"] = 0d, ["memo"] = memo }, new JObject { ["accountId"] = "ACC-REV-OTHER", ["debit"] = 0d, ["credit"] = impact, ["memo"] = memo })
                    : new JArray(new JObject { ["accountId"] = "ACC-EXP-INVADJ", ["debit"] = impact, ["credit"] = 0d, ["memo"] = memo }, new JObject { ["accountId"] = "ACC-ASSET-INV", ["debit"] = 0d, ["credit"] = impact, ["memo"] = memo });
                if (!DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines)) throw new InvalidOperationException("قيد تسوية الجرد غير متوازن.");
                txId = "TX-ADJ-" + now.ToString(CultureInfo.InvariantCulture) + "-" + suffix;
                var tx = new JObject {
                    ["id"] = txId, ["date"] = date, ["time"] = time, ["timestamp"] = now,
                    ["type"] = "stock_adjustment", ["typeLabel"] = diff > 0 ? "زيادة جرد مخزني" : "عجز جرد مخزني",
                    ["description"] = memo + ": " + cleanReason, ["amount"] = impact,
                    ["fromAccountId"] = diff > 0 ? "ACC-REV-OTHER" : "ACC-ASSET-INV",
                    ["toAccountId"] = diff > 0 ? "ACC-ASSET-INV" : "ACC-EXP-INVADJ",
                    ["docRef"] = adjId, ["lines"] = lines, ["user"] = userName ?? "",
                    ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now
                };
                mutations.Add(LocalMutation.Upsert("transactions", txId, tx));
            }
            var adjustment = new JObject {
                ["id"] = adjId, ["date"] = date, ["time"] = time, ["productId"] = productId,
                ["productName"] = S(product, "name"), ["warehouseId"] = wh, ["oldQty"] = oldQty,
                ["newQty"] = newQty, ["diffQty"] = diff, ["unitCost"] = adjustmentUnitCost,
                ["totalImpact"] = Math.Sign(valueDelta) * impact, ["reason"] = cleanReason, ["txId"] = txId,
                ["isDeleted"] = false, ["updatedAt"] = now
            };
            var movement = new JObject {
                ["id"] = "MOV-ADJ-" + adjId, ["date"] = date, ["time"] = time,
                ["productId"] = productId, ["type"] = diff > 0 ? "adjustment_in" : "adjustment_out",
                ["qtyChange"] = diff, ["balanceAfter"] = nextTotalQty, ["unitCost"] = adjustmentUnitCost, ["warehouseId"] = wh,
                ["docRef"] = adjId, ["notes"] = cleanReason, ["isDeleted"] = false, ["updatedAt"] = now
            };
            mutations.Add(LocalMutation.Upsert("products", productId, nextProduct));
            mutations.Add(LocalMutation.Upsert("stockAdjustments", adjId, adjustment));
            mutations.Add(LocalMutation.Upsert("stockMovements", S(movement, "id"), movement));
            return mutations;
        }
        private static string S(JObject o, string key) { return o == null || o[key] == null ? "" : o[key].ToString(); }
    }
}
