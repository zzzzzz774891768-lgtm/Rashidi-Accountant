using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using System.Threading;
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
        private volatile bool _mirrorFallbackSession;
        private readonly SemaphoreSlim _tokenRefreshLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _sessionPersistenceLock = new SemaphoreSlim(1, 1);
        private long _sessionGeneration;
        private string _activeSessionUid;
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
                await PersistSessionAsync(session).ConfigureAwait(false);
                await RegisterDeviceAsync(session, true).ConfigureAwait(false);
                return session;
            }
            catch
            {
                // Roll back every partially-created owner artifact. The invitation is released only
                // when its current used_by_uid still matches this just-created Auth UID.
                if (codeClaimed)
                {
                    try { await _db.DeleteAsync(FirebasePaths.UserDirectory(email), session.IdToken).ConfigureAwait(false); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                    try { await _db.DeleteAsync(FirebasePaths.BaseRoom(session.OwnerRoomKey), session.IdToken).ConfigureAwait(false); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                    try { await ReleaseInvitationClaimAsync(invitationCode, session.Uid, session.IdToken).ConfigureAwait(false); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                }
                try { await _auth.DeleteCurrentUserAsync(session.IdToken).ConfigureAwait(false); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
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

        private async Task<FirebaseSession> ResolveDirectorySessionAsync(FirebaseSession session, bool persistSession = true)
        {
            var email = (session.Email ?? "").Trim().ToLowerInvariant();
            if (email.Length == 0 || String.IsNullOrWhiteSpace(session.Uid)) throw new InvalidOperationException("تعذر تحديد هوية Firebase.");
            var dir = await _db.GetAsync(FirebasePaths.UserDirectory(email), session.IdToken).ConfigureAwait(false) as JObject;
            if (dir == null)
                throw new UnauthorizedAccessException("سجل الحساب غير موجود في دليل المستخدمين؛ تعذر التحقق من الصلاحية.");
            if (!IsTrue(dir["isOwner"]) && !IsTrue(dir["isSubUser"]))
                throw new UnauthorizedAccessException("دور الحساب غير محدد في دليل المستخدمين.");
            if (IsTrue(dir["isSubUser"]))
            {
                var ownerUid = dir["ownerUid"]?.ToString();
                if (String.IsNullOrWhiteSpace(ownerUid) || String.Equals(ownerUid.Trim(), session.Uid, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("بيانات المالك في دليل المستخدمين غير صالحة للحساب الفرعي.");
                ownerUid = ownerUid.Trim();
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
                session.LastOnlineValidatedUtc = DateTime.UtcNow;
                session.IsOfflineSession = false;
                if (persistSession) await PersistSessionAsync(session).ConfigureAwait(false);
                return session;
            }

            session.Name = dir?["name"]?.ToString() ?? session.Name ?? email.Split('@')[0];
            session.OwnerUid = session.Uid;
            var ownerRoom = dir?["ownerRoomKey"]?.ToString();
            if (String.IsNullOrWhiteSpace(ownerRoom)) ownerRoom = dir?["cloudRoomId"]?.ToString();
            session.OwnerRoomKey = FirebasePaths.NormalizeRoomKey(String.IsNullOrWhiteSpace(ownerRoom) ? FirebasePaths.OwnerRoomKey(session.Uid) : ownerRoom);
            session.IsOwner = true; session.IsSubUser = false; session.RoleLabel = "مالك"; session.Permissions = FullOwnerPermissions();
            await ClearPriorOwnerDeviceKickAsync(session).ConfigureAwait(false);
            await EnsureDeviceAuthorizationAsync(session).ConfigureAwait(false);
            await _db.PatchAsync(FirebasePaths.RoomNode(session.OwnerRoomKey, "store"), session.IdToken, new JObject { ["ownerUid"] = session.Uid, ["cloudRoomId"] = session.OwnerRoomKey }).ConfigureAwait(false);
            await _db.PatchAsync(FirebasePaths.UserDirectory(email), session.IdToken, new JObject { ["firebaseUid"] = session.Uid, ["ownerUid"] = session.Uid, ["ownerRoomKey"] = session.OwnerRoomKey, ["email"] = email, ["name"] = session.Name, ["isOwner"] = true, ["isSubUser"] = false, ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }).ConfigureAwait(false);
            await RegisterDeviceAsync(session, true).ConfigureAwait(false);
            session.LastOnlineValidatedUtc = DateTime.UtcNow;
            session.IsOfflineSession = false;
            if (persistSession) await PersistSessionAsync(session).ConfigureAwait(false);
            return session;
        }

        /// <summary>
        /// Revalidates the live desktop session against the same room, device and sub-user
        /// revocation records used by Android. Called by the foreground security watcher and
        /// before cloud synchronization. Network failures are propagated and are never treated
        /// as proof that a session was revoked.
        /// </summary>
        public async Task ValidateCurrentSessionSecurityAsync(FirebaseSession session)
        {
            if (session == null || session.IsLocal) return;
            await GetFreshTokenAsync(session).ConfigureAwait(false);
            await EnsureDeviceAuthorizationAsync(session, true).ConfigureAwait(false);
            var validatedAt = DateTime.UtcNow;
            if (session.IsOfflineSession || session.LastOnlineValidatedUtc == DateTime.MinValue ||
                (validatedAt - session.LastOnlineValidatedUtc).TotalMinutes >= 5d)
            {
                session.LastOnlineValidatedUtc = validatedAt;
                session.IsOfflineSession = false;
                await PersistSessionAsync(session).ConfigureAwait(false);
            }
        }

        private async Task EnsureDeviceAuthorizationAsync(FirebaseSession session, bool requireRegisteredDevice = false)
        {
            var deviceId = GetDeviceId(_local);

            // Android watches both room tombstone nodes. Either one being deleted invalidates
            // the session even if a stale desktop device node is still present in the cache.
            var roomTombstone = await _db.GetAsync(FirebasePaths.RoomTombstone(session.OwnerRoomKey), session.IdToken).ConfigureAwait(false) as JObject;
            if (IsTrue(roomTombstone?["deleted"]))
                throw new UnauthorizedAccessException("تم مسح أو إغلاق الغرفة السحابية من قِبل المالك.");
            var deletedGuard = await _db.GetAsync(FirebasePaths.DeletedRoomGuard(session.OwnerRoomKey), session.IdToken).ConfigureAwait(false) as JObject;
            if (IsTrue(deletedGuard?["deleted"]))
                throw new UnauthorizedAccessException("تم مسح أو إغلاق الغرفة السحابية من قِبل المالك.");

            JToken kick = null;
            try
            {
                kick = await _db.GetAsync(FirebasePaths.RoomKickedDeviceItem(session.OwnerRoomKey, deviceId), session.IdToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Some Firebase rules intentionally hide the shared kick list from sub-users.
                // This is indeterminate, not a revocation: their own users/{uid} record below
                // remains mandatory and is the authoritative access decision for that session.
                if (!(session.IsSubUser && IsPermissionDenied(ex))) throw;
            }
            if (IsKickSnapshotTargetingSession(kick, session))
                throw new UnauthorizedAccessException("تم إلغاء تفويض هذا الجهاز من قِبل مدير النظام.");

            try
            {
                var device = await _db.GetAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "devices", deviceId), session.IdToken).ConfigureAwait(false) as JObject;
                if (requireRegisteredDevice && session.IsSubUser && device == null)
                    throw new UnauthorizedAccessException("الجهاز غير مسجل أو تم إلغاء تفويضه من الغرفة.");
                var deviceUid = device?["firebaseUid"]?.ToString();
                var belongsToSession = String.IsNullOrWhiteSpace(deviceUid) || String.Equals(deviceUid, session.Uid, StringComparison.Ordinal);
                if (belongsToSession && IsTrue(device?["forceLogout"]))
                    throw new UnauthorizedAccessException("تم تسجيل خروج هذا الجهاز عن بُعد من قبل المالك.");
            }
            catch (UnauthorizedAccessException) { throw; }
            catch (Exception ex)
            {
                // Android permits a shared sub-user device when device-node reads are denied,
                // but still verifies the user's own authorization node below.
                var message = ex.GetBaseException().Message ?? "";
                var permissionDenied = message.IndexOf("PERMISSION_DENIED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       message.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!(session.IsSubUser && permissionDenied)) throw;
            }

            if (session.IsSubUser)
            {
                JObject user = null;
                try
                {
                    user = await _db.GetAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "users", session.Uid), session.IdToken).ConfigureAwait(false) as JObject;
                }
                catch (Exception ex)
                {
                    // A true Firebase permission denial means access cannot be verified and is
                    // treated as revoked. DNS/timeouts/connection resets remain transient and
                    // must not sign the user out merely because Yemen's network briefly dropped.
                    if (IsPermissionDenied(ex))
                        throw new UnauthorizedAccessException("تعذر التحقق من صلاحية الحساب الفرعي بسبب رفض Firebase الوصول؛ أعد تسجيل الدخول أو راجع صلاحيات الحساب.", ex);
                    throw;
                }
                if (user == null || IsTrue(user["isDeleted"]) || IsTrue(user["isSuspended"]) ||
                    IsFalse(user["active"]) || IsTrue(user["forceLogout"]) ||
                    (user["canAccess"] != null && user["canAccess"].Type != JTokenType.Null && !IsTrue(user["canAccess"])))
                    throw new UnauthorizedAccessException("تم حذف الحساب الفرعي أو إيقافه أو إلغاء صلاحية الوصول إليه من قِبل المالك.");
                ApplyLiveSubUserState(session, user);
            }
        }

        public event Action<FirebaseSession> PermissionsChanged;

        public bool ApplyLiveSubUserState(FirebaseSession session, JObject user)
        {
            if (session == null || !session.IsSubUser || user == null) return false;
            var changed = false;
            var permsObj = user["permissions"] as JObject;
            var fresh = ReadPermissions(permsObj);
            var current = session.Permissions ?? new Dictionary<string, bool>(StringComparer.Ordinal);
            if (fresh.Count != current.Count || fresh.Any(kv => { bool v; return !current.TryGetValue(kv.Key, out v) || v != kv.Value; }))
            {
                session.Permissions = fresh;
                changed = true;
            }
            var role = user["roleLabel"] == null ? null : user["roleLabel"].ToString();
            if (!String.IsNullOrWhiteSpace(role) && !String.Equals(role, session.RoleLabel, StringComparison.Ordinal))
            { session.RoleLabel = role; changed = true; }
            var name = user["name"] == null ? null : user["name"].ToString();
            if (!String.IsNullOrWhiteSpace(name) && !String.Equals(name, session.Name, StringComparison.Ordinal))
            { session.Name = name; changed = true; }
            if (changed)
            {
                QueuePersistSession(session);
                var handler = PermissionsChanged;
                if (handler != null) handler(session);
            }
            return changed;
        }

        private static bool IsPermissionDenied(Exception error)
        {
            var message = error == null || error.GetBaseException() == null ? String.Empty : error.GetBaseException().Message;
            return message.IndexOf("PERMISSION_DENIED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                message.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0;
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
                return !IsTrue(canAccess);
            }
            // Legacy sub-users without canAccess stay valid only if no other suspension/revocation flag is set.
            return IsTrue(sub?["isDeleted"]) || IsTrue(sub?["isSuspended"]) || IsFalse(sub?["active"]) || IsTrue(sub?["forceLogout"]);
        }

        private static bool IsTrue(JToken value)
        {
            if (value == null || value.Type == JTokenType.Null) return false;
            if (value.Type == JTokenType.Boolean) return value.Value<bool>();
            if (value.Type == JTokenType.Integer) return value.Value<long>() != 0L;
            bool parsed;
            if (Boolean.TryParse(value.ToString(), out parsed)) return parsed;
            long num;
            return Int64.TryParse(value.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out num) && num != 0L;
        }

        private static bool IsFalse(JToken value)
        {
            if (value == null || value.Type == JTokenType.Null) return false;
            if (value.Type == JTokenType.Boolean) return !value.Value<bool>();
            if (value.Type == JTokenType.Integer) return value.Value<long>() == 0L;
            bool parsed;
            if (Boolean.TryParse(value.ToString(), out parsed)) return !parsed;
            long num;
            return Int64.TryParse(value.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out num) && num == 0L;
        }

        private async Task ClearPriorOwnerDeviceKickAsync(FirebaseSession session)
        {
            if (session == null || !session.IsOwner || session.IsSubUser || session.IsLocal) return;
            var id = GetDeviceId(_local);
            var updates = new JObject
            {
                ["kicked_devices/" + id] = JValue.CreateNull(),
                ["deleted_items/devices/" + id] = JValue.CreateNull(),
                ["devices/" + id + "/forceLogout"] = false
            };
            await _db.PatchAsync(FirebasePaths.BaseRoom(session.OwnerRoomKey), session.IdToken, updates).ConfigureAwait(false);
        }

        private async Task RegisterDeviceAsync(FirebaseSession session, bool clearPriorKick = false)
        {
            var id = GetDeviceId(_local);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var dev = new JObject { ["id"] = id, ["deviceId"] = id, ["firebaseUid"] = session.Uid, ["userEmail"] = session.Email, ["userName"] = session.Name, ["deviceName"] = Environment.MachineName, ["platform"] = "Windows Desktop x86", ["isOwner"] = session.IsOwner, ["isSubUser"] = session.IsSubUser, ["online"] = true, ["lastSeen"] = now, ["forceLogout"] = false };
            var updates = new JObject
            {
                ["devices/" + id] = dev,
                ["user_devices/" + FirebasePaths.Sanitize(session.Uid) + "/" + id] = true
            };
            if (clearPriorKick && session.IsOwner && !session.IsSubUser)
            {
                updates["kicked_devices/" + id] = JValue.CreateNull();
                updates["deleted_items/devices/" + id] = JValue.CreateNull();
            }
            await _db.PatchAsync(FirebasePaths.BaseRoom(session.OwnerRoomKey), session.IdToken, updates).ConfigureAwait(false);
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
                catch (Exception registryError) { System.Diagnostics.Trace.TraceInformation("MachineGuid registry view unavailable; trying the other view: " + registryError.Message); }
            }
            return null;
        }
        private static readonly TimeSpan OfflineSessionMaximumAge = TimeSpan.FromDays(7);

        private static bool IsTransientNetworkFailure(Exception exception)
        {
            // Walk every inner exception because HttpClient, WPF startup and SQLite wrappers may
            // surface the transport exception several levels below the outer operation error.
            for (var current = exception; current != null; current = current.InnerException)
            {
                if (current is FirebaseNetworkException ||
                    current is System.Net.Http.HttpRequestException ||
                    current is TaskCanceledException ||
                    current is TimeoutException ||
                    current is System.Net.Sockets.SocketException ||
                    current is System.Net.WebException)
                    return true;
                var agg = current as AggregateException;
                if (agg != null)
                {
                    foreach (var inner in agg.InnerExceptions)
                    {
                        if (IsTransientNetworkFailure(inner)) return true;
                    }
                }
            }
            return false;
        }

        private static DateTime GetLastOnlineValidation(FirebaseSession session)
        {
            if (session.LastOnlineValidatedUtc != DateTime.MinValue)
                return DateTime.SpecifyKind(session.LastOnlineValidatedUtc, DateTimeKind.Utc);

            // Compatibility for sessions written by versions that pre-date this field.
            // Firebase ID tokens are about one hour long; this client stores expiry with a
            // one-minute safety margin, so expiry minus 59 minutes approximates last login.
            if (session.ExpiresAtUtc != DateTime.MinValue)
                return DateTime.SpecifyKind(session.ExpiresAtUtc, DateTimeKind.Utc).AddMinutes(-59d);
            return DateTime.MinValue;
        }

        private static string GetOfflineSessionRejectReason(FirebaseSession session, DateTime nowUtc)
        {
            if (session == null) return "session_null";
            if (String.IsNullOrWhiteSpace(session.Uid)) return "missing_uid";
            if (String.IsNullOrWhiteSpace(session.RefreshToken)) return "missing_refresh_token";
            if (String.IsNullOrWhiteSpace(session.OwnerRoomKey)) return "missing_owner_room_key";
            if (String.IsNullOrWhiteSpace(session.OwnerUid)) return "missing_owner_uid";
            if (!session.IsOwner && !session.IsSubUser) return "missing_role";
            if (String.IsNullOrWhiteSpace(session.IdToken)) return "missing_id_token";

            var lastValidated = GetLastOnlineValidation(session);
            if (lastValidated == DateTime.MinValue) return "missing_last_validated";
            // If the PC clock jumped backwards (e.g. dead CMOS battery resetting to 2007),
            // allow the previously verified offline session and revalidate when internet returns.
            if (lastValidated <= nowUtc && nowUtc - lastValidated > OfflineSessionMaximumAge)
                return "lease_expired_" + lastValidated.ToString("o") + "_now_" + nowUtc.ToString("o");
            return null;
        }

        private static bool CanUseOfflineSession(FirebaseSession session, DateTime nowUtc)
        {
            if (session == null || String.IsNullOrWhiteSpace(session.Uid) ||
                String.IsNullOrWhiteSpace(session.RefreshToken) || String.IsNullOrWhiteSpace(session.OwnerRoomKey) ||
                String.IsNullOrWhiteSpace(session.OwnerUid) || (!session.IsOwner && !session.IsSubUser) ||
                String.IsNullOrWhiteSpace(session.IdToken)) return false;

            var lastValidated = GetLastOnlineValidation(session);
            if (lastValidated == DateTime.MinValue) return false;
            if (lastValidated > nowUtc)
            {
                System.Diagnostics.Trace.TraceWarning("Device clock is earlier than last online validation (likely CMOS reset); allowing saved offline session until reconnect.");
                return true;
            }
            return nowUtc - lastValidated <= OfflineSessionMaximumAge;
        }

        /// <summary>
        /// Instant local-first startup like the Android app: returns a valid previously verified
        /// session immediately without blocking on Firebase HTTP calls. Online validation and sync
        /// run silently in the background once MainWindow opens.
        /// </summary>
        public FirebaseSession TryLoadFastOfflineSession()
        {
            var raw = _local.LoadProtectedSession();
            if (raw == null) return null;
            var session = DeserializeSession(raw);
            if (session == null || String.IsNullOrWhiteSpace(session.RefreshToken)) return null;
            if (!CanUseOfflineSession(session, DateTime.UtcNow)) return null;
            session.LastOnlineValidatedUtc = GetLastOnlineValidation(session);
            session.IsOfflineSession = true;
            return session;
        }

        public async Task<FirebaseSession> RestoreSessionAsync()
        {
            var raw = _local.LoadProtectedSession();
            if (raw == null) return null;
            var session = DeserializeSession(raw);
            if (session == null || String.IsNullOrWhiteSpace(session.RefreshToken)) return null;

            try
            {
                // A still-valid ID token may skip the refresh HTTP call. Directory and device
                // authorization must still be checked online before trusting the session.
                await _auth.RefreshAsync(session).ConfigureAwait(false);
                var resolved = await ResolveDirectorySessionAsync(session).ConfigureAwait(false);
                resolved.LastOnlineValidatedUtc = DateTime.UtcNow;
                resolved.IsOfflineSession = false;
                await PersistSessionAsync(resolved).ConfigureAwait(false);
                return resolved;
            }
            catch (Exception ex)
            {
                // Only a transport outage may use the local trust lease. Invalid refresh tokens,
                // disabled accounts, permission denial and remote revocation remain hard failures.
                if (!IsTransientNetworkFailure(ex) || !CanUseOfflineSession(session, DateTime.UtcNow))
                {
                    if (IsTransientNetworkFailure(ex))
                    {
                        var reason = GetOfflineSessionRejectReason(session, DateTime.UtcNow) ?? "unknown";
                        System.Diagnostics.Trace.TraceWarning("Offline session rejected: " + reason);
                        throw new InvalidOperationException(ex.Message + " [offline_reject=" + reason + "]");
                    }
                    throw;
                }

                session.LastOnlineValidatedUtc = GetLastOnlineValidation(session);
                session.IsOfflineSession = true;
                System.Diagnostics.Trace.TraceWarning("Restored previously verified account in offline mode; remote revocation will be checked after reconnect.");
                return session;
            }
        }
        public async Task<string> GetFreshTokenAsync(FirebaseSession session)
        {
            if (session == null) throw new ArgumentNullException("session");
            FirebaseSession refreshCopy = null;
            long generation = 0;
            string expectedUid = null;
            string expectedRefreshToken = null;
            await _tokenRefreshLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (String.IsNullOrWhiteSpace(session.RefreshToken) || String.IsNullOrWhiteSpace(session.Uid))
                    throw new UnauthorizedAccessException("انتهت الجلسة أو تم تسجيل الخروج؛ سجّل الدخول مجدداً.");
                if (!String.IsNullOrWhiteSpace(session.IdToken) && session.ExpiresAtUtc > DateTime.UtcNow.AddSeconds(10))
                    return session.IdToken;
                generation = _sessionGeneration;
                expectedUid = session.Uid;
                expectedRefreshToken = session.RefreshToken;
                refreshCopy = CloneSessionForRefresh(session);
            }
            finally { _tokenRefreshLock.Release(); }

            // Firebase HTTP round-trip is deliberately outside the session state lock.
            await _auth.RefreshAsync(refreshCopy).ConfigureAwait(false);

            // Serialize persistence operations, then briefly validate/commit in-memory state.
            // SignOut increments the generation under _tokenRefreshLock before clearing disk.
            await _sessionPersistenceLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await _tokenRefreshLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_sessionGeneration != generation ||
                        !String.Equals(session.Uid, expectedUid, StringComparison.Ordinal) ||
                        !String.Equals(session.RefreshToken, expectedRefreshToken, StringComparison.Ordinal) ||
                        String.IsNullOrWhiteSpace(session.RefreshToken))
                        throw new UnauthorizedAccessException("تم تسجيل الخروج أو تبديل الحساب أثناء تجديد الجلسة؛ تم تجاهل الاستجابة المتأخرة.");
                    if (String.IsNullOrWhiteSpace(refreshCopy.IdToken) || String.IsNullOrWhiteSpace(refreshCopy.RefreshToken) || refreshCopy.ExpiresAtUtc <= DateTime.UtcNow)
                        throw new UnauthorizedAccessException("لم يصدر Firebase رمز جلسة صالحاً بعد التجديد.");
                    session.IdToken = refreshCopy.IdToken;
                    session.RefreshToken = refreshCopy.RefreshToken;
                    session.ExpiresAtUtc = refreshCopy.ExpiresAtUtc;
                }
                finally { _tokenRefreshLock.Release(); }

                PersistSession(session, _mirrorFallbackSession);
                return session.IdToken;
            }
            finally { _sessionPersistenceLock.Release(); }
        }

        private static FirebaseSession CloneSessionForRefresh(FirebaseSession session)
        {
            return new FirebaseSession
            {
                Uid = session.Uid, Email = session.Email, Name = session.Name,
                IdToken = session.IdToken, RefreshToken = session.RefreshToken,
                ExpiresAtUtc = session.ExpiresAtUtc, LastOnlineValidatedUtc = session.LastOnlineValidatedUtc,
                IsOfflineSession = session.IsOfflineSession, OwnerUid = session.OwnerUid,
                OwnerRoomKey = session.OwnerRoomKey, IsOwner = session.IsOwner,
                IsSubUser = session.IsSubUser, IsLocal = session.IsLocal,
                RoleLabel = session.RoleLabel, Permissions = session.Permissions
            };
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
            var now = FirebaseRestClient.TrustedServerNowMs(); var epoch = Math.Max(now, Math.Max(a, b) + 1L);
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
            _local.ClearCollections(LocalWipeCollections(), epoch);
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
            if (existing == null || !IsTrueToken(existing["deleted"]))
                await _db.PutAsync(guardPath, reauth.IdToken, new JObject { ["deleted"] = true, ["deletedAt"] = new JObject { [".sv"] = "timestamp" } }).ConfigureAwait(false);
            await _db.DeleteAsync(FirebasePaths.UserDirectory(session.Email), reauth.IdToken).ConfigureAwait(false);
            await _db.DeleteAsync(FirebasePaths.BaseRoom(cleanRoom), reauth.IdToken).ConfigureAwait(false);
            var remaining = await _db.GetAsync(FirebasePaths.BaseRoom(cleanRoom), reauth.IdToken).ConfigureAwait(false);
            if (remaining != null && remaining.Type != JTokenType.Null) throw new InvalidOperationException("ما زالت بيانات الغرفة موجودة؛ لم يتم حذف حساب Auth.");
            // Authentication deletion is deliberately last, after the guard, directory and room are removed.
            await _auth.DeleteCurrentUserAsync(reauth.IdToken).ConfigureAwait(false);
            _local.ClearAllCloudData();
            if (_fallbackSessionStore != null && !Object.ReferenceEquals(_fallbackSessionStore, _local))
                _fallbackSessionStore.SaveProtectedSession(null);
            _local.RemoveProtectedAccountSession(session.Uid);
        }

        private static bool IsTrueToken(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return false;
            if (token.Type == JTokenType.Boolean) return token.Value<bool>();
            bool parsed;
            if (Boolean.TryParse(token.ToString(), out parsed)) return parsed;
            long num;
            if (Int64.TryParse(token.ToString(), out num)) return num != 0L;
            return false;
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

        public static string[] WipeCollections()
        {
            return new[] { "accounts", "products", "warehouses", "invoices", "transactions", "stockMovements", "stockAdjustments", "dailyJournalEntries", "dailyRepaymentSchedules", "dailyClosings", "serviceOrders", "printingCopyRecordsV31", "quotations", "auditLogs", "deleted_items" };
        }

        public static string[] LocalWipeCollections()
        {
            return WipeCollections().Concat(new[] { "notifications_outbox", "notificationsReadState", "meta", "roomWipeMeta" }).ToArray();
        }

        public void RemoveSavedAccount(string uid)
        {
            if (String.IsNullOrWhiteSpace(uid)) return;
            _local.RemoveProtectedAccountSession(uid);
        }
        public async Task KickDeviceAsync(FirebaseSession session, string targetDeviceId)
        {
            if (session == null || session.IsLocal || String.IsNullOrWhiteSpace(session.OwnerRoomKey) || String.IsNullOrWhiteSpace(session.Uid))
                throw new UnauthorizedAccessException("إدارة الأجهزة تتطلب جلسة سحابية صالحة.");
            if (String.IsNullOrWhiteSpace(targetDeviceId)) throw new InvalidOperationException("معرف الجهاز غير صالح.");
            var safeId = FirebasePaths.Sanitize(targetDeviceId);
            var isOwner = session.IsOwner && !session.IsSubUser;
            var isSelfSubUser = session.IsSubUser && String.Equals(safeId, CurrentDeviceId, StringComparison.Ordinal);
            if (!isOwner && !isSelfSubUser)
                throw new UnauthorizedAccessException("يمكن للمالك طرد الأجهزة الأخرى، ويمكن للمستخدم الفرعي إلغاء تسجيل جهازه الحالي فقط.");
            if (isOwner && String.Equals(safeId, CurrentDeviceId, StringComparison.Ordinal))
                throw new InvalidOperationException("لا يمكن طرد الجهاز الذي تستخدمه حالياً.");
            var token = await GetFreshTokenAsync(session).ConfigureAwait(false);
            string targetUid;
            if (isSelfSubUser)
            {
                targetUid = session.Uid;
            }
            else
            {
                var device = await _db.GetAsync(FirebasePaths.RoomItem(session.OwnerRoomKey, "devices", safeId), token).ConfigureAwait(false) as JObject;
                if (device == null) throw new InvalidOperationException("الجهاز غير موجود في قائمة الأجهزة المتصلة.");
                targetUid = device["firebaseUid"] == null ? "" : device["firebaseUid"].ToString();
            }
            var updates = new JObject { ["devices/" + safeId] = JValue.CreateNull() };
            if (!isSelfSubUser)
            {
                updates["kicked_devices/" + safeId] = new JObject
                {
                    ["kickedAt"] = new JObject { [".sv"] = "timestamp" },
                    ["deviceId"] = safeId,
                    ["kickedByUid"] = session.Uid,
                    ["firebaseUid"] = targetUid
                };
            }
            if (!String.IsNullOrWhiteSpace(targetUid))
                updates["user_devices/" + FirebasePaths.Sanitize(targetUid) + "/" + safeId] = JValue.CreateNull();
            if (isOwner)
                updates["deleted_items/devices/" + safeId] = new JObject { [".sv"] = "timestamp" };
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
                try { await _db.DeleteAsync(FirebasePaths.RoomNode(room, "deleted_items/users/" + FirebasePaths.Sanitize(uid)), ownerToken).ConfigureAwait(false); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                await _db.PutAsync(FirebasePaths.RoomItem(room, "users", uid), ownerToken, user).ConfigureAwait(false);
                await _db.PutAsync(FirebasePaths.UserDirectory(email), ownerToken, directory).ConfigureAwait(false);
                return user;
            }
            catch
            {
                try { var ownerToken = await GetFreshTokenAsync(owner).ConfigureAwait(false); await _db.DeleteAsync(FirebasePaths.RoomItem(room, "users", uid), ownerToken).ConfigureAwait(false); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                try { var ownerToken = await GetFreshTokenAsync(owner).ConfigureAwait(false); await _db.DeleteAsync(FirebasePaths.UserDirectory(email), ownerToken).ConfigureAwait(false); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                try { await _auth.DeleteCurrentUserAsync(created.IdToken).ConfigureAwait(false); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                throw;
            }
        }

        public async Task UpdateSubUserAsync(FirebaseSession owner, JObject user, bool clearKickedDevices = false)
        {
            EnsureOwnerForDestructiveAction(owner);
            if (user == null || String.IsNullOrWhiteSpace((string)user["id"])) throw new InvalidOperationException("سجل المستخدم غير صالح.");
            var uid = (string)user["firebaseUid"] ?? (string)user["id"];
            var normalized = GranularPermissionCatalog.Normalize(ReadPermissions(user["permissions"] as JObject));
            var permissionJson = new JObject(); foreach (var pair in normalized) permissionJson[pair.Key] = pair.Value;
            var active = user["active"] == null || ToBoolSafe(user["active"], true);
            var suspended = ToBoolSafe(user["isSuspended"], false);
            var forceLogout = ToBoolSafe(user["forceLogout"], false);
            var canAccess = active && !suspended && !forceLogout && !ToBoolSafe(user["isDeleted"], false);
            var patch = new JObject
            {
                ["roleLabel"] = (string)user["roleLabel"] ?? "مستخدم فرعي", ["permissions"] = permissionJson,
                ["active"] = active, ["isSuspended"] = suspended, ["forceLogout"] = forceLogout,
                ["canAccess"] = canAccess, ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            var token = await GetFreshTokenAsync(owner).ConfigureAwait(false);
            var room = FirebasePaths.NormalizeRoomKey(owner.OwnerRoomKey);
            await _db.PatchAsync(FirebasePaths.RoomItem(room, "users", uid), token, patch).ConfigureAwait(false);
            if (canAccess && clearKickedDevices)
            {
                var devices = await _db.GetAsync(FirebasePaths.RoomNode(room, "devices"), token).ConfigureAwait(false) as JObject;
                var kicked = await _db.GetAsync(FirebasePaths.RoomNode(room, "kicked_devices"), token).ConfigureAwait(false) as JObject;
                var deviceIds = new HashSet<string>(StringComparer.Ordinal);
                if (devices != null)
                    foreach (var property in devices.Properties())
                        if (property.Value is JObject && String.Equals((string)property.Value["firebaseUid"], uid, StringComparison.Ordinal)) deviceIds.Add(property.Name);
                if (kicked != null)
                    foreach (var property in kicked.Properties())
                        if (property.Value is JObject && String.Equals((string)property.Value["firebaseUid"], uid, StringComparison.Ordinal)) deviceIds.Add(property.Name);
                if (deviceIds.Count > 0)
                {
                    var kickUpdates = new JObject();
                    foreach (var deviceId in deviceIds)
                    {
                        var cleanId = FirebasePaths.Sanitize(deviceId);
                        kickUpdates["kicked_devices/" + cleanId] = JValue.CreateNull();
                        kickUpdates["deleted_items/devices/" + cleanId] = JValue.CreateNull();
                        if (devices != null && devices[deviceId] is JObject)
                            kickUpdates["devices/" + cleanId + "/forceLogout"] = false;
                    }
                    await _db.PatchAsync(FirebasePaths.BaseRoom(room), token, kickUpdates).ConfigureAwait(false);
                }
            }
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
            await UpdateSubUserAsync(owner, updated, !suspended).ConfigureAwait(false);
        }

        public async Task UpdateAccountProfileAsync(FirebaseSession session, string displayName, string currentPassword, string newPassword)
        {
            if (session == null || session.IsLocal) throw new InvalidOperationException("تعديل ملف الدخول متاح للحسابات السحابية فقط.");
            var cleanName = (displayName ?? String.Empty).Trim();
            if (cleanName.Length == 0) throw new InvalidOperationException("اسم العرض مطلوب.");
            if (String.IsNullOrWhiteSpace(currentPassword) || currentPassword.Length < 6) throw new InvalidOperationException("أدخل كلمة المرور الحالية للتحقق من الهوية.");
            if (!String.IsNullOrWhiteSpace(newPassword) && newPassword.Length < 6) throw new InvalidOperationException("كلمة المرور الجديدة يجب ألا تقل عن 6 أحرف.");

            // Re-authenticate before changing sensitive account data; never update password with a stale token.
            var generationAtStart = Interlocked.Read(ref _sessionGeneration);
            var expectedUid = session.Uid;
            var verified = await _auth.SignInAsync(session.Email, currentPassword).ConfigureAwait(false);
            if (!String.Equals(verified.Uid, expectedUid, StringComparison.Ordinal)) throw new InvalidOperationException("الحساب الذي تم التحقق منه لا يطابق الجلسة الحالية.");
            var updated = await _auth.UpdateAccountAsync(verified.IdToken, cleanName, newPassword).ConfigureAwait(false);
            await _tokenRefreshLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Interlocked.Read(ref _sessionGeneration) != generationAtStart || !String.Equals(session.Uid, expectedUid, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("تغيرت الجلسة أثناء تحديث الملف الشخصي؛ أعد المحاولة.");
                session.Name = String.IsNullOrWhiteSpace(updated.Name) ? cleanName : updated.Name;
                session.IdToken = updated.IdToken;
                if (!String.IsNullOrWhiteSpace(updated.RefreshToken)) session.RefreshToken = updated.RefreshToken;
                if (updated.ExpiresAtUtc > DateTime.MinValue) session.ExpiresAtUtc = updated.ExpiresAtUtc;
            }
            finally { _tokenRefreshLock.Release(); }
            await PersistSessionAsync(session).ConfigureAwait(false);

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
            await PersistSessionAsync(session).ConfigureAwait(false);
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
                    ["isSubUser"] = IsTrueToken(x["isSubUser"])
                }).ToList();
        }

        public async Task<FirebaseSession> RestoreSavedAccountAsync(string uid)
        {
            var raw = _local.LoadProtectedAccountSession(uid);
            if (raw == null) throw new InvalidOperationException("الحساب غير موجود في قائمة الحسابات المحفوظة.");
            var session = DeserializeSession(raw);
            if (session == null || String.IsNullOrWhiteSpace(session.RefreshToken))
                throw new InvalidOperationException("بيانات الجلسة المحفوظة غير صالحة؛ يرجى تسجيل الدخول مجدداً.");
            try
            {
                await _auth.RefreshAsync(session).ConfigureAwait(false);
                var resolved = await ResolveDirectorySessionAsync(session, false).ConfigureAwait(false);
                resolved.LastOnlineValidatedUtc = DateTime.UtcNow;
                resolved.IsOfflineSession = false;
                await PersistSessionAsync(resolved).ConfigureAwait(false);
                return resolved;
            }
            catch (Exception ex)
            {
                if (!IsTransientNetworkFailure(ex) || !CanUseOfflineSession(session, DateTime.UtcNow))
                {
                    if (IsTransientNetworkFailure(ex))
                    {
                        var reason = GetOfflineSessionRejectReason(session, DateTime.UtcNow) ?? "unknown";
                        System.Diagnostics.Trace.TraceWarning("Offline session rejected: " + reason);
                        throw new InvalidOperationException(ex.Message + " [offline_reject=" + reason + "]");
                    }
                    throw;
                }
                session.LastOnlineValidatedUtc = GetLastOnlineValidation(session);
                session.IsOfflineSession = true;
                System.Diagnostics.Trace.TraceWarning("Restored a previously verified saved account in offline mode; remote revocation will be checked after reconnect.");
                return session;
            }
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

        private async Task PersistSessionAsync(FirebaseSession session, bool mirrorFallback = false)
        {
            if (session == null) return;
            await _sessionPersistenceLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await _tokenRefreshLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (String.IsNullOrWhiteSpace(session.Uid) || String.IsNullOrWhiteSpace(session.IdToken) || String.IsNullOrWhiteSpace(session.RefreshToken)) return;
                    if (_activeSessionUid == null) _activeSessionUid = session.Uid;
                    else if (!String.Equals(_activeSessionUid, session.Uid, StringComparison.Ordinal)) return;
                }
                finally { _tokenRefreshLock.Release(); }
                PersistSession(session, mirrorFallback || _mirrorFallbackSession);
            }
            finally { _sessionPersistenceLock.Release(); }
        }

        private void PersistSessionSynchronously(FirebaseSession session, bool mirrorFallback = false)
        {
            if (session == null) return;
            _sessionPersistenceLock.Wait();
            try
            {
                _tokenRefreshLock.Wait();
                try
                {
                    if (String.IsNullOrWhiteSpace(session.Uid) || String.IsNullOrWhiteSpace(session.IdToken) || String.IsNullOrWhiteSpace(session.RefreshToken))
                        throw new UnauthorizedAccessException("لا يمكن حفظ جلسة انتهت أو سُجل خروجها.");
                    if (!String.IsNullOrWhiteSpace(_activeSessionUid) && !String.Equals(_activeSessionUid, session.Uid, StringComparison.Ordinal))
                        _sessionGeneration++;
                    _activeSessionUid = session.Uid;
                }
                finally { _tokenRefreshLock.Release(); }
                PersistSession(session, mirrorFallback || _mirrorFallbackSession);
            }
            finally { _sessionPersistenceLock.Release(); }
        }

        private void QueuePersistSession(FirebaseSession session)
        {
            Task.Run(async delegate
            {
                try { await PersistSessionAsync(session).ConfigureAwait(false); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Deferred session persistence failed: " + ex.Message); }
            });
        }

        public void ActivateSession(FirebaseSession session)
        {
            if (session == null) throw new ArgumentNullException("session");
            PersistSessionSynchronously(session);
        }

        public void ActivateSessionAsCurrentAccount(FirebaseSession session)
        {
            if (session == null) throw new ArgumentNullException("session");
            _mirrorFallbackSession = true;
            PersistSessionSynchronously(session, true);
        }

        public async Task ReauthorizeCurrentDeviceAsync(FirebaseSession session)
        {
            if (session == null || session.IsLocal) return;
            await GetFreshTokenAsync(session).ConfigureAwait(false);
            await ClearPriorOwnerDeviceKickAsync(session).ConfigureAwait(false);
            await EnsureDeviceAuthorizationAsync(session).ConfigureAwait(false);
            await RegisterDeviceAsync(session, session.IsOwner && !session.IsSubUser).ConfigureAwait(false);
            await PersistSessionAsync(session).ConfigureAwait(false);
        }

        public async Task SendPasswordResetAsync(string email) { await _auth.SendPasswordResetAsync(email).ConfigureAwait(false); }
        public async Task SignOutAsync(FirebaseSession session, bool removeSavedAccount = false)
        {
            if (session != null && session.IsLocal) return;
            var uid = session == null ? String.Empty : session.Uid;
            var room = session == null ? String.Empty : session.OwnerRoomKey;
            var deviceToken = session == null ? String.Empty : session.IdToken;
            var tokenWasCurrent = session != null && !String.IsNullOrWhiteSpace(deviceToken) && session.ExpiresAtUtc > DateTime.UtcNow;

            // Invalidate in-flight token refreshes before any network work. Hold the persistence
            // gate only while changing in-memory state and protected files, never during HTTP.
            await _sessionPersistenceLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await _tokenRefreshLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    _sessionGeneration++;
                    if (session != null)
                    {
                        session.IdToken = String.Empty;
                        session.RefreshToken = String.Empty;
                        session.ExpiresAtUtc = DateTime.MinValue;
                    }
                    if (String.IsNullOrWhiteSpace(uid) || String.Equals(_activeSessionUid, uid, StringComparison.Ordinal))
                        _activeSessionUid = null;
                }
                finally { _tokenRefreshLock.Release(); }

                _local.SaveProtectedSession(null);
                if (_mirrorFallbackSession && _fallbackSessionStore != null && !Object.ReferenceEquals(_fallbackSessionStore, _local))
                    _fallbackSessionStore.SaveProtectedSession(null);
                if (removeSavedAccount && !String.IsNullOrWhiteSpace(uid))
                    _local.RemoveProtectedAccountSession(uid);
            }
            finally { _sessionPersistenceLock.Release(); }

            // Device cleanup is best effort and uses only the still-unexpired token captured
            // before logout. It never triggers a refresh that could revive the ended session.
            if (tokenWasCurrent && !String.IsNullOrWhiteSpace(room))
            {
                try
                {
                    var devId = GetDeviceId(_local);
                    await _db.DeleteAsync(FirebasePaths.RoomItem(room, "devices", devId), deviceToken).ConfigureAwait(false);
                    if (!String.IsNullOrWhiteSpace(uid))
                        await _db.DeleteAsync(FirebasePaths.RoomUserDevicesForUser(room, uid) + "/" + FirebasePaths.Sanitize(devId), deviceToken).ConfigureAwait(false);
                }
                catch (Exception cleanupError)
                {
                    System.Diagnostics.Trace.TraceWarning("Cloud device cleanup after sign-out failed; local session remains cleared: " + cleanupError.Message);
                }
            }
        }
        private static JObject SerializeSession(FirebaseSession s)
        {
            var perms = new JObject(); foreach (var p in s.Permissions ?? new Dictionary<string, bool>()) perms[p.Key] = p.Value;
            return new JObject { ["uid"] = s.Uid, ["email"] = s.Email, ["name"] = s.Name, ["idToken"] = s.IdToken, ["refreshToken"] = s.RefreshToken, ["expiresAtUtc"] = s.ExpiresAtUtc, ["lastOnlineValidatedUtc"] = s.LastOnlineValidatedUtc, ["ownerUid"] = s.OwnerUid, ["ownerRoomKey"] = s.OwnerRoomKey, ["isOwner"] = s.IsOwner, ["isSubUser"] = s.IsSubUser, ["roleLabel"] = s.RoleLabel, ["permissions"] = perms };
        }
        private static bool ToBoolSafe(JToken token, bool fallback = false)
        {
            if (token == null || token.Type == JTokenType.Null) return fallback;
            if (token.Type == JTokenType.Boolean) return token.Value<bool>();
            if (token.Type == JTokenType.Integer) return token.Value<long>() != 0;
            bool parsed;
            if (Boolean.TryParse(token.ToString(), out parsed)) return parsed;
            long num;
            if (Int64.TryParse(token.ToString(), out num)) return num != 0;
            return fallback;
        }
        private static DateTime ToDateTimeSafe(JToken token, DateTime fallback)
        {
            if (token == null || token.Type == JTokenType.Null) return fallback;
            if (token.Type == JTokenType.Date) return token.Value<DateTime>().ToUniversalTime();
            DateTime parsed;
            return DateTime.TryParse(token.ToString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out parsed) ? parsed : fallback;
        }
        private static FirebaseSession DeserializeSession(JObject o)
        {
            return new FirebaseSession { Uid = o["uid"]?.ToString(), Email = o["email"]?.ToString(), Name = o["name"]?.ToString(), IdToken = o["idToken"]?.ToString(), RefreshToken = o["refreshToken"]?.ToString(), ExpiresAtUtc = ToDateTimeSafe(o["expiresAtUtc"], DateTime.MinValue), LastOnlineValidatedUtc = ToDateTimeSafe(o["lastOnlineValidatedUtc"], DateTime.MinValue), IsOfflineSession = false, OwnerUid = o["ownerUid"]?.ToString(), OwnerRoomKey = o["ownerRoomKey"]?.ToString(), IsOwner = ToBoolSafe(o["isOwner"], false), IsSubUser = ToBoolSafe(o["isSubUser"], false), RoleLabel = o["roleLabel"]?.ToString(), Permissions = ReadPermissions(o["permissions"] as JObject) };
        }
        private static Dictionary<string, bool> ReadPermissions(JObject o)
        {
            var result = new Dictionary<string, bool>(StringComparer.Ordinal); if (o != null) foreach (var p in o.Properties()) result[p.Name] = ToBoolSafe(p.Value, false); return result;
        }
        private static Dictionary<string, bool> FullOwnerPermissions()
        {
            return GranularPermissionCatalog.All.ToDictionary(x => x.Key, x => true, StringComparer.Ordinal);
        }
    }
}
