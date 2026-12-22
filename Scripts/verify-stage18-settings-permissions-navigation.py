#!/usr/bin/env python3
"""Static acceptance checks for Windows settings, permissions and navigation parity."""
from pathlib import Path
import json
import re
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
passed = 0
failed = 0

def check(label, condition):
    global passed, failed
    if condition:
        passed += 1
        print("PASS:", label)
    else:
        failed += 1
        print("FAIL:", label)


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig", errors="replace")

manifest = json.loads(read("Docs/ANDROID_V1.3.77_PARITY_MANIFEST.json"))
settings_cs = read("Views/Pages/SettingsView.xaml.cs")
settings_xaml = read("Views/Pages/SettingsView.xaml")
main_cs = read("Views/MainWindow.xaml.cs")
main_xaml = read("Views/MainWindow.xaml")
perm_cs = read("Models/GranularPermissionCatalog.cs")
users_cs = read("Views/UsersPermissionsWindow.xaml.cs")
users_xaml = read("Views/UsersPermissionsWindow.xaml")
notif_cs = read("Views/NotificationsCenterWindow.cs")
project = read("Rashidi.Accountant.Windows.csproj")

settings_ids = set(re.findall(r'\{"([a-z_]+)"\s*,\s*"', settings_cs.split('public DataGrid RecordsGrid', 1)[0]))
manifest_settings = {x["id"] for x in manifest["settingsCategories"]}
check("Windows settings retain the 15 historical categories and add the desktop devices category", len(manifest_settings) == 15 and (settings_ids - {"devices"}) == manifest_settings and "devices" in settings_ids)

