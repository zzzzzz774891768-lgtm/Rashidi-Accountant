using System;
using System.IO;
using Newtonsoft.Json;

namespace Rashidi.Accountant.Windows.Infrastructure
{
    public sealed class FirebaseConfig
    {
        [JsonProperty("apiKey")] public string ApiKey { get; set; }
        [JsonProperty("databaseUrl")] public string DatabaseUrl { get; set; }
        [JsonProperty("projectId")] public string ProjectId { get; set; }
        [JsonProperty("projectNumber")] public string ProjectNumber { get; set; }
        [JsonProperty("storageBucket")] public string StorageBucket { get; set; }

        public static FirebaseConfig Load()
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Configuration", "firebase.json");
            if (!File.Exists(path)) throw new FileNotFoundException("ملف إعداد Firebase غير موجود: " + path);
            var cfg = JsonConvert.DeserializeObject<FirebaseConfig>(File.ReadAllText(path));
            if (cfg == null || String.IsNullOrWhiteSpace(cfg.ApiKey) || String.IsNullOrWhiteSpace(cfg.DatabaseUrl))
                throw new InvalidOperationException("إعدادات Firebase غير مكتملة.");
            cfg.DatabaseUrl = cfg.DatabaseUrl.TrimEnd('/');
            return cfg;
        }
    }
}
