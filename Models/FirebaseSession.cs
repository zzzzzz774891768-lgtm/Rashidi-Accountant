using System;
using System.Collections.Generic;

namespace Rashidi.Accountant.Windows.Models
{
    public sealed class FirebaseSession
    {
        private readonly object _stateSync = new object();
        private readonly object _permissionsSync = new object();
        private string _uid;
        private string _email;
        private string _name;
        private string _idToken;
        private string _refreshToken;
        private DateTime _expiresAtUtc;
        private DateTime _lastOnlineValidatedUtc;
        private bool _isOfflineSession;
        private string _ownerUid;
        private string _ownerRoomKey;
        private bool _isOwner;
        private bool _isSubUser;
        private bool _isLocal;
        private string _roleLabel;
        private Dictionary<string, bool> _permissions = new Dictionary<string, bool>(StringComparer.Ordinal);

        public string Uid { get { lock (_stateSync) return _uid; } set { lock (_stateSync) _uid = value; } }
        public string Email { get { lock (_stateSync) return _email; } set { lock (_stateSync) _email = value; } }
        public string Name { get { lock (_stateSync) return _name; } set { lock (_stateSync) _name = value; } }
        public string IdToken { get { lock (_stateSync) return _idToken; } set { lock (_stateSync) _idToken = value; } }
        public string RefreshToken { get { lock (_stateSync) return _refreshToken; } set { lock (_stateSync) _refreshToken = value; } }
        public DateTime ExpiresAtUtc { get { lock (_stateSync) return _expiresAtUtc; } set { lock (_stateSync) _expiresAtUtc = value; } }
        /// <summary>UTC time of the last successful remote account/device authorization check.</summary>
        public DateTime LastOnlineValidatedUtc { get { lock (_stateSync) return _lastOnlineValidatedUtc; } set { lock (_stateSync) _lastOnlineValidatedUtc = value; } }
        /// <summary>True only when startup restored a previously verified session without network access.</summary>
        public bool IsOfflineSession { get { lock (_stateSync) return _isOfflineSession; } set { lock (_stateSync) _isOfflineSession = value; } }
        public string OwnerUid { get { lock (_stateSync) return _ownerUid; } set { lock (_stateSync) _ownerUid = value; } }
        public string OwnerRoomKey { get { lock (_stateSync) return _ownerRoomKey; } set { lock (_stateSync) _ownerRoomKey = value; } }
        public bool IsOwner { get { lock (_stateSync) return _isOwner; } set { lock (_stateSync) _isOwner = value; } }
        public bool IsSubUser { get { lock (_stateSync) return _isSubUser; } set { lock (_stateSync) _isSubUser = value; } }
        public bool IsLocal { get { lock (_stateSync) return _isLocal; } set { lock (_stateSync) _isLocal = value; } }
        public string RoleLabel { get { lock (_stateSync) return _roleLabel; } set { lock (_stateSync) _roleLabel = value; } }

        public Dictionary<string, bool> Permissions
        {
            get { lock (_permissionsSync) return new Dictionary<string, bool>(_permissions, StringComparer.Ordinal); }
            set { lock (_permissionsSync) _permissions = value == null ? new Dictionary<string, bool>(StringComparer.Ordinal) : new Dictionary<string, bool>(value, StringComparer.Ordinal); }
        }

        private bool IsEffectiveOwner()
        {
            lock (_stateSync) return _isOwner && !_isSubUser;
        }

        public bool Can(string key)
        {
            if (String.IsNullOrWhiteSpace(key)) return false;
            if (IsEffectiveOwner()) return true;
            bool granted;
            lock (_permissionsSync)
                if (_permissions.TryGetValue(key, out granted) && granted) return true;
            if (String.Equals(key, "view_accounts", StringComparison.Ordinal))
                return Has("view_customers") || Has("view_suppliers");
            if (String.Equals(key, "manage_accounts", StringComparison.Ordinal))
                return Has("manage_customers") || Has("manage_suppliers");
            return false;
        }

        private bool Has(string key)
        {
            if (IsEffectiveOwner()) return true;
            if (String.IsNullOrWhiteSpace(key)) return false;
            bool granted;
            lock (_permissionsSync) return _permissions.TryGetValue(key, out granted) && granted;
        }

        public bool HasCustomerAccess()
        {
            return Has("view_accounts") || Has("manage_accounts") || Has("view_customers") || Has("manage_customers");
        }

        public bool HasSupplierAccess()
        {
            return Has("view_accounts") || Has("manage_accounts") || Has("view_suppliers") || Has("manage_suppliers");
        }

        public bool HasProfitReportAccess()
        {
            return Has("view_report_profit");
        }
    }
}
