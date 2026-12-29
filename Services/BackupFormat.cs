using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Services
{
    /// <summary>
    /// صيغة النسخة الاحتياطية المشتركة مع الأندرويد (FullRashidiDatabaseSnapshot):
    /// كل مجموعة مصفوفة، وstore وmeta كائنان.
    /// </summary>
    public static class BackupFormat
    {
        public const string ExtrasMetaKey = "android_backup_extras";

        private static readonly string[] ListSections =
        {
            "warehouses", "accounts", "products", "transactions", "invoices", "stockMovements", "stockAdjustments",
            "dailyJournalEntries", "dailyRepaymentSchedules", "dailyClosings", "serviceOrders", "printingCopyRecordsV31",
            "quotations", "users", "devices", "auditLogs"
        };

        /// <summary>أقسام لا يستوردها الويندوز؛ تُحفظ كما هي لتعود إلى الأندرويد عند التصدير.</summary>
        public static readonly HashSet<string> PreservedSections = new HashSet<string>(new[]
        {
            "meta", "users", "devices", "auditLogs", "roomWipeMeta", "telecomRecharges", "notificationsV16",
            "securityNotifications", "loginEvents", "trash", "backups", "conflicts", "rechargeTransactions",
            "lastDebtAlertPartyId", "activeAiSessionId", "aiSessions", "aiChatHistory", "aiMemory"
        }, StringComparer.Ordinal);

        /// <summary>معرّف الغرفة كما يحفظه الأندرويد داخل النسخة.</summary>
        public static string AndroidRoomKey(JObject meta, string storeRoomKey)
        {
            var user = meta == null ? null : meta["currentUser"] as JObject;
            var key = user == null ? null : (string)user["ownerRoomKey"];
            return String.IsNullOrWhiteSpace(key) ? (storeRoomKey ?? String.Empty) : key;
        }

        public static void Write(JsonWriter json, ICollection<string> readable,
            Func<string, IDictionary<string, string>> readCollection, JObject extras,
            string projectId, string roomKey, long exportedAt)
        {
            extras = extras ?? new JObject();
            var store = ReadRoot(readCollection, "store") ?? new JObject();
            var annual = store["annualClosings"] as JArray ?? new JArray();
            store.Remove("annualClosings");
            store.Remove("pinCode");
            store.Remove("userPassword");

            json.WriteStartObject();
            json.WritePropertyName("projectId"); json.WriteValue(projectId);
            json.WritePropertyName("ownerRoomKey"); json.WriteValue(roomKey);
            json.WritePropertyName("exportedAt"); json.WriteValue(exportedAt);
            WriteToken(json, "meta", extras["meta"] ?? new JObject());
            if (readable.Contains("store")) WriteToken(json, "store", store);

            foreach (var section in ListSections)
            {
                if (!readable.Contains(section)) continue;
                var records = readCollection(section);
                if (records.Count == 0 && extras[section] is JArray)
                {
                    WriteToken(json, section, extras[section]);
                    continue;
                }
                json.WritePropertyName(section);
                json.WriteStartArray();
                foreach (var pair in records.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    var record = ParseObject(pair.Value, section);
                    if (record["id"] == null) record["id"] = pair.Key;
                    record.WriteTo(json);
                }
                json.WriteEndArray();
            }
            WriteToken(json, "annualClosings", annual);

            var wipe = ReadRoot(readCollection, "roomWipeMeta") ?? extras["roomWipeMeta"];
            if (wipe != null) WriteToken(json, "roomWipeMeta", wipe);
            foreach (var property in extras.Properties())
            {
                if (property.Name == "meta" || property.Name == "roomWipeMeta" || ListSections.Contains(property.Name)) continue;
                if (PreservedSections.Contains(property.Name)) WriteToken(json, property.Name, property.Value);
            }
            json.WriteEndObject();
        }

        /// <summary>ملخص يُعرض قبل الاستيراد، يُقرأ سجلاً بسجل دون تحميل الملف كاملاً في الذاكرة.</summary>
        public static string Summarize(string path)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var storeName = String.Empty;
            using (var reader = new StreamReader(path, System.Text.Encoding.UTF8, true))
            using (var json = new JsonTextReader(reader) { DateParseHandling = DateParseHandling.None })
            {
                while (json.Read())
                {
                    if (json.TokenType != JsonToken.PropertyName || json.Depth < 1) continue;
                    var name = (string)json.Value;
                    if (!json.Read()) break;
                    if (name == "db" || name == "data") continue;
                    if (name == "store" && json.TokenType == JsonToken.StartObject)
                    {
                        var store = JObject.Load(json);
                        storeName = (string)store["name"] ?? String.Empty;
                    }
                    else if (json.TokenType == JsonToken.StartArray)
                    {
                        var count = 0;
                        while (json.Read() && json.TokenType != JsonToken.EndArray)
                        {
                            var item = JToken.ReadFrom(json) as JObject;
                            if (item != null && !String.Equals((string)item["isDeleted"], "true", StringComparison.OrdinalIgnoreCase)) count++;
                        }
                        counts[name] = count;
                    }
                    else json.Skip();
                }
            }
            Func<string, string> n = key => { int value; counts.TryGetValue(key, out value); return value.ToString(CultureInfo.InvariantCulture); };
            return "المحل: " + (storeName.Length == 0 ? "—" : storeName) +
                "\nالحسابات: " + n("accounts") + "\nالأصناف: " + n("products") + "\nالفواتير: " + n("invoices") +
                "\nالقيود والعمليات: " + n("transactions") + "\nدفتر اليومية: " + n("dailyJournalEntries") +
                "\nالإغلاقات اليومية: " + n("dailyClosings");
        }

        private static JObject ReadRoot(Func<string, IDictionary<string, string>> readCollection, string collection)
        {
            string raw;
            return readCollection(collection).TryGetValue("__root__", out raw) ? ParseObject(raw, collection) : null;
        }

        private static JObject ParseObject(string raw, string collection)
        {
            using (var json = new JsonTextReader(new StringReader(raw)) { DateParseHandling = DateParseHandling.None })
            {
                var value = JToken.ReadFrom(json) as JObject;
                if (value == null) throw new InvalidDataException("سجل محلي تالف في المجموعة " + collection + "؛ تعذر تصدير النسخة.");
                return value;
            }
        }

        private static void WriteToken(JsonWriter json, string name, JToken value)
        {
            json.WritePropertyName(name);
            value.WriteTo(json);
        }
    }
}
