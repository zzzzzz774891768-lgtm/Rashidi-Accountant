using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Models;

namespace Rashidi.Accountant.Windows.Infrastructure
{
    public sealed class FirebaseAuthClient
    {
        private readonly FirebaseConfig _config;
        static FirebaseAuthClient()
        {
            System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
        }
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        private readonly SemaphoreSlim _refreshLock = new SemaphoreSlim(1, 1);
        public FirebaseAuthClient(FirebaseConfig config) { _config = config; }
        private string AuthUrl(string action) { return "https://identitytoolkit.googleapis.com/v1/" + action + "?key=" + Uri.EscapeDataString(_config.ApiKey); }
        private static StringContent JsonContent(JObject value) { return new StringContent(value.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json"); }
        private async Task<JObject> PostAsync(string url, JObject payload)
        {
            using (var response = await Http.PostAsync(url, JsonContent(payload)).ConfigureAwait(false))
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    try
                    {
                        var errObj = String.IsNullOrWhiteSpace(body) ? new JObject() : JObject.Parse(body);
                        throw new InvalidOperationException(ExplainAuthError(errObj));
                    }
                    catch (Newtonsoft.Json.JsonException)
                    {
                        throw new InvalidOperationException("Firebase Auth HTTP " + (int)response.StatusCode + ": " + (response.ReasonPhrase ?? "تعذر الاتصال بخدمة المصادقة."));
                    }
                }
                if (String.IsNullOrWhiteSpace(body)) return new JObject();
                try { return JObject.Parse(body); }
                catch (Newtonsoft.Json.JsonException ex) { throw new InvalidOperationException("Firebase Auth returned invalid JSON: " + ex.Message, ex); }
            }
        }
        public async Task<FirebaseSession> SignInAsync(string email, string password)
        {
            var data = await PostAsync(AuthUrl("accounts:signInWithPassword"), new JObject { ["email"] = (email ?? "").Trim().ToLowerInvariant(), ["password"] = password ?? "", ["returnSecureToken"] = true }).ConfigureAwait(false);
            return FromAuth(data);
        }
        public async Task<FirebaseSession> SignUpAsync(string email, string password, string displayName)
        {
            var data = await PostAsync(AuthUrl("accounts:signUp"), new JObject { ["email"] = (email ?? "").Trim().ToLowerInvariant(), ["password"] = password ?? "", ["displayName"] = displayName ?? "", ["returnSecureToken"] = true }).ConfigureAwait(false);
            return FromAuth(data);
        }
        public async Task SendPasswordResetAsync(string email)
        {
            await PostAsync(AuthUrl("accounts:sendOobCode"), new JObject { ["requestType"] = "PASSWORD_RESET", ["email"] = (email ?? "").Trim().ToLowerInvariant() }).ConfigureAwait(false);
        }
        public async Task<FirebaseSession> UpdateAccountAsync(string idToken, string displayName, string newPassword)
        {
            var payload = new JObject { ["idToken"] = idToken, ["returnSecureToken"] = true };
            if (!String.IsNullOrWhiteSpace(displayName)) payload["displayName"] = displayName.Trim();
            if (!String.IsNullOrWhiteSpace(newPassword)) payload["password"] = newPassword;
            return FromAuth(await PostAsync(AuthUrl("accounts:update"), payload).ConfigureAwait(false));
        }
        public async Task DeleteCurrentUserAsync(string idToken)
        {
            await PostAsync(AuthUrl("accounts:delete"), new JObject { ["idToken"] = idToken }).ConfigureAwait(false);
        }
        public async Task RefreshAsync(FirebaseSession session)
        {
            if (session == null || String.IsNullOrWhiteSpace(session.RefreshToken))
                throw new InvalidOperationException("رمز تجديد الجلسة غير متاح.");
            await _refreshLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!String.IsNullOrWhiteSpace(session.IdToken) && session.ExpiresAtUtc > DateTime.UtcNow.AddSeconds(10))
                    return;
                var expectedUid = session.Uid;
                var refreshToken = session.RefreshToken;
                if (String.IsNullOrWhiteSpace(expectedUid) || String.IsNullOrWhiteSpace(refreshToken))
                    throw new InvalidOperationException("هوية الجلسة أو رمز التجديد غير صالح.");
                var url = "https://securetoken.googleapis.com/v1/token?key=" + Uri.EscapeDataString(_config.ApiKey);
                using (var response = await Http.PostAsync(url, new StringContent("grant_type=refresh_token&refresh_token=" + Uri.EscapeDataString(refreshToken), Encoding.UTF8, "application/x-www-form-urlencoded")).ConfigureAwait(false))
                {
                    var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        string errMsg = null;
                        if (!String.IsNullOrWhiteSpace(body))
                        {
                            try
                            {
                                var errToken = JObject.Parse(body)["error"];
                                errMsg = errToken is JObject ? errToken["message"]?.ToString() : errToken?.ToString();
                            }
                            catch (Newtonsoft.Json.JsonException) { errMsg = "HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase; }
                        }
                        throw new InvalidOperationException(errMsg ?? "تعذر تجديد جلسة Firebase.");
                    }
                    JObject data;
                    try { data = String.IsNullOrWhiteSpace(body) ? new JObject() : JObject.Parse(body); }
                    catch (Newtonsoft.Json.JsonException ex) { throw new InvalidOperationException("Firebase Token returned invalid JSON: " + ex.Message, ex); }
                    var refreshedToken = data["id_token"]?.ToString();
                    var returnedUid = data["user_id"]?.ToString();
                    if (String.IsNullOrWhiteSpace(refreshedToken) || String.IsNullOrWhiteSpace(returnedUid))
                        throw new InvalidOperationException("لم يُرجع Firebase رمز جلسة أو معرف مستخدم صالحاً عند التجديد.");
                    if (!String.Equals(expectedUid, returnedUid, StringComparison.Ordinal))
                        throw new UnauthorizedAccessException("معرف المستخدم الذي أعاده Firebase لا يطابق الجلسة الحالية.");
                    // SignOutAsync clears both tokens while holding its own lock. Never resurrect that session.
                    if (!String.Equals(session.Uid, expectedUid, StringComparison.Ordinal) ||
                        !String.Equals(session.RefreshToken, refreshToken, StringComparison.Ordinal) ||
                        String.IsNullOrWhiteSpace(session.RefreshToken))
                        throw new UnauthorizedAccessException("انتهت الجلسة أثناء التجديد؛ تم تجاهل الاستجابة المتأخرة.");
                    var seconds = ParseExpiresIn(data["expires_in"]);
                    session.IdToken = refreshedToken;
                    var nextRefresh = data["refresh_token"]?.ToString();
                    if (!String.IsNullOrWhiteSpace(nextRefresh)) session.RefreshToken = nextRefresh;
                    session.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(seconds - 60L);
                }
            }
            finally { _refreshLock.Release(); }
        }

        private static int ParseExpiresIn(JToken token)
        {
            long seconds;
            if (token == null || !Int64.TryParse(token.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out seconds) || seconds < 120L || seconds > 30L * 24L * 60L * 60L)
                throw new InvalidOperationException("أعاد Firebase مدة صلاحية غير منطقية لرمز الجلسة.");
            return (int)Math.Min(Int32.MaxValue, seconds);
        }
        private static FirebaseSession FromAuth(JObject data)
        {
            var idToken = data["idToken"]?.ToString();
            if (String.IsNullOrWhiteSpace(idToken))
                throw new InvalidOperationException("لم يُرجع Firebase رمز جلسة صالحاً.");
            var uid = data["localId"]?.ToString();
            if (String.IsNullOrWhiteSpace(uid)) throw new InvalidOperationException("لم يُرجع Firebase معرف المستخدم.");
            var seconds = ParseExpiresIn(data["expiresIn"]);
            return new FirebaseSession {
                Uid = uid, Email = data["email"]?.ToString(), Name = data["displayName"]?.ToString(),
                IdToken = idToken, RefreshToken = data["refreshToken"]?.ToString(),
                ExpiresAtUtc = DateTime.UtcNow.AddSeconds(seconds - 60L)
            };
        }
        private static string ExplainAuthError(JObject body)
        {
            var errToken = body == null ? null : body["error"];
            var msg = (errToken is JObject ? errToken["message"]?.ToString() : errToken?.ToString()) ?? "تعذر الاتصال بخدمة المصادقة.";
            switch (msg)
            {
                case "EMAIL_EXISTS": return "البريد الإلكتروني مسجل مسبقاً.";
                case "EMAIL_NOT_FOUND": case "INVALID_LOGIN_CREDENTIALS": case "INVALID_PASSWORD": return "البريد الإلكتروني أو كلمة المرور غير صحيحة.";
                case "WEAK_PASSWORD": return "كلمة المرور يجب أن تكون 6 أحرف على الأقل.";
                case "INVALID_EMAIL": return "صيغة البريد الإلكتروني غير صحيحة.";
                case "USER_DISABLED": return "تم تعطيل هذا الحساب.";
                case "TOO_MANY_ATTEMPTS_TRY_LATER": return "محاولات كثيرة؛ حاول لاحقاً.";
                default: return "Firebase Auth: " + msg;
            }
        }
    }
}
