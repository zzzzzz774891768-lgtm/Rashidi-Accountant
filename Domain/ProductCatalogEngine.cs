using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Infrastructure;

namespace Rashidi.Accountant.Windows.Domain
{
    /// <summary>Product catalog validation, stable codes and warehouse-only transfers.</summary>
    public static class ProductCatalogEngine
    {
        public static string GenerateNextCode(IEnumerable<JObject> products)
        {
            long max = 100L;
            foreach (var product in products ?? Enumerable.Empty<JObject>())
            {
                var code = S(product, "code").Trim();
                if (code.StartsWith("P-", StringComparison.OrdinalIgnoreCase))
                {
                    long number;
                    if (Int64.TryParse(code.Substring(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out number) && number > max) max = number;
                }
            }
            long next = max == Int64.MaxValue ? Int64.MaxValue : max + 1L;
            return "P-" + next.ToString("D3", CultureInfo.InvariantCulture);
        }

        public static string GenerateNextBarcode(IEnumerable<JObject> products)
        {
            long max = 0L;
            foreach (var product in products ?? Enumerable.Empty<JObject>())
            {
                var barcode = S(product, "barcode").Trim();
                if (barcode.Length == 13 && barcode.StartsWith("200", StringComparison.Ordinal))
                {
                    long value;
                    if (Int64.TryParse(barcode.Substring(3, 9), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > max) max = value;
                }
            }
            if (max >= 999999999L) throw new InvalidOperationException("نفد تسلسل الباركود الداخلي؛ أدخل باركوداً من المورد.");
            var payload = "200" + (max + 1L).ToString("D9", CultureInfo.InvariantCulture);
            var sum = 0;
            for (var i = 0; i < payload.Length; i++)
            {
                var digit = payload[i] - '0';
                sum += digit * (i % 2 == 0 ? 1 : 3);
            }
            var checkDigit = (10 - (sum % 10)) % 10;
            return payload + checkDigit.ToString(CultureInfo.InvariantCulture);
        }

        public static void ValidateProduct(JObject product, IEnumerable<JObject> existingProducts)
        {
            if (product == null) throw new InvalidOperationException("بيانات الصنف غير صالحة.");
            var id = S(product, "id").Trim();
            var name = Normalize(S(product, "name"));
            var code = Normalize(S(product, "code"));
            var barcode = Normalize(S(product, "barcode"));
            if (id.Length == 0 || name.Length == 0) throw new InvalidOperationException("معرف الصنف واسمه مطلوبان.");
            if (code.Length == 0) throw new InvalidOperationException("كود الصنف مطلوب.");
            foreach (var key in new[] { "purchasePrice", "salePrice", "wholesalePrice", "minStock", "currentQty", "avgCost", "lastPurchasePrice" })
            {
                var token = product[key];
                if (token != null && token.Type != JTokenType.Null)
                {
                    double raw;
                    if (!Double.TryParse(token.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out raw) || Double.IsNaN(raw) || Double.IsInfinity(raw))
                        throw new InvalidOperationException("القيمة الرقمية الخام غير صالحة في الحقل " + key + ".");
                    if (Math.Abs(raw) > 1000000000000d)
                        throw new InvalidOperationException("القيمة تتجاوز الحد الآمن للحقل " + key + ".");
                    if ((key == "purchasePrice" || key == "salePrice" || key == "wholesalePrice" || key == "minStock" || key == "avgCost" || key == "lastPurchasePrice") && raw < 0d)
                        throw new InvalidOperationException("لا يجوز أن تكون قيمة الحقل سالبة: " + key + ".");
                }
            }
            // Android 1.3.80 permits shared barcodes and asks the operator to select the intended
            // product when a scan resolves to more than one active row. Names and internal codes
            // remain unique to prevent ambiguous catalogue editing and restoration.
            var products = (existingProducts ?? Enumerable.Empty<JObject>()).Where(x => x != null && !String.Equals(S(x, "id"), id, StringComparison.Ordinal)).ToList();
            if (products.Any(x => Normalize(S(x, "name")) == name && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived"))) throw new InvalidOperationException("يوجد صنف نشط بالاسم نفسه. استخدم اسماً مميزاً لمنع تكرار الكتالوج.");
            if (products.Any(x => Normalize(S(x, "code")) == code)) throw new InvalidOperationException("كود الصنف مستخدم بالفعل.");
            if (MoneyMath.D(product, "minStock") < 0)
                throw new InvalidOperationException("حد التنبيه لا يجوز أن يكون سالباً.");
        }

        public static IList<LocalMutation> BuildWarehouseTransfer(string productId, string fromWarehouseId, string toWarehouseId,
            double quantity, IList<JObject> products, IList<JObject> warehouses, JObject store, string userName)
        {
            if (String.IsNullOrWhiteSpace(productId)) throw new InvalidOperationException("حدد الصنف أولاً.");
            if (String.IsNullOrWhiteSpace(fromWarehouseId) || String.IsNullOrWhiteSpace(toWarehouseId) || fromWarehouseId == toWarehouseId)
                throw new InvalidOperationException("اختر مخزنين مختلفين للتحويل.");
            if (Double.IsNaN(quantity) || Double.IsInfinity(quantity) || quantity <= 0.000001d || quantity > 1000000000d) throw new InvalidOperationException("كمية التحويل غير صالحة أو تتجاوز الحد المسموح.");
            var product = (products ?? new List<JObject>()).FirstOrDefault(x => S(x, "id") == productId && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived"));
            if (product == null) throw new InvalidOperationException("الصنف غير موجود أو مؤرشف.");
            if (MoneyMath.B(product, "isComposite")) throw new InvalidOperationException("لا يمكن تحويل مخزون صنف مركب مباشرة؛ يتم تحويل مكوناته الأساسية.");
            var whs = (warehouses ?? new List<JObject>()).Where(x => x != null && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isArchived")).ToList();
            if (!whs.Any(x => S(x, "id") == fromWarehouseId) || !whs.Any(x => S(x, "id") == toWarehouseId))
                throw new InvalidOperationException("أحد المخزنين غير موجود أو غير نشط.");
            var map = product["warehouseQty"] as JObject;
            var nextMap = new JObject();
            if (map != null)
            {
                foreach (var prop in map.Properties())
                {
                    if (prop.Value != null && prop.Value.Type != JTokenType.Null)
                        nextMap[prop.Name] = MoneyMath.Safe(prop.Value);
                }
            }
            if (nextMap.Properties().Count() == 0 && Math.Abs(MoneyMath.D(product, "currentQty")) > 0.000001d)
                nextMap["WH-MAIN"] = MoneyMath.D(product, "currentQty");
            var available = MoneyMath.D(nextMap, fromWarehouseId);
            if (available <= 0.000001d || quantity > available + 0.000001d)
                throw new InvalidOperationException("الكمية المتاحة في المخزن المصدر أقل من كمية التحويل. السماح بالبيع بالسالب لا يطبق على التحويلات المخزنية.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var id = "TRF-" + now.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6).ToUpperInvariant();
            nextMap[fromWarehouseId] = Math.Max(0m, MoneyMath.Round((available - quantity), 6));
            nextMap[toWarehouseId] = MoneyMath.Round((MoneyMath.D(nextMap, toWarehouseId) + quantity), 6);
            var next = (JObject)product.DeepClone();
            next["warehouseQty"] = nextMap;
            next["currentQty"] = MoneyMath.Round(nextMap.Properties().Sum(p => MoneyMath.Safe(p.Value)), 6);
            next["updatedAt"] = now;
            var baseMovement = new JObject
            {
                ["date"] = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["time"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                ["productId"] = productId, ["type"] = "transfer_out", ["qtyChange"] = -quantity,
                ["unitCost"] = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(product, store ?? new JObject(), 0d),
                ["docRef"] = id, ["transferId"] = id, ["fromWarehouseId"] = fromWarehouseId,
                ["toWarehouseId"] = toWarehouseId, ["notes"] = "تحويل مخزني إلى " + toWarehouseId,
                ["user"] = userName ?? String.Empty, ["isDeleted"] = false, ["updatedAt"] = now
            };
            var movementOut = (JObject)baseMovement.DeepClone();
            movementOut["id"] = "MOV-" + id + "-OUT"; movementOut["warehouseId"] = fromWarehouseId;
            movementOut["balanceAfter"] = MoneyMath.D(nextMap, fromWarehouseId);
            var movementIn = (JObject)baseMovement.DeepClone();
            movementIn["id"] = "MOV-" + id + "-IN"; movementIn["warehouseId"] = toWarehouseId;
            movementIn["type"] = "transfer_in"; movementIn["qtyChange"] = quantity;
            movementIn["balanceAfter"] = MoneyMath.D(nextMap, toWarehouseId);
            movementIn["notes"] = "تحويل مخزني من " + fromWarehouseId;
            return new List<LocalMutation>
            {
                LocalMutation.Upsert("products", productId, next),
                LocalMutation.Upsert("stockMovements", (string)movementOut["id"], movementOut),
                LocalMutation.Upsert("stockMovements", (string)movementIn["id"], movementIn)
            };
        }

        private static string Normalize(string value)
        {
            return (value ?? String.Empty).Trim().Normalize(System.Text.NormalizationForm.FormKC).ToUpperInvariant();
        }
        private static string S(JObject value, string key) { return value == null || value[key] == null ? String.Empty : value[key].ToString(); }
    }
}
