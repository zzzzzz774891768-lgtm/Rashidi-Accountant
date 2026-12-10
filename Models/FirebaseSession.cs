using System;
using System.Collections.Generic;

namespace Rashidi.Accountant.Windows.Models
{
    public sealed class FirebaseSession
    {
        public string Uid { get; set; }
        public string Email { get; set; }
        public string Name { get; set; }
        public string IdToken { get; set; }
        public string RefreshToken { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
        public string OwnerUid { get; set; }
        public string OwnerRoomKey { get; set; }
        public bool IsOwner { get; set; }
        public bool IsSubUser { get; set; }
        public bool IsLocal { get; set; }
        public string RoleLabel { get; set; }
        public Dictionary<string, bool> Permissions { get; set; } = new Dictionary<string, bool>(StringComparer.Ordinal);
        public bool Can(string key) { return IsOwner || (Permissions != null && Permissions.ContainsKey(key) && Permissions[key]); }
    }
}
