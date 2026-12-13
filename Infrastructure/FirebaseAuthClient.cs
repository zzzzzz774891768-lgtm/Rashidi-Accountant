using System;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Models;

namespace Rashidi.Accountant.Windows.Infrastructure
{
    public sealed class FirebaseAuthClient
    {
        private readonly FirebaseConfig _config;
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        public FirebaseAuthClient(FirebaseConfig config) { _config = config; }
        private string AuthUrl(string action) { return "https://identitytoolkit.googleapis.com/v1/" + action + "?key=" + Uri.EscapeDataString(_config.ApiKey); }
        private static StringContent JsonContent(JObject value) { return new StringContent(value.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json"); }
        private async Task<JObject> PostAsync(string url, JObject payload)
        {
            using (var response = await Http.PostAsync(url, JsonContent(payload)).ConfigureAwait(false))
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                JObject parsed = String.IsNullOrWhiteSpace(body) ? new JObject() : JObject.Parse(body);
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(ExplainAuthError(parsed));
                return parsed;
            }
        }
        public async Task<FirebaseSession> SignInAsync(string email, string password)
        {
            var data = await PostAsync(AuthUrl("accounts:signInWithPassword"), new JObject { ["email"] = email.Trim().ToLowerInvariant(), ["password"] = password, ["returnSecureToken"] = true }).ConfigureAwait(false);
            return FromAuth(data);
        }
        public async Task<FirebaseSession> SignUpAsync(string email, string password, string displayName)
        {
            var data = await PostAsync(AuthUrl("accounts:signUp"), new JObject { ["email"] = email.Trim().ToLowerInvariant(), ["password"] = password, ["displayName"] = displayName ?? "", ["returnSecureToken"] = true }).ConfigureAwait(false);
            return FromAuth(data);
        }
        public async Task SendPasswordResetAsync(string email)
        {
            await PostAsync(AuthUrl("accounts:sendOobCode"), new JObject { ["requestType"] = "PASSWORD_RESET", ["email"] = email.Trim().ToLowerInvariant() }).ConfigureAwait(false);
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
            var url = "https://securetoken.googleapis.com/v1/token?key=" + Uri.EscapeDataString(_config.ApiKey);
            using (var response = await Http.PostAsync(url, new StringContent("grant_type=refresh_token&refresh_token=" + Uri.EscapeDataString(session.RefreshToken), Encoding.UTF8, "application/x-www-form-urlencoded")).ConfigureAwait(false))
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                var data = JObject.Parse(body);
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(data["error"]?["message"]?.ToString() ?? "تعذر تجديد جلسة Firebase.");
                session.IdToken = data["id_token"]?.ToString();
                session.RefreshToken = data["refresh_token"]?.ToString() ?? session.RefreshToken;
                int seconds; Int32.TryParse(data["expires_in"]?.ToString(), out seconds);
                session.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, seconds - 60));
            }
        }
        private static FirebaseSession FromAuth(JObject data)
        {
            int seconds; Int32.TryParse(data["expiresIn"]?.ToString(), out seconds);
            return new FirebaseSession {
                Uid = data["localId"]?.ToString(), Email = data["email"]?.ToString(), Name = data["displayName"]?.ToString(),
                IdToken = data["idToken"]?.ToString(), RefreshToken = data["refreshToken"]?.ToString(),
                ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, seconds - 60))
            };
        }
        private static string ExplainAuthError(JObject body)
        {
            var msg = body["error"]?["message"]?.ToString() ?? "تعذر الاتصال بخدمة المصادقة.";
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
