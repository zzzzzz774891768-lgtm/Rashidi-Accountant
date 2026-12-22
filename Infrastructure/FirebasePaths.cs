using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Rashidi.Accountant.Windows.Infrastructure
{
    /// <summary>مسارات مطابقة للدوال الثابتة في FirebasePathsAndServices.kt من المصدر المرجعي.</summary>
    public static class FirebasePaths
    {
        public const string ProjectId = "accountant-al-rashidi";
        public static string SanitizeEmail(string email) { return Sanitize(email == null ? "" : email.Trim().ToLowerInvariant()); }
        public static string Sanitize(string value)
        {
            return Regex.Replace((value ?? "").Trim(), @"[.#$\[\]/]", "_");
        }
        public static string OwnerRoomKey(string ownerUid)
        {
            var clean = Sanitize(ownerUid);
            return clean.StartsWith("room_", StringComparison.Ordinal) ? clean : "room_" + clean;
        }
        public static string NormalizeRoomKey(string roomKey)
        {
            var clean = (roomKey ?? "").Trim();
            if (clean.StartsWith("rashidi_cloud_", StringComparison.Ordinal)) clean = clean.Substring("rashidi_cloud_".Length);
            if (String.IsNullOrWhiteSpace(clean)) return "";
            return clean.StartsWith("room_", StringComparison.Ordinal) ? "room_" + Sanitize(clean.Substring("room_".Length)) : "room_" + Sanitize(clean);
        }
        public static string BaseRoom(string roomKey) { return "rashidi_cloud_" + NormalizeRoomKey(roomKey); }
        public static string UserDirectory(string email) { return "rashidi_user_directory/" + SanitizeEmail(email); }
        public static string Invitation(string code) { return "invitation_codes/" + Sanitize((code ?? "").Trim()); }
        public static string DeletedRoomGuard(string roomKey) { return "rashidi_deleted_rooms_guard/" + Sanitize(NormalizeRoomKey(roomKey)); }
        public static string RoomWipeEpoch(string roomKey) { return RoomNode(roomKey, "roomWipeMeta/wipeEpoch"); }
        public static string MetaWipeEpoch(string roomKey) { return RoomNode(roomKey, "meta/roomWipeEpochV15"); }
        public static string RoomTombstone(string roomKey) { return RoomNode(roomKey, "tombstone"); }
        public static string RoomUsers(string roomKey) { return RoomNode(roomKey, "users"); }
        public static string RoomDevices(string roomKey) { return RoomNode(roomKey, "devices"); }
        public static string RoomKickedDevices(string roomKey) { return RoomNode(roomKey, "kicked_devices"); }
        public static string RoomKickedDeviceItem(string roomKey, string deviceId) { return RoomItem(roomKey, "kicked_devices", deviceId); }
        public static string RoomFcmTokens(string roomKey) { return RoomNode(roomKey, "fcmTokens"); }
        public static string RoomNotificationsReadState(string roomKey, string stateKey = "shared") { return RoomItem(roomKey, "notificationsReadState", stateKey); }
        public static string RoomNotificationsOutbox(string roomKey) { return RoomNode(roomKey, "notifications_outbox"); }
        public static string RoomLoginEvents(string roomKey) { return RoomNode(roomKey, "loginEvents"); }
        public static string RoomAdminCommand(string roomKey, string commandId) { return RoomItem(roomKey, "admin_commands", commandId); }
        public static string RoomAiUserData(string roomKey, string uid) { return RoomItem(roomKey, "ai_user_data", uid); }
        public static string RoomNode(string roomKey, string child) { return BaseRoom(roomKey) + "/" + child; }
        public static string RoomItem(string roomKey, string collection, string id) { return RoomNode(roomKey, Sanitize(collection) + "/" + Sanitize(id)); }
        public static string RoomUserDevicesForUser(string roomKey, string uid) { return RoomNode(roomKey, "user_devices/" + Sanitize(uid)); }

        // هذه هي مجموعات السحب/المزامنة الفعلية في CloudRoomPullResult، وليست أسماء افتراضية.
        public static readonly string[] OwnerCollections = {
            "store", "meta", "roomWipeMeta", "deleted_items",
            "accounts", "products", "warehouses", "invoices", "transactions", "stockMovements",
            "stockAdjustments", "dailyJournalEntries", "dailyRepaymentSchedules", "dailyClosings",
            "serviceOrders", "printingCopyRecordsV31", "quotations", "users", "devices", "auditLogs"
        };

        public static string[] ReadableCollections(bool isOwner, System.Collections.Generic.IDictionary<string, bool> permissions)
        {
            return ReadableCollections(isOwner, !isOwner, permissions);
        }

        public static string[] ReadableCollections(bool isOwner, bool isSubUser, System.Collections.Generic.IDictionary<string, bool> permissions)
        {
            if (isOwner && !isSubUser) return OwnerCollections;
            var p = permissions ?? new System.Collections.Generic.Dictionary<string, bool>();
            Func<string, bool> has = k => p.ContainsKey(k) && p[k];
            var cols = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal) { "store", "meta", "roomWipeMeta", "deleted_items", "warehouses" };
            bool account = new[] { "view_accounts", "manage_accounts", "view_customers", "manage_customers", "view_suppliers", "manage_suppliers", "view_statements", "add_payments", "manage_cashboxes", "manage_expenses", "create_sales", "edit_delete_sales", "manage_wholesale_sales", "manage_returns", "manage_additional_balance", "create_purchases", "edit_delete_purchases", "manage_daily_journal", "manage_service_orders", "stock_adjustment", "view_reports", "view_statistics", "view_capital_report", "view_annual_closing", "perform_annual_closing", "view_annual_archive" }.Any(has);
            bool stock = new[] { "view_products", "manage_products", "stock_adjustment", "view_sales", "create_sales", "edit_delete_sales", "manage_wholesale_sales", "manage_returns", "view_annual_closing", "perform_annual_closing", "view_purchases", "create_purchases", "edit_delete_purchases", "view_reports", "view_statistics" }.Any(has);
            bool transactions = new[] { "view_accounts", "manage_accounts", "view_transactions", "view_statements", "add_payments", "manage_cashboxes", "manage_expenses", "manage_daily_closing", "view_daily_closing", "manage_additional_balance", "view_sales", "create_sales", "edit_delete_sales", "view_purchases", "create_purchases", "edit_delete_purchases", "view_daily_journal", "manage_daily_journal", "manage_service_orders", "stock_adjustment", "manage_wholesale_sales", "manage_returns", "perform_annual_closing", "view_annual_closing", "view_annual_archive", "view_reports", "view_statistics", "view_capital_report" }.Any(has);
            bool canReadDailyOps = new[] { "view_daily_journal", "manage_daily_journal", "create_sales", "edit_delete_sales", "create_purchases", "edit_delete_purchases", "manage_wholesale_sales", "manage_returns", "add_payments", "manage_service_orders", "view_reports" }.Any(has);
            if (account) cols.Add("accounts");
            if (stock || has("view_capital_report")) cols.Add("products");
            if (stock) cols.Add("stockMovements");
            if (new[] { "view_products", "manage_products", "stock_adjustment", "view_annual_closing", "perform_annual_closing", "view_annual_archive", "view_reports" }.Any(has)) cols.Add("stockAdjustments");
            if (new[] { "view_sales", "create_sales", "edit_delete_sales", "view_purchases", "create_purchases", "edit_delete_purchases", "manage_wholesale_sales", "manage_returns", "view_annual_closing", "perform_annual_closing", "view_annual_archive", "view_statements", "view_reports", "view_statistics" }.Any(has)) cols.Add("invoices");
            if (new[] { "view_sales", "create_sales", "edit_delete_sales" }.Any(has)) cols.Add("quotations");
            if (transactions) cols.Add("transactions");
            if (canReadDailyOps) cols.Add("dailyJournalEntries");
            if (new[] { "view_daily_journal", "manage_daily_journal" }.Any(has)) cols.Add("dailyRepaymentSchedules");
            if (canReadDailyOps || new[] { "manage_cashboxes", "view_daily_closing", "manage_daily_closing", "view_reports", "view_annual_closing", "perform_annual_closing", "view_annual_archive" }.Any(has)) cols.Add("dailyClosings");
            if (has("manage_service_orders") || (!p.ContainsKey("manage_service_orders") && new[] { "view_sales", "create_sales", "edit_delete_sales" }.Any(has))) cols.Add("serviceOrders");
            if (canReadDailyOps) cols.Add("printingCopyRecordsV31");
            if (isSubUser) cols.Add("user_devices");
            if (has("view_reports")) cols.Add("auditLogs");
            return cols.ToArray();
        }
    }
}
