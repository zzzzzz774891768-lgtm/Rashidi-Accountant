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
        private JObject _selected;
        private bool _loading;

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
                    var check = new CheckBox { Content = definition.LabelAr, Tag = definition.Key, Margin = new Thickness(5, 3, 5, 5), MinHeight = 25, IsEnabled = false };
                    _checks[definition.Key] = check; panel.Children.Add(check);
                }
                permissionsHost.Children.Add(panel);
            }
        }
        private void SetUsers(IEnumerable<JObject> users)
        {
            var selectedId = _selected == null ? null : (string)_selected["id"];
            var rows = (users ?? Enumerable.Empty<JObject>()).Where(x => x != null && !MoneyMath.B(x, "isDeleted") && !MoneyMath.B(x, "isOwner") && (MoneyMath.B(x, "isSubUser") || !String.IsNullOrWhiteSpace((string)x["ownerUid"])))
                .Select(x => new SubUserListItem { Source = (JObject)x.DeepClone(), Name = (string)x["name"] ?? "—", Email = (string)x["email"] ?? "", RoleLabel = (string)x["roleLabel"] ?? "مستخدم فرعي", StateLabel = (x["active"] == null || x["active"].Value<bool>()) && !MoneyMath.B(x, "isSuspended") ? "نشط" : "معطل" }).ToList();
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
            txtSelectedName.Text = row.Name; txtSelectedEmail.Text = row.Email; txtRoleLabel.Text = row.RoleLabel; btnToggleAccess.IsEnabled = true;
            var perms = GranularPermissionCatalog.Normalize(ReadPermissionMap(_selected["permissions"] as JObject));
            foreach (var item in _checks)
            { item.Value.IsEnabled = true; item.Value.IsChecked = perms.ContainsKey(item.Key) && perms[item.Key]; }
            btnToggleAccess.Content = row.StateLabel == "نشط" ? "تعطيل المستخدم" : "إعادة تفعيل المستخدم";
            _loading = false;
        }
        private static IDictionary<string, bool> ReadPermissionMap(JObject value)
        {
            var result = new Dictionary<string, bool>(StringComparer.Ordinal);
            if (value != null) foreach (var p in value.Properties()) { bool b; if (Boolean.TryParse(p.Value.ToString(), out b)) result[p.Name] = b; }
            return result;
        }
        private void ClearSelection()
        {
            _selected = null; txtSelectedName.Text = "حدد مستخدماً من القائمة"; txtSelectedEmail.Text = ""; txtRoleLabel.Text = "";
            foreach (var item in _checks) { item.Value.IsEnabled = false; item.Value.IsChecked = false; }
            btnToggleAccess.IsEnabled = false;
        }
        private void ApplyPreset(string role)
        {
            if (_selected == null) return;
            var map = GranularPermissionCatalog.RolePreset(role);
            foreach (var item in _checks) item.Value.IsChecked = map.ContainsKey(item.Key) && map[item.Key];
        }
        private void SelectAll_Click(object sender, RoutedEventArgs e) { if (_selected != null) foreach (var check in _checks.Values) check.IsChecked = true; }
        private void ClearAll_Click(object sender, RoutedEventArgs e) { if (_selected != null) foreach (var check in _checks.Values) check.IsChecked = false; }
        private void CashierPreset_Click(object sender, RoutedEventArgs e) { ApplyPreset("كاشير"); }
        private void AccountantPreset_Click(object sender, RoutedEventArgs e) { ApplyPreset("محاسب"); }
        private void TechnicianPreset_Click(object sender, RoutedEventArgs e) { ApplyPreset("فني صيانة"); }
        private async void Create_Click(object sender, RoutedEventArgs e)
        {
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
        }
        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null || _loading) return;
            try
            {
                var updated = (JObject)_selected.DeepClone();
                var permissions = new JObject(); foreach (var item in _checks) permissions[item.Key] = item.Value.IsChecked == true;
                updated["permissions"] = permissions; updated["roleLabel"] = txtRoleLabel.Text.Trim();
                await _update(updated); _selected = updated; SetUsers((await _reload()).ToList());
                txtStatus.Text = "تم حفظ الصلاحيات الأربعين والمسمى الوظيفي.";
            }
            catch (Exception ex) { txtStatus.Text = "تعذر حفظ الصلاحيات: " + ex.Message; }
        }
        private async void ToggleAccess_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null) return;
            try
            {
                var updated = (JObject)_selected.DeepClone();
                var suspended = !((updated["active"] == null || updated["active"].Value<bool>()) && !MoneyBool(updated, "isSuspended"));
                updated["active"] = !suspended; updated["isSuspended"] = suspended; updated["forceLogout"] = suspended;
                await _update(updated); SetUsers((await _reload()).ToList());
                txtStatus.Text = suspended ? "تم تعطيل المستخدم وفرض تسجيل الخروج." : "تمت إعادة تفعيل المستخدم.";
            }
            catch (Exception ex) { txtStatus.Text = "تعذر تغيير حالة المستخدم: " + ex.Message; }
        }
        private async void ForceLogout_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null) return;
            try
            {
                var updated = (JObject)_selected.DeepClone(); updated["forceLogout"] = true;
                await _update(updated); SetUsers((await _reload()).ToList()); txtStatus.Text = "تم تسجيل طلب فرض الخروج عند تحقق الجلسة التالية.";
            }
            catch (Exception ex) { txtStatus.Text = "تعذر فرض الخروج: " + ex.Message; }
        }
        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            try { SetUsers((await _reload()).ToList()); txtStatus.Text = "تم تحديث القائمة."; }
            catch (Exception ex) { txtStatus.Text = "تعذر تحديث القائمة: " + ex.Message; }
        }
        private static bool MoneyBool(JObject o, string key) { return o != null && o[key] != null && o[key].Value<bool>(); }
    }
}
