using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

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
            var configurationDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Configuration");
            var path = Path.Combine(configurationDirectory, "firebase.json");
            if (!File.Exists(path))
                throw new FileNotFoundException("ملف Configuration/firebase.json غير موجود بجانب البرنامج.", path);

            FirebaseConfig cfg;
            try { cfg = JsonConvert.DeserializeObject<FirebaseConfig>(File.ReadAllText(path)); }
            catch (Exception ex) when (ex is JsonException || ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new InvalidOperationException("ملف Configuration/firebase.json غير صالح: " + ex.Message, ex);
            }
            if (cfg == null) throw new InvalidOperationException("ملف إعداد Firebase غير صالح أو فارغ.");

            // Override order: explicit machine environment -> local deployment file -> firebase.json ->
            // supplied Android google-services project file. The last source is a Firebase client config,
            // not a service-account credential; it is safe to package with a client app when DB/Auth rules
            // are correctly configured in Firebase Console.
            var apiKey = Environment.GetEnvironmentVariable("RASHIDI_FIREBASE_API_KEY");
            var localPath = Path.Combine(configurationDirectory, "firebase.local.json");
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
            if (String.IsNullOrWhiteSpace(apiKey)) apiKey = cfg.ApiKey;
            if (String.IsNullOrWhiteSpace(apiKey))
                apiKey = ReadApiKeyFromGoogleServices(configurationDirectory, cfg);

            cfg.ApiKey = String.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
            if (String.IsNullOrWhiteSpace(cfg.ApiKey))
                throw new InvalidOperationException("لم يتم العثور على مفتاح تطبيق Firebase. تأكد من تضمين Configuration/source-google-services.json أو إعداد RASHIDI_FIREBASE_API_KEY.");
            if (String.IsNullOrWhiteSpace(cfg.DatabaseUrl) || String.IsNullOrWhiteSpace(cfg.ProjectId))
                throw new InvalidOperationException("إعداد Firebase ناقص: يجب تحديد projectId و databaseUrl في Configuration/firebase.json.");

            cfg.DatabaseUrl = cfg.DatabaseUrl.TrimEnd('/');
            Uri dbUri;
            if (!Uri.TryCreate(cfg.DatabaseUrl, UriKind.Absolute, out dbUri) || !String.Equals(dbUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("رابط قاعدة بيانات Firebase يجب أن يكون بصيغة HTTPS صالحة.");
            return cfg;
        }

        private static string ReadApiKeyFromGoogleServices(string configurationDirectory, FirebaseConfig expected)
        {
            var candidates = new[]
            {
                Path.Combine(configurationDirectory, "source-google-services.json"),
                Path.Combine(configurationDirectory, "google-services.json")
            };
            foreach (var path in candidates)
            {
                if (!File.Exists(path)) continue;
                JObject root;
                try { root = JObject.Parse(File.ReadAllText(path)); }
                catch (Exception ex) when (ex is JsonException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw new InvalidOperationException("ملف إعداد Google Services غير صالح: " + Path.GetFileName(path) + ". " + ex.Message, ex);
                }

                var projectInfo = root["project_info"] as JObject;
                var projectId = projectInfo == null ? null : projectInfo["project_id"]?.ToString();
                var databaseUrl = projectInfo == null ? null : projectInfo["firebase_url"]?.ToString();
                if (String.IsNullOrWhiteSpace(projectId) || String.IsNullOrWhiteSpace(databaseUrl))
                    throw new InvalidOperationException("ملف Google Services لا يحتوي project_id و firebase_url كاملين.");
                if (!String.Equals(projectId.Trim(), (expected.ProjectId ?? String.Empty).Trim(), StringComparison.Ordinal))
                    throw new InvalidOperationException("ملف Google Services يعود إلى مشروع Firebase مختلف عن firebase.json؛ تم إيقاف الاتصال حمايةً من مزج بيانات المحلات.");
                if (!String.Equals(databaseUrl.TrimEnd('/'), (expected.DatabaseUrl ?? String.Empty).TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("رابط Realtime Database في Google Services لا يطابق firebase.json؛ تم إيقاف الاتصال حمايةً من توجيه البيانات إلى مشروع آخر.");

                var clients = root["client"] as JArray;
                if (clients == null) continue;
                foreach (var client in clients)
                {
                    var keys = client == null ? null : client["api_key"] as JArray;
                    if (keys == null) continue;
                    foreach (var key in keys)
                    {
                        var value = key == null ? null : key["current_key"]?.ToString();
                        if (!String.IsNullOrWhiteSpace(value)) return value.Trim();
                    }
                }
            }
            return null;
        }
    }
}
