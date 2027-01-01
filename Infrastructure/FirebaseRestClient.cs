using System;
using System.Net;
using System.Net.Http;
using System.Collections.Generic;
using System.Text;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Infrastructure
{
    public sealed class FirebaseHttpException : InvalidOperationException
    {
        public HttpStatusCode StatusCode { get; private set; }
        public FirebaseHttpException(HttpStatusCode statusCode, string message) : base(message)
        {
            StatusCode = statusCode;
        }
    }

    public sealed class FirebaseNetworkException : InvalidOperationException
    {
        public FirebaseNetworkException(string message) : base(message) { }
    }

    public sealed class FirebaseRestClient
    {
        private readonly FirebaseConfig _config;
        private static readonly HttpClient Http = CreateClient();
        private static long _serverTimeOffsetMs;
        private static long _lastTrustedServerNowMs;
        private static readonly object ServerClockLock = new object();

        public static long TrustedServerNowMs()
        {
            lock (ServerClockLock)
            {
                var local = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var candidate = local + _serverTimeOffsetMs;
                var last = Interlocked.Read(ref _lastTrustedServerNowMs);
                if (candidate < last) candidate = last;
                else Interlocked.CompareExchange(ref _lastTrustedServerNowMs, candidate, last);
                return Math.Max(candidate, Interlocked.Read(ref _lastTrustedServerNowMs));
            }
        }

        private static void UpdateServerTimeOffset(HttpResponseMessage response)
        {
            if (response == null || !response.Headers.Date.HasValue) return;
            var serverMs = response.Headers.Date.Value.ToUnixTimeMilliseconds();
            var clientMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var targetOffset = serverMs - clientMs;
            // Win7 machines may have an RTC/CMOS clock that is wrong by hours or days.
            // Do not discard a useful HTTPS server Date merely because it differs by >10 minutes.
            // Use a five-year bound so Windows machines with depleted CMOS/RTC batteries
            // converge immediately to the HTTPS server Date header.
            const double maximumTrustedSkewMs = 5d * 365d * 24d * 60d * 60d * 1000d;
            if (Math.Abs((double)targetOffset) > maximumTrustedSkewMs)
            {
                System.Diagnostics.Trace.TraceWarning("Ignored Firebase Date header outside the five-year clock-skew safety bound.");
                return;
            }
            lock (ServerClockLock)
            {
                _serverTimeOffsetMs = targetOffset;
                var candidate = clientMs + _serverTimeOffsetMs;
                if (candidate > _lastTrustedServerNowMs) _lastTrustedServerNowMs = candidate;
            }
        }

        private static string Sanitize(string value)
        {
            return System.Text.RegularExpressions.Regex.Replace(value ?? String.Empty, @"([?&](?:auth|id_token|refresh_token|access_token|key)=)[^&\s]+", "$1[REDACTED]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        private static bool IsTransportFailure(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is FirebaseNetworkException ||
                    current is HttpRequestException ||
                    current is TaskCanceledException ||
                    current is TimeoutException ||
                    current is System.Net.Sockets.SocketException ||
                    current is WebException)
                    return true;
                var agg = current as AggregateException;
                if (agg != null)
                {
                    foreach (var inner in agg.InnerExceptions)
                    {
                        if (IsTransportFailure(inner)) return true;
                    }
                }
            }
            return false;
        }

        private static InvalidOperationException SafeRequestError(string operation, Exception ex)
        {
            var httpEx = ex as FirebaseHttpException;
            if (httpEx != null)
                return new FirebaseHttpException(httpEx.StatusCode, Sanitize(httpEx.Message));
            var message = ex == null ? String.Empty : Sanitize(ex.GetBaseException() == null ? ex.Message : ex.GetBaseException().Message);
            var safeMessage = operation + (String.IsNullOrWhiteSpace(message) ? "تعذر الاتصال بخدمة Firebase." : message);
            // Do not retain the original transport exception: HttpRequestException.ToString()
            // can include the full request URI and its ?auth= credential.
            if (IsTransportFailure(ex))
                return new FirebaseNetworkException(safeMessage);
            return new InvalidOperationException(safeMessage);
        }
        private static HttpClient CreateClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            if (ServicePointManager.DefaultConnectionLimit < 16) ServicePointManager.DefaultConnectionLimit = 16;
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
            UpdateServerTimeOffset(response);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string message = null;
                if (!String.IsNullOrWhiteSpace(body))
                {
                    try
                    {
                        var errJson = JToken.Parse(body) as JObject;
                        message = errJson?["error"]?.ToString();
                    }
                    catch (Newtonsoft.Json.JsonException)
                    {
                        var trimmed = body.Trim();
                        message = "HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase +
                                  (trimmed.Length > 0 ? " (" + (trimmed.Length > 180 ? trimmed.Substring(0, 180) + "..." : trimmed) + ")" : "");
                    }
                }
                if (String.IsNullOrWhiteSpace(message))
                    message = "HTTP " + (int)response.StatusCode + " " + (response.ReasonPhrase ?? "Error");
                throw new FirebaseHttpException(response.StatusCode, Sanitize("Firebase Realtime Database (HTTP " + (int)response.StatusCode + "): " + message));
            }
            if (String.IsNullOrWhiteSpace(body)) return JValue.CreateNull();
            try
            {
                return JToken.Parse(body);
            }
            catch (Newtonsoft.Json.JsonException ex)
            {
                throw new InvalidOperationException(Sanitize("Firebase Realtime Database returned invalid JSON (HTTP " + (int)response.StatusCode + "): " + ex.Message));
            }
        }
        public async Task<JToken> GetAsync(string path, string token)
        {
            try { using (var response = await Http.GetAsync(Url(path, token)).ConfigureAwait(false)) return await ReadResponse(response).ConfigureAwait(false); }
            catch (Exception ex) { throw SafeRequestError("تعذر قراءة بيانات Firebase: ", ex); }
        }
        public async Task<JObject> GetWithEtagAsync(string path, string token)
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, Url(path, token)))
                {
                    request.Headers.TryAddWithoutValidation("X-Firebase-ETag", "true");
                    using (var response = await Http.SendAsync(request).ConfigureAwait(false))
                    {
                        var json = await ReadResponse(response).ConfigureAwait(false);
                        IEnumerable<string> etags;
                        var etag = response.Headers.ETag != null ? response.Headers.ETag.ToString() : (response.Headers.TryGetValues("ETag", out etags) ? etags.FirstOrDefault() : null);
                        return new JObject { ["value"] = json, ["etag"] = etag };
                    }
                }
            }
            catch (Exception ex) { throw SafeRequestError("تعذر قراءة إصدار بيانات Firebase: ", ex); }
        }
        public async Task PutAsync(string path, string token, JToken value)
        {
            try { using (var response = await Http.PutAsync(Url(path, token), Content(value)).ConfigureAwait(false)) await ReadResponse(response).ConfigureAwait(false); }
            catch (Exception ex) { throw SafeRequestError("تعذر حفظ بيانات Firebase: ", ex); }
        }
        public async Task PatchAsync(string path, string token, JObject value)
        {
            try
            {
                using (var request = new HttpRequestMessage(new HttpMethod("PATCH"), Url(path, token)))
                {
                    request.Content = Content(value);
                    using (var response = await Http.SendAsync(request).ConfigureAwait(false)) await ReadResponse(response).ConfigureAwait(false);
                }
            }
            catch (Exception ex) { throw SafeRequestError("تعذر تحديث بيانات Firebase: ", ex); }
        }
        public async Task<bool> PutIfMatchAsync(string path, string token, JToken value, string etag)
        {
            try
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
            catch (Exception ex) { throw SafeRequestError("تعذر تنفيذ تحديث مشروط في Firebase: ", ex); }
        }
        public async Task DeleteAsync(string path, string token)
        {
            try { using (var response = await Http.DeleteAsync(Url(path, token)).ConfigureAwait(false)) await ReadResponse(response).ConfigureAwait(false); }
            catch (Exception ex) { throw SafeRequestError("تعذر حذف بيانات Firebase: ", ex); }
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
                var rawDetail = ex.GetBaseException() == null ? ex.Message : ex.GetBaseException().Message;
                var detail = Sanitize(rawDetail ?? String.Empty);
                throw new InvalidOperationException("فشل اختبار الاتصال بقاعدة Firebase عند قراءة " + readablePath + ": " + detail);
            }
        }
    }
}
