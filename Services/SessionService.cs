using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Infrastructure;
using Rashidi.Accountant.Windows.Models;

namespace Rashidi.Accountant.Windows.Services
{
    public sealed class SessionService
    {
        private readonly FirebaseConfig _config;
        private readonly FirebaseAuthClient _auth;
        private readonly FirebaseRestClient _db;
        private readonly LocalStore _local;
        private readonly LocalStore _fallbackSessionStore;
        private bool _mirrorFallbackSession;
        public string CurrentDeviceId { get { return GetDeviceId(_local); } }
        public SessionService(FirebaseConfig config, FirebaseAuthClient auth, FirebaseRestClient db, LocalStore local)
            : this(config, auth, db, local, null, false) { }

        private SessionService(FirebaseConfig config, FirebaseAuthClient auth, FirebaseRestClient db, LocalStore local, LocalStore fallbackSessionStore, bool mirrorFallbackSession)
        {
            _config = config; _auth = auth; _db = db; _local = local;
            _fallbackSessionStore = fallbackSessionStore;
            _mirrorFallbackSession = mirrorFallbackSession;
        }

        /// <summary>Create a session service bound to the given account's isolated local store.</summary>
        public SessionService ForLocalStore(LocalStore local) { return ForLocalStore(local, true); }

        /// <summary>Prepare another account without replacing the startup session until the switch commits.</summary>
        public SessionService ForLocalStore(LocalStore local, bool mirrorFallbackSession)
        {
            if (local == null) throw new ArgumentNullException("local");
            return new SessionService(_config, _auth, _db, local, _fallbackSessionStore ?? _local, mirrorFallbackSession);
        }

        public async Task<FirebaseSession> SignInAsync(string email, string password)
        {
            var session = await _auth.SignInAsync(email, password).ConfigureAwait(false);
            return await ResolveDirectorySessionAsync(session).ConfigureAwait(false);
        }

        public async Task<FirebaseSession> SignUpOwnerAsync(string name, string storeName, string email, string password, string invitationCode)
        {
            email = (email ?? "").Trim().ToLowerInvariant(); name = (name ?? "").Trim(); storeName = (storeName ?? "").Trim(); invitationCode = NormalizeInvitationCode(invitationCode);
            if (email.Length == 0 || !email.Contains("@")) throw new InvalidOperationException("يرجى إدخال بريد إلكتروني صحيح.");
            if (password == null || password.Length < 6) throw new InvalidOperationException("كلمة المرور يجب أن تكون 6 أحرف على الأقل.");
            if (String.IsNullOrWhiteSpace(invitationCode)) throw new InvalidOperationException("رمز الدعوة غير صالح. يجب ألا يحتوي محارف Firebase المحظورة.");
            var session = await _auth.SignUpAsync(email, password, name).ConfigureAwait(false);
            var codeClaimed = false;
            try
            {
                codeClaimed = await ClaimInvitationAsync(invitationCode, session.Uid, session.IdToken).ConfigureAwait(false);
                if (!codeClaimed) throw new InvalidOperationException("رمز الدعوة غير صالح أو مستخدم مسبقاً.");
                session.Name = name; session.OwnerUid = session.Uid; session.OwnerRoomKey = FirebasePaths.OwnerRoomKey(session.Uid); session.IsOwner = true; session.IsSubUser = false; session.RoleLabel = "مالك";
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var store = new JObject { ["ownerUid"] = session.Uid, ["cloudRoomId"] = session.OwnerRoomKey, ["name"] = storeName, ["ownerName"] = name, ["email"] = email, ["invitationCodeUsed"] = invitationCode, ["storeUpdatedAt"] = now };
                await _db.PatchAsync(FirebasePaths.RoomNode(session.OwnerRoomKey, "store"), session.IdToken, store).ConfigureAwait(false);
                var directory = new JObject { ["firebaseUid"] = session.Uid, ["ownerUid"] = session.Uid, ["ownerRoomKey"] = session.OwnerRoomKey, ["email"] = email, ["name"] = name, ["storeName"] = storeName, ["isOwner"] = true, ["isSubUser"] = false, ["invitationCodeUsed"] = invitationCode, ["updatedAt"] = now };
                await _db.PutAsync(FirebasePaths.UserDirectory(email), session.IdToken, directory).ConfigureAwait(false);
                session.Permissions = FullOwnerPermissions();
                PersistSession(session);
                await RegisterDeviceAsync(session).ConfigureAwait(false);
                return session;
            }
            catch
            {
                // Roll back every partially-created owner artifact. The invitation is released only
                // when its current used_by_uid still matches this just-created Auth UID.
                if (codeClaimed)
                {
                    try { await _db.DeleteAsync(FirebasePaths.UserDirectory(email), session.IdToken).ConfigureAwait(false); } catch { }
                    try { await _db.DeleteAsync(FirebasePaths.BaseRoom(session.OwnerRoomKey), session.IdToken).ConfigureAwait(false); } catch { }
                    try { await ReleaseInvitationClaimAsync(invitationCode, session.Uid, session.IdToken).ConfigureAwait(false); } catch { }
                }
                try { await _auth.DeleteCurrentUserAsync(session.IdToken).ConfigureAwait(false); } catch { }
                throw;
            }
        }

