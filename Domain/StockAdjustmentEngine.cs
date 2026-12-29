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
        /// <summary>
        /// Builds one Android-compatible batch stock adjustment: individual product adjustments
        /// and movements are linked to one combined, balanced journal transaction.
        /// Item tuple: product ID, positive quantity delta, optional unit cost (used for surplus).
        /// </summary>
        public static IList<LocalMutation> BuildBatch(bool isSurplus, string warehouseId,
            IList<Tuple<string, double, double>> items, string reason,
            IList<JObject> products, IList<JObject> warehouses, IList<JObject> accounts,
            JObject store, bool canManageAccounts, string userName)
        {
            if (items == null || items.Count == 0)
                throw new InvalidOperationException("أضف صنفاً واحداً على الأقل للتسوية.");

            var wh = String.IsNullOrWhiteSpace(warehouseId) ? "WH-MAIN" : warehouseId.Trim();
            var activeProducts = (products ?? new List<JObject>())
                .Where(p => p != null && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived"))
                .ToDictionary(p => S(p, "id"), p => p, StringComparer.Ordinal);
            var activeWarehouses = (warehouses ?? new List<JObject>())
                .Where(w => w != null && !MoneyMath.B(w, "isDeleted") && !MoneyMath.B(w, "isArchived")).ToList();
            if (activeWarehouses.Count > 0 && !activeWarehouses.Any(w => S(w, "id") == wh))
                throw new InvalidOperationException("المخزن المحدد غير موجود أو محذوف.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                if (item == null || String.IsNullOrWhiteSpace(item.Item1) ||
                    Double.IsNaN(item.Item2) || Double.IsInfinity(item.Item2) || item.Item2 <= 0d || item.Item2 > 1000000000d ||
                    Double.IsNaN(item.Item3) || Double.IsInfinity(item.Item3) || item.Item3 < 0d || item.Item3 > 1000000000000d)
                    throw new InvalidOperationException("توجد كمية أو تكلفة غير صالحة في قائمة التسوية.");
                if (!seen.Add(item.Item1))
                    throw new InvalidOperationException("يوجد صنف مكرر في القائمة؛ اجعل كل صنف في سطر واحد.");
                JObject product;
                if (!activeProducts.TryGetValue(item.Item1, out product))
                    throw new InvalidOperationException("أحد الأصناف المحددة غير موجود أو مؤرشف: " + item.Item1);
                if (MoneyMath.B(product, "isComposite"))
                    throw new InvalidOperationException("كمية الصنف المركّب محسوبة من مكوناته؛ نفّذ التسوية على الأصناف الأساسية فقط.");
            }

            var storeObj = store ?? new JObject();
            var allowNegative = MoneyMath.B(storeObj, "allowNegativeStock");
            var planned = new List<JObject>();
            var plannedProducts = new List<JObject>();
            var summaryNames = new List<string>();
            double grandTotalCost = 0d;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var date = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            var suffix = Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
            var cleanReason = String.IsNullOrWhiteSpace(reason) ? (isSurplus ? "زيادة مخزنية" : "تالف / عجز مخزني") : reason.Trim();
            var modeLabel = isSurplus ? "زيادة مخزنية" : "تالف / عجز مخزني";

            // Validate and calculate every row before producing any mutation. A single invalid
            // product aborts the entire batch, so no partial stock or accounting entries can post.
            foreach (var item in items)
            {
                var product = activeProducts[item.Item1];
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
                if (qtyMap.Properties().Count() == 0)
                    qtyMap["WH-MAIN"] = MoneyMath.D(product, "currentQty");

                var oldQty = MoneyMath.D(qtyMap, wh);
                var totalQtyBefore = qtyMap.Properties().Sum(x => MoneyMath.Safe(x.Value));
                var requestedQty = item.Item2;
                if (!allowNegative && !isSurplus &&
                    (requestedQty > oldQty + 0.000001d || requestedQty > totalQtyBefore + 0.000001d))
                    throw new InvalidOperationException("رصيد الصنف «" + S(product, "name") + "» لا يكفي للعجز المطلوب بالمخزن المحدد أو إجمالي المخزون.");

                var signedDiff = isSurplus ? requestedQty : -requestedQty;
                var resolvedUnitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, storeObj, 0d);
                var unitCost = isSurplus && item.Item3 > 0d ? item.Item3 : resolvedUnitCost;
                if (Double.IsNaN(unitCost) || Double.IsInfinity(unitCost) || unitCost < 0d || unitCost > 1000000000000d)
                    throw new InvalidOperationException("تكلفة الوحدة للصنف «" + S(product, "name") + "» غير صالحة؛ راجع تكلفة الشراء/المتوسط قبل التسوية.");
                var avgCost = MoneyMath.D(product, "avgCost");
                var wacUnitCost = isSurplus ? unitCost : (avgCost > 0d ? avgCost : 0d);
                var valueDeltaForAverage = signedDiff * wacUnitCost;
                var nextAverage = WeightedAverageInventoryEngine.RecalculateAverageCost(
                    totalQtyBefore, avgCost, signedDiff, valueDeltaForAverage, allowNegative);
                if (!nextAverage.HasValue)
                    throw new InvalidOperationException("لا يمكن اعتماد تسوية الصنف «" + S(product, "name") + "» لأن رصيد/قيمة المخزون بعد التسوية غير صالح.");

                var newQty = oldQty + signedDiff;
                var resolvedWarehouseQty = allowNegative ? newQty : Math.Max(0d, newQty);
                qtyMap[wh] = resolvedWarehouseQty;
                var nextTotalQty = qtyMap.Properties().Sum(x => MoneyMath.Safe(x.Value));
                var effectiveDiff = newQty - oldQty;
                var lineValue = Math.Abs(effectiveDiff) * unitCost;
                if (Double.IsNaN(lineValue) || Double.IsInfinity(lineValue) || lineValue > 1000000000000d)
                    throw new InvalidOperationException("قيمة تسوية الصنف «" + S(product, "name") + "» تتجاوز الحد المالي الآمن.");
                grandTotalCost += lineValue;
                if (Double.IsNaN(grandTotalCost) || Double.IsInfinity(grandTotalCost) || grandTotalCost > 1000000000000d)
                    throw new InvalidOperationException("إجمالي قيمة دفعة الجرد يتجاوز الحد المالي الآمن.");

                var nextProduct = (JObject)product.DeepClone();
                nextProduct["warehouseQty"] = qtyMap;
                nextProduct["currentQty"] = MoneyMath.Round(nextTotalQty, 6);
                nextProduct["avgCost"] = nextAverage.Value;
                nextProduct["updatedAt"] = now;
                plannedProducts.Add(nextProduct);
                summaryNames.Add(S(product, "name") + " (×" + requestedQty.ToString("0.######", CultureInfo.InvariantCulture) + ")");
                planned.Add(new JObject {
                    ["index"] = planned.Count,
                    ["productId"] = S(product, "id"),
                    ["productName"] = S(product, "name"),
                    ["oldQty"] = oldQty,
                    ["newQty"] = newQty,
                    ["diffQty"] = effectiveDiff,
                    ["unitCost"] = unitCost,
                    ["totalImpact"] = effectiveDiff * unitCost,
                    ["balanceAfter"] = nextTotalQty
                });
            }

            var activeAccounts = (accounts ?? new List<JObject>())
                .Where(a => a != null && !MoneyMath.B(a, "isDeleted") && !MoneyMath.B(a, "isArchived")).ToList();
            if (!activeAccounts.Any(a => S(a, "id") == "ACC-ASSET-INV"))
                throw new InvalidOperationException("الحساب ACC-ASSET-INV غير موجود. حدّث دليل الحسابات قبل اعتماد الجرد.");

            var expenseAccount = activeAccounts.FirstOrDefault(a => S(a, "id") == "ACC-EXP-INVADJ");
            var revenueAccount = activeAccounts.FirstOrDefault(a => S(a, "id") == "ACC-REV-OTHER");
            var mutations = new List<LocalMutation>();
            if (expenseAccount == null)
            {
                if (!canManageAccounts) throw new InvalidOperationException("الحساب ACC-EXP-INVADJ غير موجود، ولا تملك صلاحية إنشاء حسابات الدليل.");
                expenseAccount = new JObject { ["id"] = "ACC-EXP-INVADJ", ["code"] = "5210", ["name"] = "خسائر تالف وعجز المخزون", ["category"] = "expense", ["nature"] = "debit", ["active"] = true, ["updatedAt"] = now };
                mutations.Add(LocalMutation.Upsert("accounts", "ACC-EXP-INVADJ", expenseAccount));
            }
            if (revenueAccount == null)
            {
                if (!canManageAccounts) throw new InvalidOperationException("الحساب ACC-REV-OTHER غير موجود، ولا تملك صلاحية إنشاء حسابات الدليل.");
                revenueAccount = new JObject { ["id"] = "ACC-REV-OTHER", ["code"] = "4104", ["name"] = "إيرادات أخرى وفائض جرد", ["category"] = "revenue", ["nature"] = "credit", ["active"] = true, ["updatedAt"] = now };
                mutations.Add(LocalMutation.Upsert("accounts", "ACC-REV-OTHER", revenueAccount));
            }

            var transactionId = String.Empty;
            // Android posts the combined batch value without rounding it a second time.
            // Keep the journal equal to the sum of the individual adjustment values.
            var journalImpact = grandTotalCost;
            if (journalImpact > 0.0001d)
            {
                var description = modeLabel + ": " + String.Join("، ", summaryNames) + (String.IsNullOrWhiteSpace(reason) ? String.Empty : " — " + reason.Trim());
                var lines = isSurplus
                    ? new JArray(
                        new JObject { ["accountId"] = "ACC-ASSET-INV", ["debit"] = journalImpact, ["credit"] = 0d, ["memo"] = description },
                        new JObject { ["accountId"] = "ACC-REV-OTHER", ["debit"] = 0d, ["credit"] = journalImpact, ["memo"] = description })
                    : new JArray(
                        new JObject { ["accountId"] = "ACC-EXP-INVADJ", ["debit"] = journalImpact, ["credit"] = 0d, ["memo"] = description },
                        new JObject { ["accountId"] = "ACC-ASSET-INV", ["debit"] = 0d, ["credit"] = journalImpact, ["memo"] = description });
                if (!DoubleEntryAndBalanceEngine.ValidateJournalLinesBalanced(lines))
                    throw new InvalidOperationException("قيد التسوية الجماعية غير متوازن؛ لم يتم حفظ أي صنف.");
                transactionId = "TX-ADJ-" + now.ToString(CultureInfo.InvariantCulture) + "-" + suffix;
                var tx = new JObject {
                    ["id"] = transactionId, ["date"] = date, ["time"] = time, ["timestamp"] = now,
                    ["type"] = "stock_adjustment", ["typeLabel"] = modeLabel,
                    ["description"] = description, ["amount"] = journalImpact,
                    ["fromAccountId"] = isSurplus ? "ACC-REV-OTHER" : "ACC-ASSET-INV",
                    ["toAccountId"] = isSurplus ? "ACC-ASSET-INV" : "ACC-EXP-INVADJ",
                    ["docRef"] = "ADJ-" + (now % 100000L).ToString(CultureInfo.InvariantCulture),
                    ["lines"] = lines, ["user"] = userName ?? String.Empty,
                    ["isDeleted"] = false, ["isArchived"] = false, ["updatedAt"] = now
                };
                mutations.Add(LocalMutation.Upsert("transactions", transactionId, tx));
            }

            foreach (var item in planned)
            {
                var index = (int)item["index"];
                var productId = S(item, "productId");
                var adjustmentId = "ADJ-" + now.ToString(CultureInfo.InvariantCulture) + "-" + suffix + "-" + index.ToString(CultureInfo.InvariantCulture);
                var adjustment = new JObject {
                    ["id"] = adjustmentId, ["date"] = date, ["time"] = time,
                    ["productId"] = productId, ["productName"] = S(item, "productName"), ["warehouseId"] = wh,
                    ["oldQty"] = D(item, "oldQty"), ["newQty"] = D(item, "newQty"), ["diffQty"] = D(item, "diffQty"),
                    ["unitCost"] = D(item, "unitCost"), ["totalImpact"] = D(item, "totalImpact"),
                    ["reason"] = cleanReason, ["txId"] = transactionId,
                    ["isDeleted"] = false, ["updatedAt"] = now
                };
                var movement = new JObject {
                    ["id"] = "MOV-ADJ-" + adjustmentId, ["date"] = date, ["time"] = time,
                    ["productId"] = productId, ["type"] = D(item, "diffQty") > 0d ? "adjustment_in" : "adjustment_out",
                    ["qtyChange"] = D(item, "diffQty"), ["balanceAfter"] = D(item, "balanceAfter"),
                    ["unitCost"] = D(item, "unitCost"), ["warehouseId"] = wh,
                    ["docRef"] = adjustmentId, ["notes"] = cleanReason,
                    ["isDeleted"] = false, ["updatedAt"] = now
                };
                mutations.Add(LocalMutation.Upsert("stockAdjustments", adjustmentId, adjustment));
                mutations.Add(LocalMutation.Upsert("stockMovements", S(movement, "id"), movement));
                mutations.Add(LocalMutation.Upsert("products", productId, plannedProducts[index]));
            }
            return mutations;
        }

        private static string S(JObject o, string key) { return o == null || o[key] == null ? "" : o[key].ToString(); }
        // The batch writer stores calculated numeric values in JObject rows. Keep its
        // conversion semantics identical to the existing accounting engines and avoid
        // a second, culture-sensitive parser.
        private static double D(JObject o, string key) { return MoneyMath.D(o, key); }
    }
}
