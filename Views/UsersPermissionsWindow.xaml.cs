using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Models;
using Rashidi.Accountant.Windows.Domain;

namespace Rashidi.Accountant.Windows.Views
{
    public sealed class SubUserListItem
    {
        public JObject Source { get; set; }
        public string Name { get; set; }
        public string Email { get; set; }
        public string RoleLabel { get; set; }
        public string StateLabel { get; set; }
    }

    public partial class UsersPermissionsWindow : Window
    {
        private readonly Func<string, string, string, string, IDictionary<string, bool>, Task<JObject>> _create;
        private readonly Func<JObject, Task> _update;
        private readonly Func<Task<IList<JObject>>> _reload;
        private readonly Dictionary<string, CheckBox> _checks = new Dictionary<string, CheckBox>(StringComparer.Ordinal);
        private readonly List<StackPanel> _permissionGroups = new List<StackPanel>();
        private JObject _selected;
        private bool _loading;
        private bool _busy;

        private void SetBusy(bool busy)
        {
            _busy = busy;
            if (gridUsers != null) gridUsers.IsEnabled = !busy;
            foreach (var check in _checks.Values) check.IsEnabled = !busy && _selected != null;
            if (btnCreateUser != null) btnCreateUser.IsEnabled = !busy;
            if (btnRefreshUsers != null) btnRefreshUsers.IsEnabled = !busy;
            if (btnSavePermissions != null) btnSavePermissions.IsEnabled = !busy && _selected != null;
            if (btnToggleAccess != null) btnToggleAccess.IsEnabled = !busy && _selected != null;
            if (btnForceLogout != null) btnForceLogout.IsEnabled = !busy && _selected != null;
            if (txtRoleLabel != null) txtRoleLabel.IsEnabled = !busy && _selected != null;
            if (txtPermissionSearch != null) txtPermissionSearch.IsEnabled = !busy;
        }