        private async Task ReleaseInvitationClaimAsync(string code, string uid, string idToken)
        {
            var result = await _db.GetWithEtagAsync(FirebasePaths.Invitation(code), idToken).ConfigureAwait(false);
            var value = result["value"] as JObject;
            var etag = result["etag"]?.ToString();
            if (value == null || String.IsNullOrWhiteSpace(etag) ||
                !String.Equals(value["used_by_uid"]?.ToString(), uid, StringComparison.Ordinal) ||
                value["is_used"] == null || value["is_used"].Type != JTokenType.Boolean || !value["is_used"].Value<bool>()) return;
            var released = (JObject)value.DeepClone();
            released["is_used"] = false;
            released.Remove("used_by_uid");
            await _db.PutIfMatchAsync(FirebasePaths.Invitation(code), idToken, released, etag).ConfigureAwait(false);
        }

        private static string NormalizeInvitationCode(string rawCode)
        {
            var clean = (rawCode ?? "").Trim();
            if (clean.Length == 0) return null;
            // Mirrors InvitationCodePolicy.normalize in the Android source.
            if (clean.IndexOfAny(new[] { '.', '#', '$', '[', ']', '/' }) >= 0) return null;
            return clean;
        }

        private async Task<bool> ClaimInvitationAsync(string code, string uid, string idToken)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                var result = await _db.GetWithEtagAsync(FirebasePaths.Invitation(code), idToken).ConfigureAwait(false);
                var value = result["value"] as JObject;
                // Source parity: an invitation is valid only when the node exists and is_used is an actual Boolean false.
                if (value == null || value["is_used"] == null || value["is_used"].Type != JTokenType.Boolean || value["is_used"].Value<bool>() != false) return false;
                var etag = result["etag"]?.ToString();
                if (String.IsNullOrWhiteSpace(etag)) throw new InvalidOperationException("لم يُرجع Firebase علامة ETag اللازمة لحجز رمز الدعوة ذرياً.");
                var changed = (JObject)value.DeepClone(); changed["is_used"] = true; changed["used_by_uid"] = uid;
                if (await _db.PutIfMatchAsync(FirebasePaths.Invitation(code), idToken, changed, etag).ConfigureAwait(false)) return true;
            }
            return false;
        }

        private async Task<FirebaseSession> ResolveDirectorySessionAsync(FirebaseSession session)
        {
            var email = (session.Email ?? "").Trim().ToLowerInvariant();
            if (email.Length == 0 || String.IsNullOrWhiteSpace(session.Uid)) throw new InvalidOperationException("تعذر تحديد هوية Firebase.");
            var dir = await _db.GetAsync(FirebasePaths.UserDirectory(email), session.IdToken).ConfigureAwait(false) as JObject;
            if (dir != null && IsTrue(dir["isSubUser"]))
            {
                var ownerUid = dir["ownerUid"]?.ToString();
                if (String.IsNullOrWhiteSpace(ownerUid)) ownerUid = session.Uid;
                var directoryRoom = dir["ownerRoomKey"]?.ToString();
                if (String.IsNullOrWhiteSpace(directoryRoom)) directoryRoom = dir["cloudRoomId"]?.ToString();
                var room = FirebasePaths.NormalizeRoomKey(String.IsNullOrWhiteSpace(directoryRoom) ? FirebasePaths.OwnerRoomKey(ownerUid) : directoryRoom);
                var guard = await _db.GetAsync(FirebasePaths.DeletedRoomGuard(room), session.IdToken).ConfigureAwait(false) as JObject;
                if (IsTrue(guard?["deleted"])) throw new InvalidOperationException("تم حذف الغرفة السحابية التابعة لهذا الحساب.");
                var sub = await _db.GetAsync(FirebasePaths.RoomItem(room, "users", session.Uid), session.IdToken).ConfigureAwait(false) as JObject;
                if (sub == null || IsTrue(sub["isDeleted"]) || IsTrue(sub["isSuspended"]) || IsFalse(sub["active"]) || IsTrue(sub["forceLogout"]) || IsSubUserAccessDenied(sub))
                    throw new InvalidOperationException("الحساب الفرعي محذوف أو موقوف أو لا يملك صلاحية الوصول.");
                session.Name = sub["name"]?.ToString() ?? dir["name"]?.ToString() ?? email.Split('@')[0];
                session.OwnerUid = ownerUid; session.OwnerRoomKey = room; session.IsOwner = false; session.IsSubUser = true; session.RoleLabel = sub["roleLabel"]?.ToString() ?? "مستخدم فرعي";
                var permissions = (sub["permissions"] as JObject) ?? (dir["permissions"] as JObject);
                session.Permissions = ReadPermissions(permissions);
                await EnsureDeviceAuthorizationAsync(session).ConfigureAwait(false);
                await RegisterDeviceAsync(session).ConfigureAwait(false);
                PersistSession(session); return session;
            }

            session.Name = dir?["name"]?.ToString() ?? session.Name ?? email.Split('@')[0];
            session.OwnerUid = session.Uid;
            var ownerRoom = dir?["ownerRoomKey"]?.ToString();
            if (String.IsNullOrWhiteSpace(ownerRoom)) ownerRoom = dir?["cloudRoomId"]?.ToString();
            session.OwnerRoomKey = FirebasePaths.NormalizeRoomKey(String.IsNullOrWhiteSpace(ownerRoom) ? FirebasePaths.OwnerRoomKey(session.Uid) : ownerRoom);
            session.IsOwner = true; session.IsSubUser = false; session.RoleLabel = "مالك"; session.Permissions = FullOwnerPermissions();
            await EnsureDeviceAuthorizationAsync(session).ConfigureAwait(false);
            await _db.PatchAsync(FirebasePaths.RoomNode(session.OwnerRoomKey, "store"), session.IdToken, new JObject { ["ownerUid"] = session.Uid, ["cloudRoomId"] = session.OwnerRoomKey }).ConfigureAwait(false);
            await _db.PatchAsync(FirebasePaths.UserDirectory(email), session.IdToken, new JObject { ["firebaseUid"] = session.Uid, ["ownerUid"] = session.Uid, ["ownerRoomKey"] = session.OwnerRoomKey, ["email"] = email, ["name"] = session.Name, ["isOwner"] = true, ["isSubUser"] = false, ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }).ConfigureAwait(false);
            await RegisterDeviceAsync(session).ConfigureAwait(false);
            PersistSession(session);
            return session;
        }

        private async Task EnsureDeviceAuthorizationAsync(FirebaseSession session)
        {
            var deviceId = GetDeviceId(_local);
            var kick = await _db.GetAsync(FirebasePaths.RoomKickedDeviceItem(session.OwnerRoomKey, deviceId), session.IdToken).ConfigureAwait(false);
            if (IsKickSnapshotTargetingSession(kick, session))
                throw new InvalidOperationException("تم إلغاء تفويض هذا الجهاز من قِبل مدير النظام.");

            try
            {
                var device = await _db.GetAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "devices", deviceId), session.IdToken).ConfigureAwait(false) as JObject;
                if (IsTrue(device?["forceLogout"]))
                    throw new InvalidOperationException("تم تسجيل خروج هذا الجهاز عن بُعد من قبل المالك.");
            }
            catch (Exception ex)
            {
                // Android permits a shared sub-user device when device-node reads are denied,
                // because the sub-user record and kicked_devices node have already been checked.
                var message = ex.GetBaseException().Message ?? "";
                var permissionDenied = message.IndexOf("PERMISSION_DENIED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       message.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!(session.IsSubUser && permissionDenied)) throw;
            }
        }

        private static bool IsKickSnapshotTargetingSession(JToken kick, FirebaseSession session)
        {
            if (kick == null || kick.Type == JTokenType.Null || (kick.Type == JTokenType.Boolean && !kick.Value<bool>()) || kick.ToString() == "false") return false;
            var obj = kick as JObject;
            var targetUid = obj?["firebaseUid"]?.ToString();
            if (String.IsNullOrWhiteSpace(targetUid)) targetUid = obj?["targetUid"]?.ToString();
            if (!String.IsNullOrWhiteSpace(targetUid)) return String.Equals(targetUid.Trim(), session.Uid, StringComparison.Ordinal);
            var kickedByUid = obj?["kickedByUid"]?.ToString();
            if (session.IsOwner && !String.IsNullOrWhiteSpace(kickedByUid) && String.Equals(kickedByUid.Trim(), session.Uid, StringComparison.Ordinal)) return false;
            return true;
        }

        private static bool IsSubUserAccessDenied(JObject sub)
        {
            var canAccess = sub == null ? null : sub["canAccess"];
            if (canAccess != null && canAccess.Type != JTokenType.Null)
            {
                bool granted;
                return !Boolean.TryParse(canAccess.ToString(), out granted) || !granted;
            }
            // Legacy sub-users without canAccess stay valid only if no other suspension/revocation flag is set.
            return IsTrue(sub?["isDeleted"]) || IsTrue(sub?["isSuspended"]) || IsFalse(sub?["active"]) || IsTrue(sub?["forceLogout"]);
        }

        private static bool IsTrue(JToken value)
        {
            if (value == null || value.Type == JTokenType.Null) return false;
            bool parsed;
            return Boolean.TryParse(value.ToString(), out parsed) && parsed;
        }

        private static bool IsFalse(JToken value)
        {
            if (value == null || value.Type == JTokenType.Null) return false;
            bool parsed;
            return Boolean.TryParse(value.ToString(), out parsed) && !parsed;
        }

        private async Task RegisterDeviceAsync(FirebaseSession session)
        {
            var id = GetDeviceId(_local);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var dev = new JObject { ["id"] = id, ["deviceId"] = id, ["firebaseUid"] = session.Uid, ["userEmail"] = session.Email, ["userName"] = session.Name, ["deviceName"] = Environment.MachineName, ["platform"] = "Windows Desktop x86", ["isOwner"] = session.IsOwner, ["isSubUser"] = session.IsSubUser, ["online"] = true, ["lastSeen"] = now, ["forceLogout"] = false };
            await _db.PutAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "devices", id), session.IdToken, dev).ConfigureAwait(false);
        }
        public static string GetDeviceId(LocalStore local = null)
        {
            // MachineGuid alone is the stable machine identity required by the Android parity contract.
            // A computer rename must not silently create a second registered device.
            var machineGuid = ReadMachineGuid();
            var seed = !String.IsNullOrWhiteSpace(machineGuid)
                ? "MACHINEGUID|" + machineGuid.Trim().ToUpperInvariant()
                : "FALLBACK|" + (Environment.MachineName ?? "UNKNOWN").Trim().ToUpperInvariant() + "|" + (Environment.GetEnvironmentVariable("SystemDrive") ?? "").ToUpperInvariant();
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(seed));
                var hex = BitConverter.ToString(hash).Replace("-", "").ToUpperInvariant();
                return "WIN-" + hex.Substring(0, 20);
            }
        }

        private static string ReadMachineGuid()
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    using (var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography", false))
                    {
                        var value = key == null ? null : key.GetValue("MachineGuid") as string;
                        if (!String.IsNullOrWhiteSpace(value)) return value;
                    }
                }
                catch { /* Try the other registry view and use a deterministic fallback if unavailable. */ }
            }
            return null;
        }
        public async Task<FirebaseSession> RestoreSessionAsync()
        {
            var raw = _local.LoadProtectedSession(); if (raw == null) return null;
            var s = DeserializeSession(raw); if (s == null || String.IsNullOrWhiteSpace(s.RefreshToken)) return null;
            try { await _auth.RefreshAsync(s).ConfigureAwait(false); }
            catch
            {
                // Offline re-entry is allowed only while the previously issued Firebase ID token is still unexpired.
                if (!String.IsNullOrWhiteSpace(s.IdToken) && s.ExpiresAtUtc > DateTime.UtcNow) return s;
                throw;
            }
            // Once refresh succeeds, re-resolve the directory and security flags exactly as a fresh login.
            // Directory lookup failures must not silently downgrade the user to a cached owner session.
            return await ResolveDirectorySessionAsync(s).ConfigureAwait(false);
        }
        public async Task<string> GetFreshTokenAsync(FirebaseSession session)
        {
            if (session.ExpiresAtUtc <= DateTime.UtcNow.AddSeconds(10)) { await _auth.RefreshAsync(session).ConfigureAwait(false); PersistSession(session); }
            return session.IdToken;
        }

        public async Task<long> WipeRoomAsync(FirebaseSession session, string password, string confirmation)
        {
            EnsureOwnerForDestructiveAction(session);
            if (!String.Equals(confirmation, "مسح الكل", StringComparison.Ordinal)) throw new InvalidOperationException("يجب كتابة عبارة التأكيد «مسح الكل» حرفياً.");
            var reauth = await ReauthenticateOwnerAsync(session, password).ConfigureAwait(false);
            var basePath = FirebasePaths.BaseRoom(session.OwnerRoomKey);
            var oldWipe = await _db.GetAsync(FirebasePaths.RoomWipeEpoch(session.OwnerRoomKey), reauth.IdToken).ConfigureAwait(false);
            var oldMeta = await _db.GetAsync(FirebasePaths.MetaWipeEpoch(session.OwnerRoomKey), reauth.IdToken).ConfigureAwait(false);
            long a = 0, b = 0; Int64.TryParse(oldWipe == null ? "" : oldWipe.ToString(), out a); Int64.TryParse(oldMeta == null ? "" : oldMeta.ToString(), out b);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); var epoch = Math.Max(now, Math.Max(a, b) + 1L);
            var updates = new JObject {
                ["roomWipeMeta"] = new JObject { ["wipeEpoch"] = epoch, ["wipedAt"] = epoch, ["wipedByUid"] = session.Uid },
                ["meta/roomWipeEpochV15"] = epoch
            };
            foreach (var collection in WipeCollections()) updates[collection] = JValue.CreateNull();
            await _db.PatchAsync(basePath, reauth.IdToken, updates).ConfigureAwait(false);
            var verifiedA = await _db.GetAsync(FirebasePaths.RoomWipeEpoch(session.OwnerRoomKey), reauth.IdToken).ConfigureAwait(false);
            var verifiedB = await _db.GetAsync(FirebasePaths.MetaWipeEpoch(session.OwnerRoomKey), reauth.IdToken).ConfigureAwait(false);
            long va = 0, vb = 0; Int64.TryParse(verifiedA == null ? "" : verifiedA.ToString(), out va); Int64.TryParse(verifiedB == null ? "" : verifiedB.ToString(), out vb);
            if (Math.Max(va, vb) < epoch) throw new InvalidOperationException("لم يتم التحقق من ختم المسح السحابي؛ لم تُمسح البيانات المحلية.");
            _local.ClearCollections(WipeCollections(), epoch);
            return epoch;
        }

        public async Task DeleteOwnerAccountCompletelyAsync(FirebaseSession session, string password, string confirmation)
        {
            EnsureOwnerForDestructiveAction(session);
            if (!String.Equals(confirmation, "حذف الحساب نهائياً", StringComparison.Ordinal)) throw new InvalidOperationException("اكتب «حذف الحساب نهائياً» حرفياً لتأكيد العملية.");
            var reauth = await ReauthenticateOwnerAsync(session, password).ConfigureAwait(false);
            var cleanRoom = FirebasePaths.NormalizeRoomKey(session.OwnerRoomKey);
            var guardPath = FirebasePaths.DeletedRoomGuard(cleanRoom);
            var existing = await _db.GetAsync(guardPath, reauth.IdToken).ConfigureAwait(false) as JObject;
            if (existing == null || existing["deleted"]?.Value<bool>() != true)
                await _db.PutAsync(guardPath, reauth.IdToken, new JObject { ["deleted"] = true, ["deletedAt"] = new JObject { [".sv"] = "timestamp" } }).ConfigureAwait(false);
            await _db.DeleteAsync(FirebasePaths.UserDirectory(session.Email), reauth.IdToken).ConfigureAwait(false);
            await _db.DeleteAsync(FirebasePaths.BaseRoom(cleanRoom), reauth.IdToken).ConfigureAwait(false);
            var remaining = await _db.GetAsync(FirebasePaths.BaseRoom(cleanRoom), reauth.IdToken).ConfigureAwait(false);
            if (remaining != null && remaining.Type != JTokenType.Null) throw new InvalidOperationException("ما زالت بيانات الغرفة موجودة؛ لم يتم حذف حساب Auth.");
            // Authentication deletion is deliberately last, after the guard, directory and room are removed.
            await _auth.DeleteCurrentUserAsync(reauth.IdToken).ConfigureAwait(false);
            _local.ClearAllCloudData();
        }

        private async Task<FirebaseSession> ReauthenticateOwnerAsync(FirebaseSession session, string password)
        {
            if (String.IsNullOrWhiteSpace(session.Email) || String.IsNullOrWhiteSpace(password)) throw new InvalidOperationException("أدخل كلمة مرور المالك لإعادة المصادقة.");
            var reauth = await _auth.SignInAsync(session.Email, password).ConfigureAwait(false);
            if (!String.Equals(reauth.Uid, session.Uid, StringComparison.Ordinal)) throw new UnauthorizedAccessException("بيانات إعادة المصادقة لا تخص مالك الغرفة الحالي.");
            return reauth;
        }

        private static void EnsureOwnerForDestructiveAction(FirebaseSession session)
        {
            if (session == null || !session.IsOwner || session.IsSubUser || String.IsNullOrWhiteSpace(session.Uid) || String.IsNullOrWhiteSpace(session.OwnerRoomKey))
                throw new UnauthorizedAccessException("هذه العملية متاحة لمالك الغرفة فقط.");
        }

        private static string[] WipeCollections()
        {
            return new[] { "accounts", "products", "warehouses", "invoices", "transactions", "stockMovements", "stockAdjustments", "dailyJournalEntries", "dailyRepaymentSchedules", "dailyClosings", "serviceOrders", "printingCopyRecordsV31", "quotations", "auditLogs", "deleted_items" };
        }
        public async Task KickDeviceAsync(FirebaseSession session, string targetDeviceId)
        {
            if (session == null || !session.IsOwner || session.IsSubUser) throw new UnauthorizedAccessException("طرد الأجهزة متاح لمالك الغرفة فقط.");
            if (String.IsNullOrWhiteSpace(targetDeviceId)) throw new InvalidOperationException("معرف الجهاز غير صالح.");
            if (String.Equals(FirebasePaths.Sanitize(targetDeviceId), CurrentDeviceId, StringComparison.Ordinal)) throw new InvalidOperationException("لا يمكن طرد الجهاز الذي تستخدمه حالياً.");
            var token = await GetFreshTokenAsync(session).ConfigureAwait(false);
            var safeId = FirebasePaths.Sanitize(targetDeviceId);
            var device = await _db.GetAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "devices", safeId), token).ConfigureAwait(false) as JObject;
            if (device == null) throw new InvalidOperationException("الجهاز غير موجود في قائمة الأجهزة المتصلة.");
            var uid = device["firebaseUid"] == null ? "" : device["firebaseUid"].ToString();
            var payload = new JObject {
                ["kickedAt"] = new JObject { [".sv"] = "timestamp" },
                ["deviceId"] = safeId,
                ["kickedByUid"] = session.Uid,
                ["firebaseUid"] = uid
            };
            var updates = new JObject {
                ["kicked_devices/" + safeId] = payload,
                ["devices/" + safeId] = JValue.CreateNull(),
                ["deleted_items/devices/" + safeId] = new JObject { [".sv"] = "timestamp" }
            };
            await _db.PatchAsync(FirebasePaths.BaseRoom(session.OwnerRoomKey), token, updates).ConfigureAwait(false);
        }

        public async Task<JObject> CreateSubUserAsync(FirebaseSession owner, string name, string email, string password, string roleLabel, IDictionary<string, bool> permissions)
        {
            EnsureOwnerForDestructiveAction(owner);
            if (String.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("اسم المستخدم مطلوب.");
            email = (email ?? String.Empty).Trim().ToLowerInvariant();
            if (email.Length == 0 || !email.Contains("@")) throw new InvalidOperationException("أدخل بريداً إلكترونياً صحيحاً للمستخدم.");
            if (String.IsNullOrWhiteSpace(password) || password.Length < 6) throw new InvalidOperationException("كلمة المرور يجب ألا تقل عن 6 أحرف.");
            var normalized = GranularPermissionCatalog.Normalize(permissions);
            var created = await _auth.SignUpAsync(email, password, name.Trim()).ConfigureAwait(false);
            var uid = created.Uid;
            if (String.IsNullOrWhiteSpace(uid)) throw new InvalidOperationException("لم يُرجع Firebase معرف المستخدم الجديد.");
            var room = FirebasePaths.NormalizeRoomKey(owner.OwnerRoomKey);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var permissionJson = new JObject(); foreach (var pair in normalized) permissionJson[pair.Key] = pair.Value;
            var user = new JObject
            {
                ["id"] = uid, ["firebaseUid"] = uid, ["name"] = name.Trim(), ["email"] = email,
                ["roleLabel"] = String.IsNullOrWhiteSpace(roleLabel) ? "مستخدم فرعي" : roleLabel.Trim(),
                ["isOwner"] = false, ["isSubUser"] = true, ["active"] = true, ["isSuspended"] = false,
                ["isDeleted"] = false, ["forceLogout"] = false, ["canAccess"] = true,
                ["ownerUid"] = owner.Uid, ["ownerRoomKey"] = room, ["permissions"] = permissionJson, ["updatedAt"] = now
            };
            var directory = new JObject
            {
                ["firebaseUid"] = uid, ["ownerUid"] = owner.Uid, ["ownerRoomKey"] = room,
                ["email"] = email, ["name"] = name.Trim(), ["isOwner"] = false, ["isSubUser"] = true,
                ["permissions"] = permissionJson.DeepClone(), ["updatedAt"] = now
            };
            try
            {
                var ownerToken = await GetFreshTokenAsync(owner).ConfigureAwait(false);
                // Tombstone cleanup is best-effort, matching the Android runCatching path.
                try { await _db.DeleteAsync(FirebasePaths.RoomNode(room, "deleted_items/users/" + FirebasePaths.Sanitize(uid)), ownerToken).ConfigureAwait(false); } catch { }
                await _db.PutAsync(FirebasePaths.RoomItem(room, "users", uid), ownerToken, user).ConfigureAwait(false);
                await _db.PutAsync(FirebasePaths.UserDirectory(email), ownerToken, directory).ConfigureAwait(false);
                return user;
            }
            catch
            {
                try { var ownerToken = await GetFreshTokenAsync(owner).ConfigureAwait(false); await _db.DeleteAsync(FirebasePaths.RoomItem(room, "users", uid), ownerToken).ConfigureAwait(false); } catch { }
                try { var ownerToken = await GetFreshTokenAsync(owner).ConfigureAwait(false); await _db.DeleteAsync(FirebasePaths.UserDirectory(email), ownerToken).ConfigureAwait(false); } catch { }
                try { await _auth.DeleteCurrentUserAsync(created.IdToken).ConfigureAwait(false); } catch { }
                throw;
            }
        }

        public async Task UpdateSubUserAsync(FirebaseSession owner, JObject user)
        {
            EnsureOwnerForDestructiveAction(owner);
            if (user == null || String.IsNullOrWhiteSpace((string)user["id"])) throw new InvalidOperationException("سجل المستخدم غير صالح.");
            var uid = (string)user["firebaseUid"] ?? (string)user["id"];
            var normalized = GranularPermissionCatalog.Normalize(ReadPermissions(user["permissions"] as JObject));
            var permissionJson = new JObject(); foreach (var pair in normalized) permissionJson[pair.Key] = pair.Value;
            var active = user["active"] == null || user["active"].Value<bool>();
            var suspended = user["isSuspended"] != null && user["isSuspended"].Value<bool>();
            var forceLogout = user["forceLogout"] != null && user["forceLogout"].Value<bool>();
            var canAccess = active && !suspended && !forceLogout && !(user["isDeleted"] != null && user["isDeleted"].Value<bool>());
            var patch = new JObject
            {
                ["roleLabel"] = (string)user["roleLabel"] ?? "مستخدم فرعي", ["permissions"] = permissionJson,
                ["active"] = active, ["isSuspended"] = suspended, ["forceLogout"] = forceLogout,
                ["canAccess"] = canAccess, ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            var token = await GetFreshTokenAsync(owner).ConfigureAwait(false);
            var room = FirebasePaths.NormalizeRoomKey(owner.OwnerRoomKey);
            await _db.PatchAsync(FirebasePaths.RoomItem(room, "users", uid), token, patch).ConfigureAwait(false);
            var email = (string)user["email"];
            if (!String.IsNullOrWhiteSpace(email))
            {
                var directoryPatch = new JObject { ["permissions"] = permissionJson, ["updatedAt"] = patch["updatedAt"].DeepClone() };
                await _db.PatchAsync(FirebasePaths.UserDirectory(email), token, directoryPatch).ConfigureAwait(false);
            }
        }

        public async Task SetSubUserSuspendedAsync(FirebaseSession owner, JObject user, bool suspended)
        {
            if (user == null) throw new ArgumentNullException("user");
            var updated = (JObject)user.DeepClone();
            updated["active"] = !suspended; updated["isSuspended"] = suspended;
            updated["forceLogout"] = suspended; updated["isDeleted"] = false;
            await UpdateSubUserAsync(owner, updated).ConfigureAwait(false);
        }

        public async Task UpdateAccountProfileAsync(FirebaseSession session, string displayName, string currentPassword, string newPassword)
        {
            if (session == null || session.IsLocal) throw new InvalidOperationException("تعديل ملف الدخول متاح للحسابات السحابية فقط.");
            var cleanName = (displayName ?? String.Empty).Trim();
            if (cleanName.Length == 0) throw new InvalidOperationException("اسم العرض مطلوب.");
            if (String.IsNullOrWhiteSpace(currentPassword) || currentPassword.Length < 6) throw new InvalidOperationException("أدخل كلمة المرور الحالية للتحقق من الهوية.");
            if (!String.IsNullOrWhiteSpace(newPassword) && newPassword.Length < 6) throw new InvalidOperationException("كلمة المرور الجديدة يجب ألا تقل عن 6 أحرف.");

            // Re-authenticate before changing sensitive account data; never update password with a stale token.
            var verified = await _auth.SignInAsync(session.Email, currentPassword).ConfigureAwait(false);
            if (!String.Equals(verified.Uid, session.Uid, StringComparison.Ordinal)) throw new InvalidOperationException("الحساب الذي تم التحقق منه لا يطابق الجلسة الحالية.");
            var updated = await _auth.UpdateAccountAsync(verified.IdToken, cleanName, newPassword).ConfigureAwait(false);
            session.Name = String.IsNullOrWhiteSpace(updated.Name) ? cleanName : updated.Name;
            session.IdToken = updated.IdToken;
            if (!String.IsNullOrWhiteSpace(updated.RefreshToken)) session.RefreshToken = updated.RefreshToken;
            if (updated.ExpiresAtUtc > DateTime.MinValue) session.ExpiresAtUtc = updated.ExpiresAtUtc;
            PersistSession(session);

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (session.IsSubUser)
            {
                await _db.PatchAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "users", session.Uid), session.IdToken,
                    new JObject { ["name"] = session.Name, ["updatedAt"] = now }).ConfigureAwait(false);
            }
            else
            {
                await _db.PatchAsync(FirebasePaths.UserDirectory(session.Email), session.IdToken,
                    new JObject { ["name"] = session.Name, ["updatedAt"] = now }).ConfigureAwait(false);
                await _db.PatchAsync(FirebasePaths.RoomNode(session.OwnerRoomKey, "store"), session.IdToken,
                    new JObject { ["ownerName"] = session.Name, ["storeUpdatedAt"] = now }).ConfigureAwait(false);
            }
            await RegisterDeviceAsync(session).ConfigureAwait(false);
            PersistSession(session);
        }

        public IList<JObject> GetSavedAccounts()
        {
            return _local.LoadProtectedAccountSessions()
                .Where(x => !String.IsNullOrWhiteSpace((string)x["uid"]))
                .Select(x => new JObject
                {
                    ["uid"] = (string)x["uid"],
                    ["email"] = (string)x["email"],
                    ["name"] = (string)x["name"],
                    ["roleLabel"] = (string)x["roleLabel"],
                    ["ownerRoomKey"] = (string)x["ownerRoomKey"],
                    ["isSubUser"] = x["isSubUser"] != null && x["isSubUser"].Value<bool>()
                }).ToList();
        }

        public async Task<FirebaseSession> RestoreSavedAccountAsync(string uid)
        {
            var raw = _local.LoadProtectedAccountSession(uid);
            if (raw == null) throw new InvalidOperationException("الحساب غير موجود في قائمة الحسابات المحفوظة.");
            var session = DeserializeSession(raw);
            if (session == null || String.IsNullOrWhiteSpace(session.RefreshToken))
                throw new InvalidOperationException("بيانات الجلسة المحفوظة غير صالحة؛ يرجى تسجيل الدخول مجدداً.");
            await _auth.RefreshAsync(session).ConfigureAwait(false);
            return await ResolveDirectorySessionAsync(session).ConfigureAwait(false);
        }

        private void PersistSession(FirebaseSession session)
        {
            PersistSession(session, _mirrorFallbackSession);
        }

        private void PersistSession(FirebaseSession session, bool mirrorFallback)
        {
            var serialized = SerializeSession(session);
            _local.SaveProtectedSession(serialized);
            if (mirrorFallback && _fallbackSessionStore != null && !Object.ReferenceEquals(_fallbackSessionStore, _local))
                _fallbackSessionStore.SaveProtectedSession(serialized);
            _local.SaveProtectedAccountSession(serialized);
        }

        public void ActivateSession(FirebaseSession session)
        {
            if (session == null) throw new ArgumentNullException("session");
            PersistSession(session);
        }

        public void ActivateSessionAsCurrentAccount(FirebaseSession session)
        {
            if (session == null) throw new ArgumentNullException("session");
            _mirrorFallbackSession = true;
            PersistSession(session, true);
        }

        public async Task ReauthorizeCurrentDeviceAsync(FirebaseSession session)
        {
            if (session == null || session.IsLocal) return;
            await GetFreshTokenAsync(session).ConfigureAwait(false);
            await EnsureDeviceAuthorizationAsync(session).ConfigureAwait(false);
            await RegisterDeviceAsync(session).ConfigureAwait(false);
            PersistSession(session);
        }

        public async Task SendPasswordResetAsync(string email) { await _auth.SendPasswordResetAsync(email).ConfigureAwait(false); }
        public async Task SignOutAsync(FirebaseSession session)
        {
            if (session != null && session.IsLocal) return;
            if (session != null && !String.IsNullOrWhiteSpace(session.OwnerRoomKey))
            {
                try { await _db.DeleteAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "devices", GetDeviceId(_local)), await GetFreshTokenAsync(session).ConfigureAwait(false)).ConfigureAwait(false); } catch { }
            }
            _local.SaveProtectedSession(null);
            if (_mirrorFallbackSession && _fallbackSessionStore != null && !Object.ReferenceEquals(_fallbackSessionStore, _local))
                _fallbackSessionStore.SaveProtectedSession(null);
        }
        private static JObject SerializeSession(FirebaseSession s)
        {
            var perms = new JObject(); foreach (var p in s.Permissions ?? new Dictionary<string, bool>()) perms[p.Key] = p.Value;
            return new JObject { ["uid"] = s.Uid, ["email"] = s.Email, ["name"] = s.Name, ["idToken"] = s.IdToken, ["refreshToken"] = s.RefreshToken, ["expiresAtUtc"] = s.ExpiresAtUtc, ["ownerUid"] = s.OwnerUid, ["ownerRoomKey"] = s.OwnerRoomKey, ["isOwner"] = s.IsOwner, ["isSubUser"] = s.IsSubUser, ["roleLabel"] = s.RoleLabel, ["permissions"] = perms };
        }
        private static FirebaseSession DeserializeSession(JObject o)
        {
            return new FirebaseSession { Uid = o["uid"]?.ToString(), Email = o["email"]?.ToString(), Name = o["name"]?.ToString(), IdToken = o["idToken"]?.ToString(), RefreshToken = o["refreshToken"]?.ToString(), ExpiresAtUtc = o["expiresAtUtc"]?.Value<DateTime>() ?? DateTime.MinValue, OwnerUid = o["ownerUid"]?.ToString(), OwnerRoomKey = o["ownerRoomKey"]?.ToString(), IsOwner = o["isOwner"]?.Value<bool>() ?? false, IsSubUser = o["isSubUser"]?.Value<bool>() ?? false, RoleLabel = o["roleLabel"]?.ToString(), Permissions = ReadPermissions(o["permissions"] as JObject) };
        }
        private static Dictionary<string, bool> ReadPermissions(JObject o)
        {
            var result = new Dictionary<string, bool>(StringComparer.Ordinal); if (o != null) foreach (var p in o.Properties()) result[p.Name] = p.Value.Value<bool>(); return result;
        }
        private static Dictionary<string, bool> FullOwnerPermissions()
        {
            return new Dictionary<string, bool>(StringComparer.Ordinal) { {"view_accounts",true},{"manage_accounts",true},{"view_statements",true},{"add_payments",true},{"manage_cashboxes",true},{"manage_expenses",true},{"view_products",true},{"manage_products",true},{"view_sales",true},{"create_sales",true},{"edit_delete_sales",true},{"view_purchases",true},{"create_purchases",true},{"edit_delete_purchases",true},{"manage_returns",true},{"manage_wholesale_sales",true},{"view_transactions",true},{"view_reports",true},{"view_statistics",true},{"manage_daily_closing",true},{"view_daily_closing",true},{"view_daily_journal",true},{"manage_daily_journal",true},{"manage_service_orders",true},{"stock_adjustment",true},{"view_annual_closing",true},{"perform_annual_closing",true},{"view_annual_archive",true},{"manage_users",true},{"manage_cloud_devices",true},{"cloud_room_wipe",true},{"delete_owner_account",true} };
        }
    }
}