perm_ids = set(re.findall(r'new PermissionDefinition\("([a-z0-9_]+)"', perm_cs))
manifest_perms = {x["id"] for x in manifest["permissions"]}
check("Windows V1.3.80 56-key permission catalog retains every historical V1.3.77 permission", len(manifest_perms) == 40 and manifest_perms.issubset(perm_ids) and len(perm_ids) == 56)
check("Customer and supplier view/manage permissions are independently present", {"view_customers", "manage_customers", "view_suppliers", "manage_suppliers"}.issubset(perm_ids))
check("Profit report permission is present and wired to report visibility", "view_report_profit" in perm_ids and "key == \"profit_loss\" || key == \"products_perf\"" in read("Views/Pages/ReportsView.xaml.cs"))
check("Connected devices settings category is visible and routed from settings", 'Tag="devices" Click="Section_Click"' in settings_xaml and 'btnOpenDevices' in settings_xaml and 'settings.DevicesRequested += (s, e) => Navigate("devices")' in main_cs)
check("Archive settings category opens the central archive manager instead of leaving an informational-only page", 'Tag="archive" Click="Section_Click"' in settings_xaml and 'btnManageArchive' in settings_xaml and 'settings.ArchiveRequested += (s, e) => Navigate("archiveManager")' in main_cs and 'ManageArchive_Click' in settings_cs)
check("Restricted archive/backup users open their first authorized settings section", 'private string FirstAllowedSection()' in settings_cs and 'LoadSection(FirstAllowedSection())' in settings_cs)
check("Settings remembers the last subpage and restores it when returning from another screen", '_lastSettingsPageId = activeSettings.SelectedSection;' in main_cs and 'settings.ShowSectionNotice(_lastSettingsPageId);' in main_cs and 'if (!IsSectionAllowed(section)) return;' in settings_cs)
check("Device list is reachable for owner, sub-user and local profile", 'case "devices": return _session != null;' in main_cs and 'if (section == "devices") return true;' in settings_cs)
check("Sub-user can revoke only the current device and session is then signed out", 'isSelfSubUser = _session.IsSubUser && String.Equals(deviceId, _sessions.CurrentDeviceId' in main_cs and 'await _sessions.SignOutAsync(_session)' in main_cs and 'isSelfSubUser = session.IsSubUser && String.Equals(safeId, CurrentDeviceId' in read("Services/SessionService.cs"))
check("Customer/supplier lists are restricted by the matching party permission", 'HasAnyPermission("view_customers", "manage_customers", "view_accounts", "manage_accounts")' in main_cs and 'HasAnyPermission("view_suppliers", "manage_suppliers", "view_accounts", "manage_accounts")' in main_cs)
check("Customer/supplier edits and creation require their own management permission or legacy manage_accounts", 'HasAnyPermission("manage_customers", "manage_accounts")' in main_cs and 'HasAnyPermission("manage_suppliers", "manage_accounts")' in main_cs)
check("Aggregate all-accounts card sums only visible account categories", 'active.Where(a => CanViewAccountCategory((string)a["category"]))' in main_cs)
check("Backup-only users see backup information instead of system financial settings", '_backupOnlySystemUser' in settings_cs and 'if (_backupOnlySystemUser) return new List<FieldSpec>' in settings_cs and 'العملة والضريبة والمخزون والمزامنة' in settings_cs)
check("Backup and restore remain the only system footer tools for backup-only users", 'btnBackup.Visibility = _section == "system" && (_isAdmin || _canManageBackups)' in settings_cs and 'btnSystemTools.Visibility = _section == "system" && _isAdmin' in settings_cs and 'btnSystemDevices.Visibility = _section == "system" && _isAdmin' in settings_cs)
check("Unsaved settings prompt on section switch with save, discard and cancel", 'تغييرات غير محفوظة' in settings_cs and 'MessageBoxResult.Cancel' in settings_cs and 'RequestSave()' in settings_cs and 'DiscardPendingChanges()' in settings_cs)
check("Failed settings save keeps the user in the current section", 'public Func<bool> SaveRequestCallback' in settings_cs and 'if (choice == MessageBoxResult.Yes) return RequestSave();' in settings_cs and 'private bool SaveSettings(SettingsView view)' in main_cs)
check("Settings fields track edits, including checkbox, combo, password and text controls", all(x in settings_cs for x in ['AttachDirtyTracking', 'TextChanged += SettingChanged', 'SelectionChanged += SettingChanged', 'check.Checked += SettingChanged', 'PasswordChanged += SettingChanged']))
check("Unsaved settings are protected when navigating to another application section", 'activeSettings.ConfirmPendingChangesForNavigation()' in main_cs and 'public bool ConfirmPendingChangesForNavigation()' in settings_cs)
check("Unsaved settings are protected by Back navigation without losing history", 'activeSettings.ConfirmPendingChangesForNavigation()) return;' in main_cs and 'var target = _navigationHistory[_navigationHistory.Count - 1];' in main_cs)
check("Unsaved settings are protected when the application closes", 'if (activeSettings != null && !activeSettings.ConfirmPendingChangesForNavigation())' in main_cs)
check("Unsaved settings are protected before sign-out, account switching and owner deletion", 'private bool ConfirmSettingsBeforeExit()' in main_cs and 'if (!ConfirmSettingsBeforeExit()) return;' in main_cs and 'SignInAgain_Click' in main_cs and 'SignOut_Click' in main_cs and 'DeleteOwner_Click' in main_cs)
check("Opening a different settings subpage uses the same save/discard/cancel guard", 'if (!ConfirmPendingChangesForNavigation()) return;' in settings_cs and 'public void ShowSectionNotice(string section)' in settings_cs)
check("Saved settings refresh the snapshot and clear pending collection edits", 'AcceptSavedSnapshot(ReadStore())' in main_cs and '_editedCollections.Clear(); _logoChanged = false; _isDirty = false;' in settings_cs)
check("Permission editor includes search by Arabic label or stable permission key", 'txtPermissionSearch' in users_xaml and 'PermissionSearch_TextChanged' in users_cs and 'key.IndexOf(query' in users_cs)
check("Permission editor shows enabled count against the reference catalog", 'GranularPermissionCatalog.All.Count' in users_cs and 'UpdatePermissionCount' in users_cs)
check("Additional daily-closing balance editor is read-only without manage_additional_balance", 'new DailyCashClosingWindow(preview, snapshot.Store, snapshot.Accounts,' in main_cs and 'HasPermission("manage_additional_balance")' in main_cs and 'IsReadOnly = !_canManageAdditionalBalance' in read("Views/DailyCashClosingWindow.cs"))
check("Daily-closing service validates the additional-balance grant before storing its value", 'if (!canManageAdditionalBalance && Math.Abs(extraBalance - existingExtraBalance) > 0.005d)' in read("Services/AccountingWorkspaceService.cs") and '["extraBalance"] = MoneyMath.Round(extraBalance)' in read("Services/AccountingWorkspaceService.cs"))
check("Additional balance is formula-only and physical cash discrepancy remains actual minus ledger book balance", 'var extraBalance = MoneyMath.D(closingInput, "extraBalance")' in read("Services/AccountingWorkspaceService.cs") and 'actualBalance - MoneyMath.D(preview, "bookBalance")' in read("Services/AccountingWorkspaceService.cs") and '(actual - _book)' in read("Views/DailyCashClosingWindow.cs"))
check("Daily-close detail and PDF hide additional-balance information without its permission", 'BuildDailyClosingReportRows(close, HasPermission("manage_additional_balance"))' in main_cs and '(item[0] == "extraBalance" && !canViewAdditionalBalance)' in main_cs)
check("Smart recap is gated by view_smart_recap", 'HasPermission("view_smart_recap")' in main_cs and 'smartRecapPanel.Visibility' in main_cs)
check("Notification center is gated by view_notifications", 'case "notifications": return HasPermission("view_notifications")' in main_cs and 'CanOpenSection("notifications")' in main_cs)
check("Notification filtering follows Android permission groups", all(x in main_cs for x in ['"low_stock"', '"debt_limit_exceeded"', '"journal_overdue"', '"smart_weekly_recap"', '"security_device"', '"chat_message"']))
check("Notification read state follows Android owner-shared and sub-user-local semantics", 'notifications.read.' in main_cs and 'notifications_outbox' in read("Services/CloudSyncService.cs") and 'notificationsReadState": allowed = isOwner' in read("Services/CloudSyncService.cs") and 'المستخدم الفرعي فتُحفظ حالته محلياً' in notif_cs)
check("Notification center offers list, local read handling and navigation", all(x in notif_cs for x in ['DataGrid', 'MarkReadRequested', 'NotificationActivated', 'MarkAll_Click']))
check("Notification center is reachable from top bar and drawer", 'btnNotifications' in main_xaml and 'OpenNotifications_Click' in main_xaml and 'Tag="notifications" Click="Navigate_Click"' in main_xaml)
check("New notification center source is included in the explicit .NET Framework project", 'Views\\NotificationsCenterWindow.cs' in project)
check("Settings destination fails closed without session and requires owner/local or explicit access/archive/backup grant", 'case "settings": return _session != null && (_session.IsLocal || (_session.IsOwner && !_session.IsSubUser) || HasAnyPermission("access_settings", "manage_trash_archive", "manage_backups", "view_notifications", "send_whatsapp"));' in main_cs)
check("SettingsView enforces the top-level entry gate and separate general-settings grant", 'private bool _canAccessSettings = false;' in settings_cs and 'private bool _canEditGeneralSettings = false;' in settings_cs and 'bool canAccessSettings, bool canEditGeneralSettings, bool canSendWhatsApp = false, bool canViewNotifications = false)' in settings_cs and 'if (!_canAccessSettings) return false;' in settings_cs and 'if (!_canEditGeneralSettings) return false;' in settings_cs)
check("Archive-only and backup-only users see only their permitted exceptions", 'if (section == "archive") return _canManageTrashArchive;' in settings_cs and 'if (section == "system") return _isAdmin || _canManageBackups;' in settings_cs and 'if (section == "devices") return true;' in settings_cs and 'if (!_canEditGeneralSettings) return false;' in settings_cs)
check("Denied settings pages clear the previous page content instead of leaving stale information visible", 'تم حجب هذا القسم وفق صلاحيات الحساب' in settings_cs and '_fields.Clear(); _editedCollections.Clear(); sectionFieldsHost.Children.Clear();' in settings_cs)
check("Settings editor receives both destination-entry and general-settings permission grants at page creation", 'settings.SetSectionPermissions(_session != null && (!_session.IsSubUser || _session.IsOwner)' in main_cs and '_session != null && (!_session.IsSubUser || _session.IsOwner || HasAnyPermission("access_settings", "manage_trash_archive", "manage_backups", "send_whatsapp", "view_notifications"))' in main_cs and '_session != null && (!_session.IsSubUser || _session.IsOwner || HasPermission("access_settings"))' in main_cs)
check("Primary destination tabs include every permission family that can open their screens", 'btnTabStatistics.Visibility = isOwner || HasAnyPermission("view_statistics", "view_reports", "view_capital_report")' in main_cs and '"view_daily_closing", "manage_service_orders", "stock_adjustment", "view_capital_report", "view_products", "manage_products"' in main_cs and '"view_statements", "add_payments", "manage_cashboxes"' in main_cs)
check("Navigation keeps access filtering and smooth workspace entry", 'button.Visibility = allowed && matches' in main_cs and 'AnimateWorkspaceEntry' in main_cs)

for path in ["Views/MainWindow.xaml", "Views/UsersPermissionsWindow.xaml", "Views/Pages/SettingsView.xaml", "Rashidi.Accountant.Windows.csproj"]:
    try:
        ET.parse(ROOT / path)
        check("XML parses: " + path, True)
    except Exception as exc:
        check("XML parses: " + path, False)
        print("  ", exc)

print("RESULT:", passed, "passed,", failed, "failed")
print("LIMITATION: source/XAML acceptance only; Windows Release x86 build and runtime tests were not run by request.")
sys.exit(1 if failed else 0)
