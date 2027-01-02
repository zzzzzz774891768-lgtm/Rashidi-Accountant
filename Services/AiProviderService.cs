using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Services
{
    /// <summary>Connector for Gemini/OpenRouter/Groq with live model discovery and bounded fallback.</summary>
    public sealed class AiProviderService
    {
        private static readonly HttpClient Http = CreateClient();
        private static HttpClient CreateClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            return new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        }

        private static readonly string[] GeminiFallbackModels = {
            "gemini-3.8-flash", "gemini-3.5-flash-lite", "gemini-3.1-flash-lite",
            "gemini-2.5-flash", "gemini-2.5-flash-lite", "gemini-flash-latest", "gemini-2.5-pro",
            "gemini-2.0-flash", "gemini-2.0-flash-lite", "gemini-1.5-flash"
        };
        private static readonly string[] OpenRouterFallbackModels = {
            "openrouter/free", "meta-llama/llama-3.3-70b-instruct:free", "qwen/qwen-2.5-72b-instruct:free",
            "deepseek/deepseek-chat-v3-0324:free", "mistralai/mistral-small-3.1-24b-instruct:free",
            "google/gemini-2.0-flash-exp:free"
        };
        private static readonly string[] GroqFallbackModels = {
            "openai/gpt-oss-120b", "openai/gpt-oss-20b", "qwen/qwen3.8-27b", "qwen/qwen3-32b",
            "llama-3.3-70b-versatile", "llama-3.1-8b-instant", "gemma2-9b-it", "meta-llama/llama-4-scout-17b-16e-instruct"
        };

        /// <summary>Returns models currently exposed by the selected provider; API keys are never returned.</summary>
        public async Task<IList<string>> DiscoverModelsAsync(string provider, string apiKey, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            apiKey = (apiKey ?? String.Empty).Trim();
            provider = DetectProvider(provider, apiKey);
            if (String.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("أدخل مفتاح API لاكتشاف النماذج.");
            try
            {
                if (provider == "gemini") return await DiscoverGeminiModelsAsync(apiKey, cancellationToken).ConfigureAwait(false);

                var url = provider == "groq"
                    ? "https://api.groq.com/openai/v1/models"
                    : "https://openrouter.ai/api/v1/models";
                var json = await SendGetAsync(url, provider, apiKey, cancellationToken).ConfigureAwait(false);
                var data = json["data"] as JArray;
                if (data == null) throw new InvalidOperationException("لم يُرجع مزود الذكاء الاصطناعي قائمة نماذج مفهومة.");
                var models = new List<string>();
                foreach (var token in data.OfType<JObject>())
                {
                    var id = ((string)token["id"] ?? String.Empty).Trim();
                    if (id.Length == 0) continue;
                    if (provider == "openrouter")
                    {
                        var pricing = token["pricing"] as JObject;
                        double promptPrice, completionPrice;
                        var prompt = pricing == null || pricing["prompt"] == null || pricing["prompt"].Type == JTokenType.Null ? null : pricing["prompt"].ToString();
                        var completion = pricing == null || pricing["completion"] == null || pricing["completion"].Type == JTokenType.Null ? null : pricing["completion"].ToString();
                        var isFree = id.EndsWith(":free", StringComparison.OrdinalIgnoreCase) ||
                            (Double.TryParse(prompt, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out promptPrice) &&
                             Double.TryParse(completion, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out completionPrice) &&
                             promptPrice == 0d && completionPrice == 0d);
                        if (isFree) models.Add(id);
                    }
                    else
                    {
                        if (token["active"] != null && !JsonBool(token, "active")) continue;
                        if (JsonBool(token, "deleted")) continue;
                        var lower = id.ToLowerInvariant();
                        if (new[] { "whisper", "embedding", "prompt-guard", "llama-guard", "orpheus" }.Any(lower.Contains)) continue;
                        models.Add(id);
                    }
                }
                return Prioritize(provider, models);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                throw new InvalidOperationException(Redact(ex.ToString(), apiKey));
            }
        }

        public async Task<string> AskAsync(string provider, string model, string apiKey, string question, string localContext, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            apiKey = (apiKey ?? String.Empty).Trim();
            provider = DetectProvider(provider, apiKey);
            model = ResolveModelForProvider(provider, model);
            if (String.Equals(model, "auto_discover", StringComparison.OrdinalIgnoreCase)) model = String.Empty;
            question = (question ?? String.Empty).Trim();
            if (String.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("أدخل مفتاح API من إعدادات المساعد الذكي.");
            if (String.IsNullOrWhiteSpace(question)) throw new InvalidOperationException("اكتب السؤال أولاً.");

            IList<string> discovered = new List<string>();
            string discoveryError = String.Empty;
            try { discovered = await DiscoverModelsAsync(provider, apiKey, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { discoveryError = Redact(ex.Message, apiKey); }

            var candidates = new List<string>();
            if (!String.IsNullOrWhiteSpace(model)) candidates.Add(model);
            candidates.AddRange(discovered ?? new List<string>());
            if ((discovered == null || discovered.Count == 0)) candidates.AddRange(FallbackModels(provider));
            candidates = candidates.Where(x => !String.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.Ordinal).Take(6).ToList();
            if (candidates.Count == 0)
                throw new InvalidOperationException("تعذر اكتشاف نموذج صالح للمزود. " + discoveryError);

            var systemText = "أنت مساعد محاسبي داخل برنامج محاسب الراشدي. أجب بالعربية بوضوح، ولا تخترع أرقاماً غير موجودة في السياق. عند نقص البيانات قل ذلك صراحة. السياق التالي ملخص محلي أرسله المستخدم للمزود: \n" + (localContext ?? "لا يوجد ملخص محلي.");
            var failures = new List<string>();
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    return await AskWithModelAsync(provider, candidate, apiKey, question, systemText, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    var rootMessage = ex.GetBaseException().Message ?? ex.Message ?? String.Empty;
                    if (provider == "groq" && IsHttp429(rootMessage))
                        throw new InvalidOperationException("رفض مزود Groq الطلب بسبب حد الاستخدام أو حصة الحساب (HTTP 429). لم تتم إعادة تجربة نماذج أخرى حتى لا يتحول تجاوز الحصة إلى محاولات متكررة. " + Redact(rootMessage, apiKey));
                    failures.Add(candidate + ": " + Redact(rootMessage, apiKey));
                }
            }
            throw new InvalidOperationException("تعذر الحصول على إجابة من النماذج المتاحة. " + String.Join(" | ", failures.Take(3)));
        }

        private static bool IsHttp429(string message)
        {
            if (String.IsNullOrWhiteSpace(message)) return false;
            return message.IndexOf("HTTP 429", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("status 429", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("Too Many Requests", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static async Task<string> AskWithModelAsync(string provider, string model, string apiKey, string question, string systemText, CancellationToken cancellationToken)
        {
            model = NormalizeModel(provider, model);
            if (provider == "gemini")
            {
                var url = "https://generativelanguage.googleapis.com/v1beta/models/" + Uri.EscapeDataString(model) + ":generateContent";
                var payload = new JObject
                {
                    ["systemInstruction"] = new JObject { ["parts"] = new JArray(new JObject { ["text"] = systemText }) },
                    ["contents"] = new JArray(new JObject { ["role"] = "user", ["parts"] = new JArray(new JObject { ["text"] = question }) }),
                    ["generationConfig"] = new JObject { ["temperature"] = 0.2, ["maxOutputTokens"] = 2048 }
                };
                var json = await SendAsync(HttpMethod.Post, url, apiKey, payload, false, true, cancellationToken).ConfigureAwait(false);
                var candidates = json["candidates"] as JArray;
                var text = candidates == null ? "" : String.Join("\n", candidates.OfType<JObject>()
                    .SelectMany(c => (c["content"]?["parts"] as JArray ?? new JArray()).OfType<JObject>())
                    .Select(p => (string)p["text"]).Where(x => !String.IsNullOrWhiteSpace(x)));
                if (String.IsNullOrWhiteSpace(text))
                {
                    var blockReason = (string)(json["promptFeedback"]?["blockReason"]);
                    if (!String.IsNullOrWhiteSpace(blockReason))
                        throw new InvalidOperationException("تم حظر الطلب من Gemini (" + blockReason + ").");
                    throw new InvalidOperationException("أعاد Gemini استجابة بلا نص.");
                }
                return text.Trim();
            }

            var endpoint = provider == "openrouter" ? "https://openrouter.ai/api/v1/chat/completions" : "https://api.groq.com/openai/v1/chat/completions";
            var chatPayload = new JObject
            {
                ["model"] = model,
                ["temperature"] = 0.2,
                ["messages"] = new JArray(
                    new JObject { ["role"] = "system", ["content"] = systemText },
                    new JObject { ["role"] = "user", ["content"] = question })
            };
            var chatJson = await SendAsync(HttpMethod.Post, endpoint, apiKey, chatPayload, provider == "openrouter", false, cancellationToken).ConfigureAwait(false);
            var choices = chatJson["choices"] as JArray;
            var firstChoice = choices == null ? null : choices.OfType<JObject>().FirstOrDefault();
            var answer = firstChoice == null ? null : (string)(firstChoice["message"]?["content"]);
            if (String.IsNullOrWhiteSpace(answer)) throw new InvalidOperationException("أعاد مزود الذكاء الاصطناعي استجابة بلا نص.");
            return answer.Trim();
        }

        private static async Task<IList<string>> DiscoverGeminiModelsAsync(string apiKey, CancellationToken cancellationToken)
        {
            var result = new List<string>();
            var pageToken = String.Empty;
            for (var page = 0; page < 10; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var url = "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000" +
                    (String.IsNullOrWhiteSpace(pageToken) ? String.Empty : "&pageToken=" + Uri.EscapeDataString(pageToken));
                var json = await SendGetAsync(url, "gemini", apiKey, cancellationToken).ConfigureAwait(false);
                var models = json["models"] as JArray;
                if (models != null)
                {
                    foreach (var item in models.OfType<JObject>())
                    {
                        var methods = item["supportedGenerationMethods"] as JArray;
                        if (methods == null || !methods.Any(x => String.Equals((string)x, "generateContent", StringComparison.OrdinalIgnoreCase))) continue;
                        var id = ((string)item["name"] ?? String.Empty).Trim().Replace("models/", String.Empty);
                        if (id.Length > 0) result.Add(id);
                    }
                }
                pageToken = (string)json["nextPageToken"] ?? String.Empty;
                if (String.IsNullOrWhiteSpace(pageToken)) break;
            }
            var ordered = Prioritize("gemini", result);
            if (ordered.Count == 0) throw new InvalidOperationException("لم يُرجع Google أي نموذج يدعم generateContent.");
            return ordered;
        }

        private static async Task<JObject> SendGetAsync(string url, string provider, string apiKey, CancellationToken cancellationToken)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                if (provider == "gemini") request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
                else request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
                if (provider == "openrouter")
                {
                    request.Headers.TryAddWithoutValidation("HTTP-Referer", "https://rashidi.local/accountant");
                    request.Headers.TryAddWithoutValidation("X-Title", "محاسب الراشدي");
                }
                using (var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    var body = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
                    JObject result;
                    try { result = String.IsNullOrWhiteSpace(body) ? new JObject() : JObject.Parse(body); }
                    catch { result = new JObject(); }
                    if (!response.IsSuccessStatusCode)
                    {
                        var message = ExtractErrorMessage(result, body, response.ReasonPhrase);
                        throw new InvalidOperationException("اكتشاف النماذج فشل (HTTP " + (int)response.StatusCode + "): " + Redact(message, apiKey));
                    }
                    return result;
                }
            }
        }

        private static string NormalizeModel(string provider, string model)
        {
            var value = (model ?? String.Empty).Trim();
            if (String.Equals(provider, "gemini", StringComparison.OrdinalIgnoreCase) && value.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                value = value.Substring("models/".Length);
            return value;
        }

        private static async Task<JObject> SendAsync(HttpMethod method, string url, string apiKey, JObject payload, bool openRouter, bool gemini, CancellationToken cancellationToken)
        {
            using (var request = new HttpRequestMessage(method, url))
            {
                request.Content = new StringContent(payload.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
                if (!String.IsNullOrWhiteSpace(apiKey))
                {
                    if (gemini) request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
                    else request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
                }
                if (openRouter)
                {
                    request.Headers.TryAddWithoutValidation("HTTP-Referer", "https://rashidi.local/accountant");
                    request.Headers.TryAddWithoutValidation("X-Title", "محاسب الراشدي");
                }
                using (var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    var body = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
                    JObject result;
                    try { result = String.IsNullOrWhiteSpace(body) ? new JObject() : JObject.Parse(body); }
                    catch { result = new JObject(); }
                    if (!response.IsSuccessStatusCode)
                    {
                        var error = ExtractErrorMessage(result, body, response.ReasonPhrase);
                        throw new InvalidOperationException("فشل اتصال مزود الذكاء الاصطناعي (HTTP " + (int)response.StatusCode + "): " + Redact(error, apiKey));
                    }
                    return result;
                }
            }
        }

        private static string ExtractErrorMessage(JObject result, string rawBody, string fallback)
        {
            var err = result == null ? null : result["error"];
            if (err != null && err.Type != JTokenType.Null)
            {
                var obj = err as JObject;
                if (obj != null)
                {
                    var msg = obj["message"];
                    if (msg != null && msg.Type != JTokenType.Null && !String.IsNullOrWhiteSpace(msg.ToString()))
                        return msg.ToString();
                    var nested = obj["error"];
                    if (nested != null && nested.Type != JTokenType.Null && !String.IsNullOrWhiteSpace(nested.ToString()))
                        return nested.ToString();
                    return obj.ToString(Newtonsoft.Json.Formatting.None);
                }
                var text = err.ToString();
                if (!String.IsNullOrWhiteSpace(text)) return text;
            }
            if (!String.IsNullOrWhiteSpace(rawBody) && (result == null || !result.HasValues))
            {
                var trimmed = rawBody.Trim();
                return trimmed.Length > 240 ? trimmed.Substring(0, 240) : trimmed;
            }
            return fallback;
        }

        /// <summary>تحديد مزود الذكاء الاصطناعي تلقائياً من بادئة المفتاح كما في تطبيق الجوال.</summary>
        public static string DetectProvider(string provider, string apiKey)
        {
            var key = (apiKey ?? String.Empty).Trim();
            if (key.StartsWith("sk-or-", StringComparison.Ordinal)) return "openrouter";
            if (key.StartsWith("gsk_", StringComparison.Ordinal)) return "groq";
            if (key.StartsWith("AIza", StringComparison.Ordinal) || key.StartsWith("AQ.", StringComparison.Ordinal)) return "gemini";
            var explicitProvider = (provider ?? String.Empty).Trim().ToLowerInvariant();
            if (explicitProvider == "gemini" || explicitProvider == "openrouter" || explicitProvider == "groq")
                return explicitProvider;
            return "gemini";
        }

        private static bool IsSupportedGroqModel(string model)
        {
            var m = (model ?? String.Empty).Trim().ToLowerInvariant();
            if (m.Length == 0 || m.StartsWith("gemini-", StringComparison.Ordinal) || m == "auto_discover" || m.EndsWith(":free", StringComparison.Ordinal))
                return false;
            return m.StartsWith("llama-", StringComparison.Ordinal) ||
                   m.StartsWith("meta-llama/", StringComparison.Ordinal) ||
                   m.StartsWith("mixtral-", StringComparison.Ordinal) ||
                   m.StartsWith("qwen", StringComparison.Ordinal) ||
                   m.StartsWith("deepseek-", StringComparison.Ordinal) ||
                   m.StartsWith("gemma2-", StringComparison.Ordinal) ||
                   m.StartsWith("openai/gpt-oss-", StringComparison.Ordinal) ||
                   m.StartsWith("moonshotai/", StringComparison.Ordinal);
        }

        /// <summary>مواءمة اسم النموذج مع المزود الفعلي كما في تطبيق الجوال.</summary>
        public static string ResolveModelForProvider(string provider, string rawModel)
        {
            var raw = NormalizeModel(provider, rawModel);
            if (String.Equals(raw, "auto_discover", StringComparison.OrdinalIgnoreCase)) return "auto_discover";
            if (String.Equals(provider, "openrouter", StringComparison.OrdinalIgnoreCase))
            {
                if (raw.Length > 0 && raw.Contains("/") && !raw.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)) return raw;
                return "openrouter/free";
            }
            if (String.Equals(provider, "groq", StringComparison.OrdinalIgnoreCase))
            {
                return IsSupportedGroqModel(raw) ? raw : "llama-3.3-70b-versatile";
            }
            if (raw.Length == 0 || raw.StartsWith("llama-", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("google/gemma", StringComparison.OrdinalIgnoreCase) || raw.Contains("/"))
                return "gemini-2.5-flash";
            return raw;
        }

        private static string NormalizeProvider(string provider)
        {
            var value = (provider ?? "gemini").Trim().ToLowerInvariant();
            if (value != "gemini" && value != "openrouter" && value != "groq")
                throw new InvalidOperationException("المزود غير مدعوم. الخيارات: gemini أو openrouter أو groq.");
            return value;
        }

        private static IList<string> Prioritize(string provider, IEnumerable<string> source)
        {
            var models = (source ?? Enumerable.Empty<string>()).Where(x => !String.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.Ordinal).ToList();
            var preference = provider == "gemini" ? GeminiFallbackModels : provider == "openrouter" ? OpenRouterFallbackModels : GroqFallbackModels;
            return models.OrderBy(x => { var index = Array.IndexOf(preference, x); return index < 0 ? preference.Length : index; }).ThenBy(x => x, StringComparer.Ordinal).ToList();
        }

        private static IEnumerable<string> FallbackModels(string provider)
        {
            if (provider == "gemini") return GeminiFallbackModels;
            if (provider == "openrouter") return OpenRouterFallbackModels;
            return GroqFallbackModels;
        }

        private const int MaxResponseBytes = 2 * 1024 * 1024;
        private static readonly System.Text.RegularExpressions.Regex SecretPattern =
            new System.Text.RegularExpressions.Regex(
                @"(?i)(\bBearer\s+)[A-Za-z0-9._\-~+/]+=*|([?&](?:key|api_key|token|access_token)=)[^&\s""']+|(\b(?:AIza[0-9A-Za-z\-_]{20,}|sk-[A-Za-z0-9\-_]{16,}|gsk_[A-Za-z0-9\-_]{16,})\b)",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static async Task<string> ReadBoundedBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            if (response == null || response.Content == null) return String.Empty;
            if (response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength.Value > MaxResponseBytes)
                throw new InvalidOperationException("استجابة مزود الذكاء الاصطناعي أكبر من الحد المسموح.");
            using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var ms = new System.IO.MemoryStream())
            {
                var buffer = new byte[8192];
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (ms.Length + read > MaxResponseBytes)
                        throw new InvalidOperationException("استجابة مزود الذكاء الاصطناعي أكبر من الحد المسموح.");
                    ms.Write(buffer, 0, read);
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        private static string Redact(string message, string apiKey)
        {
            var value = message ?? String.Empty;
            if (!String.IsNullOrWhiteSpace(apiKey))
            {
                value = value.Replace(apiKey, "[مفتاح مخفي]");
                var escaped = Uri.EscapeDataString(apiKey);
                if (!String.Equals(escaped, apiKey, StringComparison.Ordinal))
                    value = value.Replace(escaped, "[مفتاح مخفي]");
            }
            value = SecretPattern.Replace(value, m => m.Groups[1].Success ? m.Groups[1].Value + "[مفتاح مخفي]" : m.Groups[2].Success ? m.Groups[2].Value + "[مفتاح مخفي]" : "[مفتاح مخفي]");
            return value.Length > 1200 ? value.Substring(0, 1200) : value;
        }

        private static bool JsonBool(JObject value, string key)
        {
            if (value == null || value[key] == null || value[key].Type == JTokenType.Null) return false;
            if (value[key].Type == JTokenType.Boolean) return value[key].Value<bool>();
            bool parsed;
            return Boolean.TryParse(value[key].ToString(), out parsed) && parsed;
        }
    }
}
