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
            FirebaseConfig cfg;
            try { cfg = JsonConvert.DeserializeObject<FirebaseConfig>(File.ReadAllText(path)); }
            catch (Exception ex) when (ex is JsonException || ex is IOException || ex is UnauthorizedAccessException) { throw new InvalidOperationException("ملف Configuration/firebase.json غير صالح: " + ex.Message, ex); }
            if (cfg == null) throw new InvalidOperationException("ملف إعداد Firebase غير صالح.");

            // Firebase client API keys are deployment configuration, not source-controlled secrets.
            // Environment variable takes precedence; an optional per-machine local file is never shipped.
            var apiKey = Environment.GetEnvironmentVariable("RASHIDI_FIREBASE_API_KEY");
            var localPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Configuration", "firebase.local.json");
            if (String.IsNullOrWhiteSpace(apiKey) && File.Exists(localPath))
            {
                try
                {
                    var local = JsonConvert.DeserializeObject<FirebaseConfig>(File.ReadAllText(localPath));
                    if (local != null) apiKey = local.ApiKey;
                }
                catch (Exception ex) when (ex is JsonException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw new InvalidOperationException("ملف Configuration/firebase.local.json غير صالح: " + ex.Message, ex);
                }
            }
            cfg.ApiKey = String.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
            if (String.IsNullOrWhiteSpace(cfg.ApiKey) || String.IsNullOrWhiteSpace(cfg.DatabaseUrl))
                throw new InvalidOperationException("إعداد Firebase غير مكتمل. اضبط RASHIDI_FIREBASE_API_KEY أو Configuration/firebase.local.json على جهاز التشغيل.");
            cfg.DatabaseUrl = cfg.DatabaseUrl.TrimEnd('/');
            Uri dbUri;
            if (!Uri.TryCreate(cfg.DatabaseUrl, UriKind.Absolute, out dbUri) || !String.Equals(dbUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("رابط قاعدة بيانات Firebase يجب أن يكون بصيغة HTTPS صالحة.");
            return cfg;
        }
    }
}
