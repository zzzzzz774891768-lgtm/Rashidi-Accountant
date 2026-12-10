using System;
using System.Net;
using System.Net.Http;
using System.Collections.Generic;
using System.Text;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Infrastructure
{
    public sealed class FirebaseRestClient
    {
        private readonly FirebaseConfig _config;
        private static readonly HttpClient Http = CreateClient();
        private static HttpClient CreateClient()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            return new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        }
        public FirebaseRestClient(FirebaseConfig config) { _config = config; }
        private string Url(string path, string token)
        {
            var clean = (path ?? "").Trim('/');
            var segments = clean.Length == 0 ? "" : String.Join("/", clean.Split('/').Select(Uri.EscapeDataString));
            return _config.DatabaseUrl + (segments.Length == 0 ? "/" : "/" + segments) + ".json?auth=" + Uri.EscapeDataString(token ?? "");
        }
        private static StringContent Content(JToken value) { return new StringContent(value == null ? "null" : value.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json"); }
        private static async Task<JToken> ReadResponse(HttpResponseMessage response)
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            JToken json = String.IsNullOrWhiteSpace(body) ? JValue.CreateNull() : JToken.Parse(body);
            if (!response.IsSuccessStatusCode)
            {
                var message = (json as JObject)?["error"]?.ToString() ?? response.ReasonPhrase;
                throw new InvalidOperationException("Firebase Realtime Database: " + message);
            }
            return json;
        }
        public async Task<JToken> GetAsync(string path, string token)
        {
            using (var response = await Http.GetAsync(Url(path, token)).ConfigureAwait(false)) return await ReadResponse(response).ConfigureAwait(false);
        }
        public async Task<JObject> GetWithEtagAsync(string path, string token)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, Url(path, token));
            request.Headers.TryAddWithoutValidation("X-Firebase-ETag", "true");
            using (var response = await Http.SendAsync(request).ConfigureAwait(false))
            {
                var json = await ReadResponse(response).ConfigureAwait(false);
                IEnumerable<string> etags;
                var etag = response.Headers.ETag != null ? response.Headers.ETag.ToString() : (response.Headers.TryGetValues("ETag", out etags) ? etags.FirstOrDefault() : null);
                return new JObject { ["value"] = json, ["etag"] = etag };
            }
        }
        public async Task PutAsync(string path, string token, JToken value)
        {
            using (var response = await Http.PutAsync(Url(path, token), Content(value)).ConfigureAwait(false)) await ReadResponse(response).ConfigureAwait(false);
        }
        public async Task PatchAsync(string path, string token, JObject value)
        {
            using (var request = new HttpRequestMessage(new HttpMethod("PATCH"), Url(path, token)))
            {
                request.Content = Content(value);
                using (var response = await Http.SendAsync(request).ConfigureAwait(false)) await ReadResponse(response).ConfigureAwait(false);
            }
        }
        public async Task<bool> PutIfMatchAsync(string path, string token, JToken value, string etag)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Put, Url(path, token)))
            {
                request.Headers.TryAddWithoutValidation("If-Match", etag);
                request.Content = Content(value);
                using (var response = await Http.SendAsync(request).ConfigureAwait(false))
                {
                    if (response.StatusCode == HttpStatusCode.PreconditionFailed) return false;
                    await ReadResponse(response).ConfigureAwait(false);
                    return true;
                }
            }
        }
        public async Task DeleteAsync(string path, string token)
        {
            using (var response = await Http.DeleteAsync(Url(path, token)).ConfigureAwait(false)) await ReadResponse(response).ConfigureAwait(false);
        }
        public async Task<bool> ProbeAsync(string token, string readablePath)
        {
            try
            {
                await GetAsync(readablePath, token).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                var detail = ex.GetBaseException() == null ? ex.Message : ex.GetBaseException().Message;
                throw new InvalidOperationException("فشل اختبار الاتصال بقاعدة Firebase عند قراءة " + readablePath + ": " + detail, ex);
            }
        }
    }
}