        public UsersPermissionsWindow(IEnumerable<JObject> users,
            Func<string, string, string, string, IDictionary<string, bool>, Task<JObject>> create,
            Func<JObject, Task> update, Func<Task<IList<JObject>>> reload)
        {
            InitializeComponent(); _create = create; _update = update; _reload = reload;
            BuildPermissionControls(); SetUsers(users);
        }
        private void BuildPermissionControls()
        {
            foreach (var group in GranularPermissionCatalog.All.GroupBy(x => x.GroupAr))
            {
                var panel = new StackPanel { Width = 270, Margin = new Thickness(5), Background = System.Windows.Media.Brushes.White };
                panel.Children.Add(new TextBlock { Text = group.Key, FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.DarkSlateBlue, Margin = new Thickness(4, 5, 4, 4) });
                foreach (var definition in group)
                {
                    var check = new CheckBox { Content = definition.LabelAr, Tag = definition.Key, ToolTip = definition.Key, Margin = new Thickness(5, 3, 5, 5), MinHeight = 25, IsEnabled = false };
                    check.Checked += PermissionCheck_Changed; check.Unchecked += PermissionCheck_Changed;
                    _checks[definition.Key] = check; panel.Children.Add(check);
                }
                _permissionGroups.Add(panel);
                permissionsHost.Children.Add(panel);
            }
            UpdatePermissionCount();
        }
        private void PermissionCheck_Changed(object sender, RoutedEventArgs e) { UpdatePermissionCount(); }
        private void PermissionSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            var query = (txtPermissionSearch == null ? String.Empty : txtPermissionSearch.Text ?? String.Empty).Trim();
            foreach (var panel in _permissionGroups)
            {
                var any = false;
                foreach (var check in panel.Children.OfType<CheckBox>())
                {
                    var label = Convert.ToString(check.Content) ?? String.Empty;
                    var key = Convert.ToString(check.Tag) ?? String.Empty;
                    var match = query.Length == 0 || label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    check.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                    if (match) any = true;
                }
                panel.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        private void UpdatePermissionCount()
        {
            if (txtPermissionCount == null) return;
            var enabled = _checks.Values.Count(x => x.IsChecked == true);
            txtPermissionCount.Text = enabled.ToString(System.Globalization.CultureInfo.InvariantCulture) + " مفعلة من " + GranularPermissionCatalog.All.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " صلاحية";
        }
        private void SetUsers(IEnumerable<JObject> users)
        {
            var selectedId = _selected == null ? null : (string)_selected["id"];
            var rows = (users ?? Enumerable.Empty<JObject>()).Where(x => x != null && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isOwner") && (MoneyMath.B(x, "isSubUser") || !String.IsNullOrWhiteSpace((string)x["ownerUid"])))
                .Select(x => new SubUserListItem { Source = (JObject)x.DeepClone(), Name = (string)x["name"] ?? "—", Email = (string)x["email"] ?? "", RoleLabel = (string)x["roleLabel"] ?? "مستخدم فرعي", StateLabel = IsEnabledUser(x) ? "نشط" : (ReadBool(x, "forceLogout", false) ? "مسجل خروجه" : "معطل") }).ToList();
            gridUsers.ItemsSource = rows;
            if (selectedId != null)
            {
                var found = rows.FirstOrDefault(x => (string)x.Source["id"] == selectedId);
                if (found != null) gridUsers.SelectedItem = found;
            }
            if (gridUsers.SelectedItem == null) ClearSelection();
        }
        private void Users_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var row = gridUsers.SelectedItem as SubUserListItem;
            if (row == null) { ClearSelection(); return; }
            _loading = true;
            _selected = (JObject)row.Source.DeepClone();
            txtSelectedName.Text = row.Name; txtSelectedEmail.Text = row.Email; txtRoleLabel.Text = row.RoleLabel; txtRoleLabel.IsEnabled = !_busy; btnToggleAccess.IsEnabled = !_busy; if (btnSavePermissions != null) btnSavePermissions.IsEnabled = !_busy; if (btnForceLogout != null) btnForceLogout.IsEnabled = !_busy;
            var perms = GranularPermissionCatalog.Normalize(ReadPermissionMap(_selected["permissions"] as JObject));
            foreach (var item in _checks)
            { item.Value.IsEnabled = !_busy; item.Value.IsChecked = perms.ContainsKey(item.Key) && perms[item.Key]; }
            UpdatePermissionCount();
            btnToggleAccess.Content = row.StateLabel == "نشط" ? "تعطيل المستخدم" : "إعادة تفعيل المستخدم";
            _loading = false;
        }
        private static IDictionary<string, bool> ReadPermissionMap(JObject value)
        {
            var result = new Dictionary<string, bool>(StringComparer.Ordinal);
            if (value != null)
            {
                foreach (var p in value.Properties())
                {
                    if (p.Value == null || p.Value.Type == JTokenType.Null) continue;
                    result[p.Name] = ReadBool(value, p.Name, false);
                }
            }
            return result;
        }
        private void ClearSelection()
        {
            _selected = null; txtSelectedName.Text = "حدد مستخدماً من القائمة"; txtSelectedEmail.Text = ""; txtRoleLabel.Text = "";
            foreach (var item in _checks) { item.Value.IsEnabled = false; item.Value.IsChecked = false; }
            UpdatePermissionCount();
            btnToggleAccess.IsEnabled = false;
            txtRoleLabel.IsEnabled = false;
            if (btnSavePermissions != null) btnSavePermissions.IsEnabled = false;
            if (btnForceLogout != null) btnForceLogout.IsEnabled = false;
        }
        private void ApplyPreset(string role)
        {
            if (_busy || _selected == null) return;
            var map = GranularPermissionCatalog.RolePreset(role);
            foreach (var item in _checks) item.Value.IsChecked = map.ContainsKey(item.Key) && map[item.Key];
        }
        private void SelectAll_Click(object sender, RoutedEventArgs e) { if (!_busy && _selected != null) foreach (var check in _checks.Values) check.IsChecked = true; }
        private void ClearAll_Click(object sender, RoutedEventArgs e) { if (!_busy && _selected != null) foreach (var check in _checks.Values) check.IsChecked = false; }
        private void CashierPreset_Click(object sender, RoutedEventArgs e) { ApplyPreset("كاشير"); }
        private void AccountantPreset_Click(object sender, RoutedEventArgs e) { ApplyPreset("محاسب"); }
        private void TechnicianPreset_Click(object sender, RoutedEventArgs e) { ApplyPreset("فني صيانة"); }
        private async void Create_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            SetBusy(true);
            try
            {
                var dialog = new NewSubUserWindow { Owner = this };
                if (dialog.ShowDialog() != true) return;
                var created = await _create(dialog.UserName, dialog.Email, dialog.Password, dialog.RoleLabel, dialog.Permissions);
                SetUsers((await _reload()).ToList());
                var row = gridUsers.Items.Cast<SubUserListItem>().FirstOrDefault(x => (string)x.Source["id"] == (string)created["id"]);
                if (row != null) gridUsers.SelectedItem = row;
                txtStatus.Text = "تم إنشاء المستخدم وربطه بالغرفة السحابية. راجع صلاحياته قبل تسليمه بيانات الدخول.";
            }
            catch (Exception ex) { txtStatus.Text = "تعذر إنشاء المستخدم: " + ex.Message; }
            finally { SetBusy(false); }
        }
        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null || _loading || _busy) return;
            var preservedCanAccess = ReadBool(_selected, "canAccess", true);
            SetBusy(true);
            try
            {
                var updated = (JObject)_selected.DeepClone();
                var permissions = new JObject(); foreach (var item in _checks) permissions[item.Key] = item.Value.IsChecked == true;
                updated["permissions"] = permissions; updated["roleLabel"] = txtRoleLabel.Text.Trim();
                updated["canAccess"] = preservedCanAccess && ReadBool(updated, "active", true) && !ReadBool(updated, "isSuspended", false) &&
                    !ReadBool(updated, "forceLogout", false) && !ReadBool(updated, "isDeleted", false);
                await _update(updated);
                _selected = updated;
                SetUsers((await _reload()).ToList());
                txtStatus.Text = "تم حفظ " + GranularPermissionCatalog.All.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " صلاحية والمسمى الوظيفي.";
            }
            catch (Exception ex) { txtStatus.Text = "تعذر حفظ الصلاحيات: " + ex.Message; }
            finally { SetBusy(false); }
        }

        private async void ToggleAccess_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _selected == null) return;
            SetBusy(true);
            try
            {
                var updated = (JObject)_selected.DeepClone();
                var suspended = IsEnabledUser(updated);
                updated["active"] = !suspended; updated["isSuspended"] = suspended;
                updated["forceLogout"] = suspended; updated["isDeleted"] = false; updated["canAccess"] = !suspended;
                if (!suspended) updated["clearKickedDevices"] = true;
                await _update(updated); SetUsers((await _reload()).ToList());
                txtStatus.Text = suspended ? "تم تعطيل المستخدم وفرض تسجيل الخروج." : "تمت إعادة تفعيل المستخدم.";
            }
            catch (Exception ex) { txtStatus.Text = "تعذر تغيير حالة المستخدم: " + ex.Message; }
            finally { SetBusy(false); }
        }
        private async void ForceLogout_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _selected == null) return;
            SetBusy(true);
            try
            {
                var updated = (JObject)_selected.DeepClone(); updated["forceLogout"] = true; updated["canAccess"] = false;
                await _update(updated); SetUsers((await _reload()).ToList()); txtStatus.Text = "تم تسجيل طلب فرض الخروج عند تحقق الجلسة التالية.";
            }
            catch (Exception ex) { txtStatus.Text = "تعذر فرض الخروج: " + ex.Message; }
            finally { SetBusy(false); }
        }
        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            SetBusy(true);
            try { SetUsers((await _reload()).ToList()); txtStatus.Text = "تم تحديث القائمة."; }
            catch (Exception ex) { txtStatus.Text = "تعذر تحديث القائمة: " + ex.Message; }
            finally { SetBusy(false); }
        }
        private static bool ReadBool(JObject value, string key, bool defaultValue)
        {
            if (value == null || value[key] == null || value[key].Type == JTokenType.Null) return defaultValue;
            var token = value[key];
            if (token.Type == JTokenType.Boolean) return token.Value<bool>();
            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
            {
                double number;
                if (!Double.TryParse(token.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out number) ||
                    Double.IsNaN(number) || Double.IsInfinity(number)) return defaultValue;
                return number != 0d;
            }
            bool parsed;
            if (Boolean.TryParse(token.ToString().Trim(), out parsed)) return parsed;
            long numeric;
            return Int64.TryParse(token.ToString().Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out numeric) ? numeric != 0L : defaultValue;
        }

        private static bool IsEnabledUser(JObject value)
        {
            return ReadBool(value, "active", true) && !ReadBool(value, "isSuspended", false) &&
                !ReadBool(value, "forceLogout", false) && ReadBool(value, "canAccess", true) && !ReadBool(value, "isDeleted", false);
        }

        private static bool MoneyBool(JObject o, string key) { return ReadBool(o, key, false); }
    }
}
