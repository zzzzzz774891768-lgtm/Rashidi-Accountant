using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using System.IO;
using Newtonsoft.Json.Linq;
using Rashidi.Accountant.Windows.Domain;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class SettingsView : UserControl, IWorkspaceRecordsPage
    {
        private sealed class FieldSpec
        {
            public string Key; public string Label; public string Kind; public string DefaultValue; public bool Local; public string[] Options;
            public FieldSpec(string key, string label, string kind = "text", string defaultValue = "", bool local = false, string[] options = null)
            { Key = key; Label = label; Kind = kind; DefaultValue = defaultValue; Local = local; Options = options ?? new string[0]; }
        }
        private readonly Dictionary<string, FrameworkElement> _fields = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal);
        private JObject _store = new JObject();
        private readonly Dictionary<string, string> _localValues = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, JArray> _editedCollections = new Dictionary<string, JArray>(StringComparer.Ordinal);
        private readonly List<KeyValuePair<string, string>> _cashboxOptions = new List<KeyValuePair<string, string>>();
        private readonly List<KeyValuePair<string, string>> _warehouseOptions = new List<KeyValuePair<string, string>>();
        private string _section = "account_profile";
        private string _logoDataUrl = String.Empty;
        private bool _logoChanged;
        private Image _logoPreview;
        private bool _isAdmin = false;
        private bool _canManageTrashArchive = false;
        private bool _canManageBackups = false;
        private bool _canAccessSettings = false;
        private bool _canSendWhatsApp = false;
        private bool _canViewNotifications = false;
        private bool _canEditGeneralSettings = false;
        private bool _backupOnlySystemUser;
        private bool _buildingSection;
        private readonly DispatcherTimer _settingsSearchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        private static readonly Dictionary<string, SolidColorBrush> BrushCache = new Dictionary<string, SolidColorBrush>(StringComparer.OrdinalIgnoreCase);
        private static readonly object BrushCacheLock = new object();
        private bool _isDirty;
        private readonly Dictionary<string, string> _titles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            {"account_profile","الحساب والملف الشخصي"}, {"personal","بيانات المحل والبيانات الشخصية"},
            {"language","إعدادات التطبيق والمظهر واللغة"}, {"categories_and_services","الفئات وأنواع الخدمات"},
            {"daily_closing_settings","إعدادات الإغلاق اليومي والسنوي"}, {"printing","إعدادات الفواتير والطباعة"},
            {"notifications","الإشعارات والتنبيهات"}, {"whatsapp","إعدادات وأتمتة واتساب"},
            {"ai_assistant","الذكاء الاصطناعي (المساعد الذكي)"}, {"security","الأمان وقفل التطبيق (PIN)"},
            {"users","المستخدمون والصلاحيات"}, {"devices","الأجهزة المتصلة"}, {"archive","قسم الأرشفة واستعادة المحذوفات"},
            {"system","إدارة النظام"}, {"smart_recap","الملخص الذكي (الأسبوعي والشهري)"},
            {"developer","المطور"}
        };
        public DataGrid RecordsGrid { get { return null; } }
        public Action<string> SectionSelected;
        public event EventHandler SaveRequested;
        // Returns true only after the host has validated and accepted the save.
        // The event remains for compatibility with existing workspace integrations.
        public Func<bool> SaveRequestCallback { get; set; }
        public Func<Task<bool>> SaveRequestAsyncCallback { get; set; }
        public event EventHandler PinRequested;
        public event EventHandler LockRequested;
        public event EventHandler BackupRequested;
        public event EventHandler RestoreRequested;
        public event EventHandler DiagnosticsRequested;
        public event EventHandler UsersRequested;
        public event EventHandler AccountProfileRequested;
        public event EventHandler SystemToolsRequested;
        public event EventHandler SystemDevicesRequested;
        public event EventHandler DevicesRequested;
        public event EventHandler ArchiveRequested;
        public string SelectedSection { get { return _section; } }
        public bool DarkTheme { get { var v = GetLocal("darkMode", "0"); return v == "1" || String.Equals(v, "true", StringComparison.OrdinalIgnoreCase); } }
        public void SetDarkTheme(bool value)
        {
            _localValues["darkMode"] = value ? "1" : "0";
            ApplySectionTheme();
        }
        public void SetStoreSnapshot(JObject store)
        {
            _store = store == null ? new JObject() : (JObject)store.DeepClone();
            foreach (var key in new[] { "darkMode", "themeColor", "fontSize", "uiDensity", "uiCardStyle" })
                if (!_localValues.ContainsKey(key) && _store[key] != null) _localValues[key] = _store[key].ToString();
            // A background cloud refresh must not rebuild controls or discard unsaved edits.
            if (_isDirty) return;
            _logoDataUrl = _store["logoDataUrl"] == null ? String.Empty : _store["logoDataUrl"].ToString();
            _logoChanged = false;
            LoadSection(_section);
        }
        public void SetLookupOptions(IEnumerable<KeyValuePair<string, string>> cashboxes, IEnumerable<KeyValuePair<string, string>> warehouses)
        {
            _cashboxOptions.Clear(); _warehouseOptions.Clear();
            if (cashboxes != null) _cashboxOptions.AddRange(cashboxes.Where(x => !String.IsNullOrWhiteSpace(x.Key)));
            if (warehouses != null) _warehouseOptions.AddRange(warehouses.Where(x => !String.IsNullOrWhiteSpace(x.Key)));
            if (_section == "printing" && !_isDirty) LoadSection(_section);
        }
        public void SetLocalValue(string key, string value)
        {
            if (String.IsNullOrWhiteSpace(key)) return;
            _localValues[key] = value ?? "";
            if (String.Equals(key, "darkMode", StringComparison.Ordinal)) ApplySectionTheme();
        }
        public void SetStatus(string message) { txtSettingsStatus.Text = message ?? ""; }
        public void SetSectionPermissions(bool isAdmin, bool canManageTrashArchive, bool canManageBackups, bool canAccessSettings, bool canEditGeneralSettings, bool canSendWhatsApp = false, bool canViewNotifications = false)
        {
            _isAdmin = isAdmin; _canManageTrashArchive = canManageTrashArchive; _canManageBackups = canManageBackups;
            _canAccessSettings = canAccessSettings; _canEditGeneralSettings = canEditGeneralSettings;
            _canSendWhatsApp = canSendWhatsApp; _canViewNotifications = canViewNotifications;
            _backupOnlySystemUser = !isAdmin && canManageBackups;
            UpdateNavigationSelection();
            if (!IsSectionAllowed(_section)) LoadSection(FirstAllowedSection());
            else if (_section == "system") LoadSection("system");
        }
        private string FirstAllowedSection()
        {
            foreach (var candidate in new[] { "account_profile", "archive", "system", "whatsapp", "notifications", "devices", "language", "developer" })
                if (IsSectionAllowed(candidate)) return candidate;
            return "account_profile";
        }
        private bool IsSectionAllowed(string section)
        {
            // Match Android's independent exceptions: archive and backup users may
            // open only their dedicated tools; general settings require access_settings.
            if (section == "archive") return _canManageTrashArchive;
            if (section == "system") return _isAdmin || _canManageBackups;
            if (section == "whatsapp") return _isAdmin || _canSendWhatsApp || _canEditGeneralSettings;
            if (section == "notifications") return _isAdmin || _canViewNotifications || _canEditGeneralSettings;
            if (!_canAccessSettings) return false;
            if (section == "devices") return true;
            if (!_canEditGeneralSettings) return false;
            if (section == "account_profile" || section == "language" || section == "developer") return true;
            if (section == "personal" || section == "categories_and_services" ||
                section == "daily_closing_settings" || section == "printing" ||
                section == "ai_assistant" || section == "security" ||
                section == "users" || section == "smart_recap") return _isAdmin;
            return false;
        }
        public bool HasUnsavedChanges { get { return _isDirty; } }
        public bool ConfirmPendingChangesForNavigation()
        {
            if (!_isDirty) return true;
            var choice = MessageBox.Show(
                "لديك تغييرات غير محفوظة في الإعدادات. هل تريد حفظها قبل المغادرة؟\n\nنعم: حفظ ومتابعة\nلا: تجاهل التغييرات\nإلغاء: البقاء في الصفحة الحالية",
                "تغييرات غير محفوظة", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
            if (choice == MessageBoxResult.Cancel) return false;
            if (choice == MessageBoxResult.Yes) return RequestSave();
            DiscardPendingChanges();
            return true;
        }
        public void ShowSectionNotice(string section)
        {
            if (!IsSectionAllowed(section)) return;
            if (String.Equals(section, _section, StringComparison.Ordinal)) return;
            if (!ConfirmPendingChangesForNavigation()) return;
            LoadSection(section);
        }
        public void SetStoreValues(string name, string owner, string currency, bool tax, string rate, bool inclusive)
        {
            _store["name"] = name ?? ""; _store["ownerName"] = owner ?? ""; _store["currency"] = currency ?? "ر.ي";
            _store["taxEnabled"] = tax; _store["taxRate"] = rate ?? "0"; _store["taxIncluded"] = inclusive;
            LoadSection(_section);
        }
        public JObject BuildStorePatch()
        {
            if (!IsSectionAllowed(_section))
                throw new UnauthorizedAccessException("لا تملك صلاحية تعديل هذا القسم من الإعدادات.");
            if (_section == "language" && !_isAdmin) return new JObject();
            var patch = new JObject();
            foreach (var pair in _fields)
            {
                var spec = CurrentSpecs().FirstOrDefault(x => x.Key == pair.Key);
                if (spec == null || spec.Local || spec.Kind == "info") continue;
                var value = ReadControl(pair.Value, spec);
                if (spec.Kind == "list")
                {
                    patch[spec.Key] = new JArray((value ?? "").Split(new[] { ',', '\n', '،' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
                }
                else if (spec.Kind == "bool") patch[spec.Key] = String.Equals(value, "1", StringComparison.Ordinal);
                else if (spec.Kind == "number")
                {
                    double number;
                    if (!MoneyMath.TryParseDoubleInput(value, out number))
                        throw new InvalidOperationException("القيمة الرقمية غير صحيحة في الحقل: " + spec.Label);
                    patch[spec.Key] = number;
                }
                else if (spec.Kind == "integer")
                {
                    int number;
                    if (!MoneyMath.TryParseIntInput(value, out number)) throw new InvalidOperationException("أدخل عدداً صحيحاً في الحقل: " + spec.Label);
                    patch[spec.Key] = number;
                }
                else patch[spec.Key] = value ?? "";
            }
            if (_section == "system" && patch["taxRate"] != null && ((double)patch["taxRate"] < 0d || (double)patch["taxRate"] > 100d))
                throw new InvalidOperationException("نسبة الضريبة يجب أن تكون بين صفر و100.");
            foreach (var edited in _editedCollections)
                patch[edited.Key] = edited.Value == null ? new JArray() : edited.Value.DeepClone();
            if (_section == "system" && patch["customCurrencies"] is JArray currencies)
            {
                if (currencies.Count == 0) throw new InvalidOperationException("يجب الاحتفاظ بعملة واحدة على الأقل.");
                var selectedCurrency = patch["currency"] == null ? (string)_store["currency"] : patch["currency"].ToString();
                if (!currencies.Any(x => String.Equals(x.ToString(), selectedCurrency, StringComparison.OrdinalIgnoreCase)))
                    patch["currency"] = currencies[0].ToString();
            }
            if (_section == "personal" && _logoChanged) patch["logoDataUrl"] = _logoDataUrl;
            // Keep visual preferences mirrored to the shared store contract while the app also
            // writes them to local Windows preferences for immediate application.
            if (_section == "language" && _canEditGeneralSettings)
            {
                foreach (var key in new[] { "darkMode", "themeColor", "fontSize", "uiDensity", "uiCardStyle" })
                    if (_fields.ContainsKey(key))
                    {
                        var spec = CurrentSpecs().First(x => x.Key == key);
                        var localValue = ReadControl(_fields[key], spec);
                        patch[key] = spec.Kind == "bool" ? (JToken)new JValue(localValue == "1") : new JValue(localValue);
                    }
            }
            // Local-only sections must not enqueue an otherwise empty cloud store update.
            if (patch.HasValues) patch["storeUpdatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (patch["decimals"] != null && ((int)patch["decimals"] < 0 || (int)patch["decimals"] > 4))
                throw new InvalidOperationException("عدد الخانات العشرية يجب أن يكون بين 0 و4.");
            if (patch["autoSyncMinutes"] != null && ((int)patch["autoSyncMinutes"] < 1 || (int)patch["autoSyncMinutes"] > 1440))
                throw new InvalidOperationException("فاصل المزامنة يجب أن يكون بين دقيقة واحدة و1440 دقيقة.");
            if (patch["lateInvoiceDays"] != null && ((int)patch["lateInvoiceDays"] < 1 || (int)patch["lateInvoiceDays"] > 3650))
                throw new InvalidOperationException("أيام التأخير يجب أن تكون بين 1 و3650 يوماً.");
            if (patch["defaultMinStock"] != null && (int)patch["defaultMinStock"] < 0)
                throw new InvalidOperationException("حد المخزون الافتراضي لا يمكن أن يكون سالباً.");
            foreach (var quantityKey in new[] { "defaultSaleItemQuantity", "defaultNewProductQuantity" })
                if (patch[quantityKey] != null && ((double)patch[quantityKey] <= 0d || (double)patch[quantityKey] > 1000000d))
                    throw new InvalidOperationException("الكميات الافتراضية يجب أن تكون أكبر من صفر وأقل من مليون.");
            if (patch["nextInvoiceNum"] != null && (int)patch["nextInvoiceNum"] < 1)
                throw new InvalidOperationException("رقم الفاتورة التالية يجب أن يكون 1 أو أكبر.");
            if (patch["autoWhatsappDebtLimit"] != null && (double)patch["autoWhatsappDebtLimit"] < 0d)
                throw new InvalidOperationException("سقف تنبيه الدين لا يمكن أن يكون سالباً.");
            foreach (var delayKey in new[] { "whatsappReturnDelayMsV62", "whatsappPdfReturnDelayMsV70" })
                if (patch[delayKey] != null && ((long)patch[delayKey] < 0L || (long)patch[delayKey] > 60000L))
                    throw new InvalidOperationException("مدة تأخير واتساب يجب أن تكون بين صفر و60000 مللي ثانية.");
            if (patch["whatsappDebtReminderWeekdayV60"] != null && ((int)patch["whatsappDebtReminderWeekdayV60"] < 0 || (int)patch["whatsappDebtReminderWeekdayV60"] > 6))
                throw new InvalidOperationException("يوم تذكير الدين يجب أن يكون بين 0 و6.");
            if (patch["annualClosingAvailabilityMode"] != null && patch["annualClosingAvailabilityMode"].ToString() == "specific_date")
            {
                DateTime availabilityDate;
                if (!DateTime.TryParseExact((string)patch["annualClosingAvailabilityDate"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out availabilityDate))
                    throw new InvalidOperationException("أدخل تاريخ إتاحة الإغلاق السنوي بصيغة YYYY-MM-DD.");
            }
            if (patch["cleanupDeletedAfterDays"] != null && (int)patch["cleanupDeletedAfterDays"] < 0)
                throw new InvalidOperationException("مدة الاحتفاظ لا يمكن أن تكون سالبة.");
            if (patch["dailyClosingTime"] != null)
            {
                TimeSpan closingTime;
                if (!TimeSpan.TryParseExact((string)patch["dailyClosingTime"], new[] { @"hh\:mm", @"h\:mm" }, CultureInfo.InvariantCulture, out closingTime) || closingTime < TimeSpan.Zero || closingTime >= TimeSpan.FromDays(1))
                    throw new InvalidOperationException("أدخل وقت الإغلاق بصيغة 24 ساعة مثل 21:00.");
            }
            return patch;
        }
        public IDictionary<string, string> BuildLocalSettings()
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!IsSectionAllowed(_section)) return result;
            foreach (var pair in _fields)
            {
                var spec = CurrentSpecs().FirstOrDefault(x => x.Key == pair.Key);
                if (spec == null) continue;
                if (!spec.Local && !(_section == "language" && !_isAdmin)) continue;
                result[spec.Key] = ReadControl(pair.Value, spec);
            }
            if (_localValues.ContainsKey("darkMode")) result["darkMode"] = _localValues["darkMode"];
            return result;
        }
        private string GetLocal(string key, string fallback) { string value; return _localValues.TryGetValue(key, out value) ? value : fallback; }
        private static bool MoneyBool(JObject o, string key) { return o != null && o[key] != null && (o[key].Type == JTokenType.Boolean ? o[key].Value<bool>() : String.Equals(o[key].ToString(), "true", StringComparison.OrdinalIgnoreCase)); }
        private string Value(FieldSpec spec)
        {
            if (spec.Local || (_section == "language" && !_isAdmin)) return GetLocal(spec.Key, spec.DefaultValue);
            var token = _store[spec.Key];
            if (token == null || token.Type == JTokenType.Null) return spec.DefaultValue;
            if (spec.Kind == "bool") return MoneyMath.B(_store, spec.Key) || String.Equals(token.ToString(), "1", StringComparison.Ordinal) ? "1" : "0";
            if (spec.Kind == "list" && token is JArray) return String.Join(", ", ((JArray)token).Select(x => x.ToString()));
            return token.ToString();
        }
        private static void ApplyControlValue(FrameworkElement element, FieldSpec spec, string value)
        {
            if (element == null) return;
            var text = value ?? String.Empty;
            var check = element as CheckBox;
            if (check != null) { check.IsChecked = text == "1" || String.Equals(text, "true", StringComparison.OrdinalIgnoreCase); return; }
            var combo = element as ComboBox;
            if (combo != null)
            {
                foreach (var item in combo.Items)
                {
                    var choice = item as ComboBoxItem;
                    if (choice != null && (String.Equals(Convert.ToString(choice.Tag, CultureInfo.InvariantCulture), text, StringComparison.Ordinal) ||
                        (choice.Tag == null && String.Equals(Convert.ToString(choice.Content, CultureInfo.InvariantCulture), text, StringComparison.Ordinal))))
                    { combo.SelectedItem = choice; return; }
                }
                return;
            }
            var password = element as PasswordBox;
            if (password != null) { password.Password = text; return; }
            var box = element as TextBox;
            if (box != null) box.Text = text;
        }

        private static string ReadControl(FrameworkElement element, FieldSpec spec)
        {
            var check = element as CheckBox; if (check != null) return check.IsChecked == true ? "1" : "0";
            var combo = element as ComboBox;
            if (combo != null)
            {
                var choice = combo.SelectedItem as ComboBoxItem;
                if (choice != null && choice.Tag != null) return choice.Tag.ToString();
                return Convert.ToString(combo.SelectedItem, CultureInfo.InvariantCulture) ?? spec.DefaultValue;
            }
            var password = element as PasswordBox; if (password != null) return password.Password ?? "";
            var box = element as TextBox; if (box != null) return box.Text ?? "";
            return spec.DefaultValue;
        }
        private IList<FieldSpec> CurrentSpecs()
        {
            switch (_section)
            {
                case "account_profile": return new List<FieldSpec> {
                    new FieldSpec("accountName","اسم المستخدم الحالي","info","غير متاح",true),
                    new FieldSpec("accountEmail","البريد الإلكتروني للحساب","info","غير متاح",true),
                    new FieldSpec("accountRoom","غرفة البيانات السحابية","info","حساب محلي",true),
                    new FieldSpec("accountProfileHint","إدارة الحساب","info","يمكن تعديل اسم العرض وكلمة مرور الدخول من زر تعديل بيانات الحساب أسفل الصفحة.") };
                case "personal": return new List<FieldSpec> {
                    new FieldSpec("name","اسم المحل / الشركة *"), new FieldSpec("ownerName","اسم المالك"),
                    new FieldSpec("phone","رقم الهاتف"), new FieldSpec("whatsapp","رقم واتساب"), new FieldSpec("email","البريد الإلكتروني"),
                    new FieldSpec("address","العنوان"), new FieldSpec("country","الدولة","text","اليمن") };
                case "language": return new List<FieldSpec> {
                    new FieldSpec("language","لغة الواجهة","select","ar",false,new[]{"ar","en"}),
                    new FieldSpec("themeColor","لون الواجهة","select","amber",false,new[]{"amber","blue","teal","green","purple"}),
                    new FieldSpec("darkMode","الوضع الليلي","bool","0"),
                    new FieldSpec("fontSize","حجم الخط","select","medium",false,new[]{"small","medium","large"}),
                    new FieldSpec("uiDensity","كثافة القوائم والجداول","select","comfortable",false,new[]{"comfortable","compact"}),
                    new FieldSpec("uiCardStyle","نمط البطاقات","select","elevated",false,new[]{"elevated","flat"}),
                    new FieldSpec("smallScreenMode","تحسين الشاشات الصغيرة","bool","0",true),
                    new FieldSpec("showTodayProfitOnDashboard","إظهار صافي ربح اليوم في الرئيسية","bool","1") };
                case "categories_and_services": return new List<FieldSpec> {
                    new FieldSpec("productCategories","إدارة فئات المنتجات","collection_product_categories"),
                    new FieldSpec("customServiceTypes","أنواع خدمات البرمجة والصيانة","collection_service_types") };
                case "daily_closing_settings": return new List<FieldSpec> {
                    new FieldSpec("dailyClosingShowEmptyCashPurchases","إظهار مشتريات النقد حتى عندما تكون صفرًا","bool","0"),
                    new FieldSpec("dailyClosingShowEmptyGeneralExpenses","إظهار المصروفات العامة الصفرية","bool","0"),
                    new FieldSpec("dailyClosingShowEmptyCashReturns","إظهار المرتجعات النقدية الصفرية","bool","0"),
                    new FieldSpec("dailyClosingShowEmptyCustomerPayments","إظهار دفعات العملاء الصفرية","bool","0"),
                    new FieldSpec("dailyClosingShowBankWalletMovements","إظهار حركات البنوك والمحافظ","bool","1"),
                    new FieldSpec("dailyClosingCustomFields","الحقول المخصصة للإغلاق اليومي","collection_daily_closing_fields"),
                    new FieldSpec("allowDeleteDailyClosingAfter24Hours","السماح بحذف الإغلاق بعد 24 ساعة","bool","0"),
                    new FieldSpec("annualClosingAvailabilityEnabled","تفعيل نافذة إتاحة الإغلاق السنوي","bool","1"),
                    new FieldSpec("annualClosingAvailabilityMode","موعد إتاحة الإغلاق السنوي","select","all_year",false,new[]{"all_year","december_onward","specific_date"}),
                    new FieldSpec("annualClosingAvailabilityDate","تاريخ الإتاحة المحدد (YYYY-MM-DD)","text","") };
                case "printing": return new List<FieldSpec> {
                    new FieldSpec("invoicePrefix","بادئة أرقام الفواتير","text","INV-"),
                    new FieldSpec("nextInvoiceNum","رقم الفاتورة التالي","integer","1001"),
                    new FieldSpec("defaultCashboxId","حساب القبض الافتراضي","cashbox_lookup","ACC-CASH-MAIN"),
                    new FieldSpec("defaultBankId","الحساب البنكي الافتراضي","cashbox_lookup",""),
                    new FieldSpec("defaultWarehouseId","المخزن الافتراضي","warehouse_lookup","WH-MAIN"),
                    new FieldSpec("defaultQuantityOneOnSaleInvoice","بدء كمية بند البيع بواحد","bool","1"),
                    new FieldSpec("defaultQuantityOneOnNewProduct","بدء كمية المنتج الجديد بواحد","bool","1"),
                    new FieldSpec("defaultQuantityOneOnAdd","بدء الكمية عند الإضافة بواحد","bool","1"),
                    new FieldSpec("defaultSaleItemQuantity","الكمية الافتراضية لبند البيع","number","1"),
                    new FieldSpec("defaultNewProductQuantity","الكمية الافتراضية للمنتج الجديد","number","1"),
                    new FieldSpec("keepInvoicePopupOpenAfterAdd","إبقاء نافذة الفاتورة مفتوحة بعد إضافة بند","bool","1"),
                    new FieldSpec("autoShowProductPrice","إظهار سعر المنتج تلقائياً عند اختياره","bool","1"),
                    new FieldSpec("showPdfSignatures","إظهار خانات التوقيع في PDF","bool","1"),
                    new FieldSpec("showRemainingBalanceOnPrint","إظهار الرصيد السابق والمتبقي في الطباعة","bool","1"),
                    new FieldSpec("barcodeContinuousScan","زيادة كمية البند عند تكرار مسح الباركود","bool","0"),
                    new FieldSpec("invoiceFooterNote","تذييل الفاتورة وملفات PDF","multiline"),
                    new FieldSpec("defaultPrinter","الطابعة الافتراضية الخاصة بنظام Windows","text","",true),
                    new FieldSpec("defaultPaperSize","حجم الورق","select","A4",false,new[]{"A4","80mm","58mm"}),
                    new FieldSpec("pdfOutputFolder","مجلد حفظ PDF الخاص بنظام Windows","text","",true) };
                case "notifications": return new List<FieldSpec> {
                    new FieldSpec("lowStockAlert","تنبيه نقص المخزون","bool","1"),
                    new FieldSpec("defaultMinStock","الحد الأدنى الافتراضي للتنبيه عن المخزون","integer","5"),
                    new FieldSpec("autoWhatsappOnLimit","تفعيل تنبيه واتساب عند بلوغ سقف الدين","bool","1"),
                    new FieldSpec("autoWhatsappDebtLimit","سقف الدين لإرسال التنبيه","number","2000"),
                    new FieldSpec("soundEnabled","أصوات التنبيهات","bool","1"),
                    new FieldSpec("vibrationEnabled","الاهتزاز عند التنبيه (إذا كان الجهاز يدعمه)","bool","1"),
                    new FieldSpec("overdueInvoiceAlerts","تنبيه الفواتير الآجلة المتأخرة في Windows","bool","1",true),
                    new FieldSpec("lateInvoiceDays","أيام التأخير قبل التنبيه","integer","30"),
                    new FieldSpec("readyServiceAlerts","تنبيه طلبات الصيانة الجاهزة غير المستلمة في Windows","bool","1",true),
                    new FieldSpec("syncAlerts","تنبيه العمليات التي تحتاج مزامنة في Windows","bool","1",true) };
                case "whatsapp": return new List<FieldSpec> {
                    new FieldSpec("whatsappAutoSendEnabledV60","تفعيل خيارات الإرسال التلقائي (تُحفظ للمزامنة) ","bool","0"),
                    new FieldSpec("whatsappAutoReturnToAppV62","العودة إلى التطبيق بعد فتح واتساب (دعم الهاتف فقط)","bool","1"),
                    new FieldSpec("whatsappReturnDelayMsV62","تأخير العودة بالمللي ثانية","integer","700"),
                    new FieldSpec("whatsappPdfReturnDelayMsV70","تأخير العودة بعد PDF بالمللي ثانية","integer","2000"),
                    new FieldSpec("whatsappPreferredPackageV62","نسخة واتساب المفضلة","select","auto",false,new[]{"auto","com.whatsapp","com.whatsapp.w4b"}),
                    new FieldSpec("whatsappAutoSendSaleInvoiceV62","إرسال فاتورة البيع تلقائياً (عند دعم قناة الإرسال)","bool","0"),
                    new FieldSpec("whatsappSaleInvoiceOnlyCreditV62","الإرسال التلقائي للفواتير الآجلة فقط","bool","0"),
                    new FieldSpec("whatsappSaleFormatV69","صيغة فاتورة البيع","select","text",false,new[]{"text","pdf"}),
                    new FieldSpec("whatsappSaleInvoiceTemplateV62","قالب رسالة فاتورة البيع","multiline"),
                    new FieldSpec("whatsappAutoSendPaymentReceiptV62","إرسال سند القبض تلقائياً (عند دعم قناة الإرسال)","bool","0"),
                    new FieldSpec("whatsappReceiptFormatV69","صيغة سند القبض","select","text",false,new[]{"text","pdf"}),
                    new FieldSpec("whatsappPaymentReceiptTemplateV62","قالب رسالة سند القبض","multiline"),
                    new FieldSpec("whatsappAutoSendPurchasePdfToSupplierV69","إرسال PDF المشتريات للمورد تلقائياً","bool","0"),
                    new FieldSpec("whatsappPurchaseTemplateV69","قالب رسالة فاتورة الشراء للمورد","multiline"),
                    new FieldSpec("whatsappAutoSendServiceReadyV60","إشعار جاهزية طلب الصيانة","bool","1"),
                    new FieldSpec("whatsappServiceReadyTemplateV62","قالب رسالة جاهزية الصيانة","multiline"),
                    new FieldSpec("whatsappWelcomeEnabledV60","رسالة ترحيب للعملاء الجدد","bool","0"),
                    new FieldSpec("whatsappWelcomeTemplateV60","قالب ترحيب العميل","multiline"),
                    new FieldSpec("whatsappSupplierWelcomeEnabledV70","رسالة ترحيب للمورد الجديد","bool","0"),
                    new FieldSpec("whatsappSupplierWelcomeTemplateV70","قالب ترحيب المورد","multiline"),
                    new FieldSpec("whatsappCreditLimitAlertEnabledV60","تنبيه تجاوز سقف الدين","bool","0"),
                    new FieldSpec("whatsappCreditLimitTemplateV60","قالب تنبيه سقف الدين","multiline"),
                    new FieldSpec("whatsappCreditLimitReAlertOnIncreaseV62","إعادة التنبيه عند زيادة الدين بعد التجاوز","bool","1"),
                    new FieldSpec("whatsappDebtReminderScheduleV60","جدولة تذكير الديون","select","disabled",false,new[]{"disabled","daily","weekly","specific_date"}),
                    new FieldSpec("whatsappDebtReminderSpecificDateV60","تاريخ تذكير الدين المحدد","text",""),
                    new FieldSpec("whatsappDebtReminderWeekdayV60","يوم تذكير الديون (0-6)","integer","5"),
                    new FieldSpec("whatsappDebtReminderTemplateV60","قالب تذكير الديون","multiline"),
                    new FieldSpec("whatsappDailyClosingOwnerEnabledV70","إرسال ملخص الإغلاق اليومي للمالك (دعم الهاتف فقط)","bool","0"),
                    new FieldSpec("whatsappDailyClosingOwnerTemplateV70","قالب ملخص الإغلاق اليومي","multiline"),
                    new FieldSpec("whatsappSupplierPaymentTemplateV70","قالب إشعار سداد المورد","multiline"),
                    new FieldSpec("whatsappSignatureV70","توقيع رسائل واتساب","multiline"),
                    new FieldSpec("whatsappCountryCode","رمز الدولة الافتراضي","text","967"),
                    new FieldSpec("whatsappDebtAlertTemplate","قالب رسالة كشف الحساب","multiline") };
                case "ai_assistant": return new List<FieldSpec> {
                    new FieldSpec("aiEnabled","تفعيل المساعد الذكي","bool","0"),
                    new FieldSpec("aiProvider","مزود الذكاء الاصطناعي","select","gemini",false,new[]{"gemini","openrouter","groq"}),
                    new FieldSpec("geminiApiKey","مفتاح API للمزود المحدد (يحفظ محلياً مشفراً)","secret","",true),
                    new FieldSpec("aiModel","اسم النموذج (اختياري، يكتشف تلقائياً عند تركه فارغاً)"),
                    new FieldSpec("aiAnalysisLevel","مستوى التحليل","select","daily",false,new[]{"daily","expense_anomaly","inventory_forecast"}),
                    new FieldSpec("aiConfirmRequired","طلب تأكيد قبل تنفيذ إجراءات المساعد","bool","0"),
                    new FieldSpec("aiWhatsappSendWithoutConfirmation","السماح بإرسال واتساب دون تأكيد (خيار متوافق، غير منفذ تلقائياً على Windows)","bool","0"),
                    new FieldSpec("aiMemoryEnabled","تفعيل ذاكرة المساعد","bool","1"),
                    new FieldSpec("aiVoiceEnabled","تفعيل ميزات الصوت (دعم الهاتف فقط)","bool","1") };
                case "security": return new List<FieldSpec> {
                    new FieldSpec("pinEnabled","حالة حماية PIN","info","غير مفعل",true),
                    new FieldSpec("autoLockOnStart","القفل عند بدء التشغيل","bool","0",true),
                    new FieldSpec("autoLockMinutes","القفل بعد مدة خمول بالدقائق (0 = أبداً)","integer","0",true),
                    new FieldSpec("pinRequiredForSensitiveActions","طلب PIN للعمليات الحساسة","bool","1",true),
                    new FieldSpec("deviceId","بصمة الجهاز (للقراءة فقط)","info","تُعرض من مركز المعلومات",true) };
                case "devices": return new List<FieldSpec> {
                    new FieldSpec("devicesInfo", "إدارة الأجهزة المتصلة", "info", "تعرض هذه الصفحة الأجهزة المسجلة في الغرفة السحابية وحالة اتصالها وآخر ظهور. المالك يستطيع طرد الأجهزة الأخرى، والمستخدم الفرعي يستطيع إلغاء تسجيل جهازه الحالي فقط."),
                    new FieldSpec("devicesHint", "ملاحظة الأمان", "info", "لا تظهر أدوات الطرد في الوضع المحلي، ولا يمكن للمستخدم الفرعي إنهاء جلسة جهاز آخر.") };
                case "users": return new List<FieldSpec> {
                    new FieldSpec("usersInfo","إدارة المستخدمين","info","إدارة الحسابات الفرعية والصلاحيات التفصيلية الـ56 من شاشة إدارة المستخدمين في Windows.") };
                case "archive": return new List<FieldSpec> {
                    new FieldSpec("archiveInfo","الأرشيف واستعادة المحذوفات","info","تتم إدارة السجلات المؤرشفة من الأرشيف المركزي مع الحفاظ على الروابط والقيود التابعة. افتح الأرشيف لعرض السجلات والبحث فيها واستعادتها وفق الصلاحيات المتاحة.") };
                case "system":
                    if (_backupOnlySystemUser) return new List<FieldSpec> {
                        new FieldSpec("backupOnlySystemInfo","صلاحيات إدارة النظام","info","حسابك مخوّل بإدارة النسخ الاحتياطية فقط. إعدادات العملة والضريبة والمخزون والمزامنة وإدارة الأجهزة والمخازن محجوبة عن هذا الدور.") };
                    return new List<FieldSpec> {
                    new FieldSpec("currency","العملة الافتراضية","currency_lookup","ر.ي"),
                    new FieldSpec("customCurrencies","إدارة العملات المتاحة","collection_currencies"),
                    new FieldSpec("decimals","الخانات العشرية","integer","0"),
                    new FieldSpec("taxEnabled","تفعيل الضريبة","bool","0"), new FieldSpec("taxName","اسم الضريبة","text","ضريبة القيمة المضافة"),
                    new FieldSpec("taxRate","نسبة الضريبة %","number","5"), new FieldSpec("taxIncluded","الأسعار شاملة الضريبة","bool","0"),
                    new FieldSpec("allowNegativeStock","السماح بالبيع بالمخزون السالب","bool","0"),
                    new FieldSpec("profitMethod","طريقة احتساب تكلفة البضاعة","select","weighted_average",false,new[]{"weighted_average","last_purchase"}),
                    new FieldSpec("autoSyncEnabled","تفعيل المزامنة التلقائية","bool","1"),
                    new FieldSpec("autoSyncMinutes","الفاصل بين المزامنات بالدقائق","integer","5"),
                    new FieldSpec("syncAttachments","مزامنة الصور والمرفقات","bool","0"),
                    new FieldSpec("syncInfo","الأجهزة والمخازن والمزامنة","info","تُدار أجهزة الحساب والمخازن من أدوات النظام المخصصة، وتظهر حالة الاتصال وطابور التغييرات في مركز الحالة.") };
                case "smart_recap": return new List<FieldSpec> {
                    new FieldSpec("smartRecapEnabled","تفعيل الملخص الذكي","bool","1"),
                    new FieldSpec("smartRecapWeeklyEnabled","إظهار ملخص أسبوعي","bool","1"),
                    new FieldSpec("smartRecapWeekEndDay","يوم نهاية الأسبوع","select","FRIDAY",false,new[]{"FRIDAY","SATURDAY","SUNDAY"}),
                    new FieldSpec("smartRecapMonthlyEnabled","إظهار ملخص شهري","bool","1"),
                    new FieldSpec("smartRecapShowDashboardBanner","إظهار إشعار في لوحة التحكم","bool","1"),
                    new FieldSpec("smartRecapNotifyEnabled","إشعار نهاية اليوم","bool","1") };
                case "developer": return new List<FieldSpec> {
                    new FieldSpec("developerInfo","معلومات التشخيص","info","يُعرض مسار قاعدة البيانات وسجل الأخطاء وطابور المزامنة من مركز المعلومات. يلزم بناء Windows الفعلي للتحقق من سلامة التجميع."),
                    new FieldSpec("deviceId","معرف الجهاز","info","يُعرض من شاشة مركز المعلومات",true),
                    new FieldSpec("localDatabasePath","مسار قاعدة البيانات","info",@"%LocalAppData%\RashidiAccountant\rashidi.db",true) };
                default: return new List<FieldSpec>();
            }
        }
        public void LoadSection(string section, bool forceReload = false)
        {
            _buildingSection = true;
            try
            {
            if (!forceReload && _isDirty && IsSectionAllowed(section) && String.Equals(_section, section, StringComparison.Ordinal)) return;
            if (!_canAccessSettings && !IsSectionAllowed(section))
            {
                _section = "account_profile";
                txtSettingsPageTitle.Text = "الإعدادات محمية";
                txtSettingsSectionDescription.Text = "لا تملك صلاحية الوصول إلى إعدادات التطبيق. اطلب من مالك المتجر منحك صلاحية الدخول إلى الإعدادات.";
                _fields.Clear(); _editedCollections.Clear(); sectionFieldsHost.Children.Clear();
                sectionFieldsHost.Children.Add(new Border { Background = Brush(DarkTheme ? "#26364A" : "#FFF7E6"), BorderBrush = Brush("#D6A22A"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(22), Child = new TextBlock { Text = "لا تملك صلاحية الوصول إلى الإعدادات", FontSize = 16, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, Foreground = Brush(DarkTheme ? "#F8FAFC" : "#6B4E0A"), TextAlignment = TextAlignment.Center } });
                UpdateNavigationSelection();
                btnEditAccountProfile.Visibility = Visibility.Collapsed; btnManageUsers.Visibility = Visibility.Collapsed;
                btnOpenDevices.Visibility = Visibility.Collapsed; btnManageArchive.Visibility = Visibility.Collapsed; btnManagePin.Visibility = Visibility.Collapsed;
                btnBackup.Visibility = Visibility.Collapsed; btnRestore.Visibility = Visibility.Collapsed;
                btnRunDiagnostics.Visibility = Visibility.Collapsed; btnSystemTools.Visibility = Visibility.Collapsed; btnSystemDevices.Visibility = Visibility.Collapsed; if (btnManageArchive != null) btnManageArchive.Visibility = Visibility.Collapsed;
                if (btnSaveSection != null) btnSaveSection.IsEnabled = false;
                txtSettingsStatus.Text = String.Empty; _isDirty = false; return;
            }
            if (section == "invoice_defaults" || section == "inventory" || section == "sync") section = "system";
            if (!String.IsNullOrWhiteSpace(section) && _titles.ContainsKey(section))
            {
                if (!IsSectionAllowed(section))
                {
                    _section = section;
                    txtSettingsPageTitle.Text = "قسم محمي بالصلاحيات";
                    txtSettingsSectionDescription.Text = "لا يملك هذا الحساب الصلاحية اللازمة لفتح هذا القسم. اطلب من مالك المتجر مراجعة صلاحيات المستخدم.";
                    _fields.Clear(); _editedCollections.Clear(); sectionFieldsHost.Children.Clear();
                    sectionFieldsHost.Children.Add(new Border
                    {
                        Background = Brush(DarkTheme ? "#26364A" : "#FFF7E6"),
                        BorderBrush = Brush("#D6A22A"), BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(12), Padding = new Thickness(22),
                        Child = new TextBlock
                        {
                            Text = "لا تملك صلاحية الوصول إلى هذا القسم",
                            FontSize = 16, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap,
                            Foreground = Brush(DarkTheme ? "#F8FAFC" : "#6B4E0A"), TextAlignment = TextAlignment.Center
                        }
                    });
                    btnEditAccountProfile.Visibility = Visibility.Collapsed; btnManageUsers.Visibility = Visibility.Collapsed;
                    btnOpenDevices.Visibility = Visibility.Collapsed; btnManageArchive.Visibility = Visibility.Collapsed; btnManagePin.Visibility = Visibility.Collapsed;
                    btnBackup.Visibility = Visibility.Collapsed; btnRestore.Visibility = Visibility.Collapsed;
                    btnRunDiagnostics.Visibility = Visibility.Collapsed; btnSystemTools.Visibility = Visibility.Collapsed; btnSystemDevices.Visibility = Visibility.Collapsed;
                    if (btnSaveSection != null) btnSaveSection.IsEnabled = false;
                    SetStatus("تم حجب هذا القسم وفق صلاحيات الحساب.");
                    UpdateNavigationSelection();
                    _isDirty = false;
                    return;
                }
                if (!String.Equals(_section, section, StringComparison.Ordinal)) _editedCollections.Clear();
                _section = section;
            }
            txtSettingsPageTitle.Text = _titles.ContainsKey(_section) ? _titles[_section] : _section;
            txtSettingsSectionDescription.Text = SectionDescription(_section);
            _fields.Clear(); sectionFieldsHost.Children.Clear();
            foreach (var spec in CurrentSpecs())
            {
                FrameworkElement control;
                var value = Value(spec);
                if (spec.Kind == "bool")
                    control = new CheckBox { Content = spec.Label, IsChecked = value == "1", Margin = new Thickness(2, 2, 2, 2), MinHeight = 34, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalContentAlignment = VerticalAlignment.Center };
                else if (spec.Kind == "select")
                {
                    var combo = new ComboBox { MinHeight = 38, HorizontalAlignment = HorizontalAlignment.Stretch, DisplayMemberPath = "Content" };
                    foreach (var option in spec.Options)
                        combo.Items.Add(new ComboBoxItem { Content = DisplayOption(spec.Key, option), Tag = option });
                    foreach (ComboBoxItem item in combo.Items)
                        if (String.Equals(Convert.ToString(item.Tag, CultureInfo.InvariantCulture), value, StringComparison.Ordinal)) { combo.SelectedItem = item; break; }
                    if (combo.SelectedIndex < 0 && combo.Items.Count > 0) combo.SelectedIndex = 0;
                    control = combo;
                }
                else if (spec.Kind == "cashbox_lookup") control = BuildLookupCombo(_cashboxOptions, value, "لا يوجد حساب نقدي متاح");
                else if (spec.Kind == "warehouse_lookup") control = BuildLookupCombo(_warehouseOptions, value, "لا يوجد مخزن متاح");
                else if (spec.Kind == "currency_lookup") control = BuildCurrencyCombo(value);
                else if (spec.Kind.StartsWith("collection_", StringComparison.Ordinal))
                {
                    var existing = _editedCollections.ContainsKey(spec.Key) ? _editedCollections[spec.Key] : _store[spec.Key] as JArray;
                    var count = existing == null ? 0 : existing.Count;
                    var button = new Button { Content = "إدارة العناصر (" + count.ToString(CultureInfo.InvariantCulture) + ")", MinHeight = 40, Padding = new Thickness(12, 7, 12, 7), HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brush("#E0F2FE"), Foreground = Brush("#0C4A6E"), FontWeight = FontWeights.Bold, Tag = spec.Key };
                    button.Click += EditCollection_Click; control = button;
                }
                else if (spec.Kind == "info")
                    control = new TextBlock { Text = String.IsNullOrWhiteSpace(value) ? spec.DefaultValue : value, TextWrapping = TextWrapping.Wrap, Foreground = Brush(DarkTheme ? "#CBD5E1" : "#475569"), FontSize = 12, Padding = new Thickness(11), Background = Brush(DarkTheme ? "#17263A" : "#F1F6FC") };
                else if (spec.Kind == "secret")
                    control = new PasswordBox { Password = value, MinHeight = 38, HorizontalAlignment = HorizontalAlignment.Stretch };
                else
                    control = new TextBox { Text = value, AcceptsReturn = spec.Kind == "multiline" || spec.Kind == "list", TextWrapping = spec.Kind == "multiline" || spec.Kind == "list" ? TextWrapping.Wrap : TextWrapping.NoWrap,
                        MinHeight = spec.Kind == "multiline" || spec.Kind == "list" ? 82 : 38, MaxHeight = spec.Kind == "multiline" || spec.Kind == "list" ? 150 : Double.PositiveInfinity,
                        VerticalScrollBarVisibility = spec.Kind == "multiline" || spec.Kind == "list" ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center };

                AttachDirtyTracking(control);
                var card = new Border { Background = DarkTheme ? Brush(spec.Kind == "bool" ? "#24314F" : "#1B2742") : Brush(spec.Kind == "bool" ? "#FFF8E1" : "#FFFFFF"), BorderBrush = Brush(DarkTheme ? "#334155" : (spec.Kind == "bool" ? "#EEC643" : "#EDE4CC")), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(13), Padding = new Thickness(12, 9, 12, 10), Margin = new Thickness(0, 0, 0, 7) };
                if (spec.Kind == "bool" || spec.Kind == "info") card.Child = control;
                else
                {
                    var fieldStack = new StackPanel();
                    fieldStack.Children.Add(new TextBlock { Text = spec.Label, FontWeight = FontWeights.SemiBold, Foreground = Brush(DarkTheme ? "#F1F5F9" : "#4A3708"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(1, 0, 1, 1) });
                    fieldStack.Children.Add(control);
                    card.Child = fieldStack;
                }
                sectionFieldsHost.Children.Add(card);
                if (spec.Kind != "info" && !spec.Kind.StartsWith("collection_", StringComparison.Ordinal)) _fields[spec.Key] = control;
            }
            UpdateNavigationSelection();
            ApplySectionTheme();
            if (_section == "personal") AddLogoControls();
            btnEditAccountProfile.Visibility = _section == "account_profile" ? Visibility.Visible : Visibility.Collapsed;
            btnManageUsers.Visibility = _section == "users" && _isAdmin ? Visibility.Visible : Visibility.Collapsed;
            btnOpenDevices.Visibility = _section == "devices" ? Visibility.Visible : Visibility.Collapsed;
            btnManageArchive.Visibility = _section == "archive" && _canManageTrashArchive ? Visibility.Visible : Visibility.Collapsed;
            btnManagePin.Visibility = _section == "security" ? Visibility.Visible : Visibility.Collapsed;
            btnBackup.Visibility = _section == "system" && (_isAdmin || _canManageBackups) ? Visibility.Visible : Visibility.Collapsed;
            btnRestore.Visibility = _section == "system" && _canManageBackups ? Visibility.Visible : Visibility.Collapsed;
            if (btnSaveSection != null) btnSaveSection.IsEnabled = IsSectionAllowed(_section);
            btnRunDiagnostics.Visibility = _section == "developer" ? Visibility.Visible : Visibility.Collapsed;
            btnSystemTools.Visibility = _section == "system" && _isAdmin ? Visibility.Visible : Visibility.Collapsed;
            btnSystemDevices.Visibility = _section == "system" && _isAdmin ? Visibility.Visible : Visibility.Collapsed;
            txtSettingsStatus.Text = "";
            _isDirty = false;
            AnimateSectionEntry();
            SectionSelected?.Invoke(_section);
            }
            finally { _buildingSection = false; }
        }
        private void AnimateSectionEntry()
        {
            // Small 150ms fade/slide keeps settings navigation smooth without delaying input.
            if (!IsLoaded || sectionFieldsHost == null) return;
            try
            {
                var slide = sectionFieldsHost.RenderTransform as TranslateTransform;
                if (slide == null) { slide = new TranslateTransform(); sectionFieldsHost.RenderTransform = slide; }
                sectionFieldsHost.BeginAnimation(UIElement.OpacityProperty,
                    new DoubleAnimation(0.35d, 1d, TimeSpan.FromMilliseconds(150))
                    { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
                slide.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(7d, 0d, TimeSpan.FromMilliseconds(160))
                    { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Settings visual transition: " + ex); /* A visual transition must never block opening or saving a section. */ }
        }
        private void EditCollection_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button; if (button == null || button.Tag == null) return;
            var key = Convert.ToString(button.Tag, CultureInfo.InvariantCulture);
            string schema;
            string title;
            JArray source = _editedCollections.ContainsKey(key) ? _editedCollections[key] : (_store[key] as JArray);
            if (key == "dailyClosingCustomFields") { schema = "daily_closing_fields"; title = "إدارة الحقول المخصصة للإغلاق اليومي"; }
            else if (key == "productCategories") { schema = "product_categories"; title = "إدارة فئات المنتجات"; }
            else if (key == "customCurrencies") { schema = "currencies"; title = "إدارة العملات المتاحة"; }
            else { schema = "service_types"; title = "إدارة أنواع خدمات البرمجة والصيانة"; }
            if (source == null)
            {
                if (key == "productCategories") source = new JArray("قرطاسية ومكتبية", "إكسسوارات جوالات", "طاقة وبطاريات", "كابلات وشواحن", "سماعات", "أجهزة هواتف ناطقة");
                else if (key == "customCurrencies") source = new JArray("ر.ي", "ر.س", "$", "د.إ");
                else if (key == "customServiceTypes") source = new JArray(
                    new JObject { ["id"] = "SRVTYPE-1", ["name"] = "برمجة كاملة وسوفتوير", ["defaultPrice"] = 1500d },
                    new JObject { ["id"] = "SRVTYPE-2", ["name"] = "تخطي حساب جوجل FRP", ["defaultPrice"] = 2000d },
                    new JObject { ["id"] = "SRVTYPE-3", ["name"] = "فك شفرة وتعريب", ["defaultPrice"] = 1500d },
                    new JObject { ["id"] = "SRVTYPE-4", ["name"] = "تغيير شاشة / صيانة", ["defaultPrice"] = 3000d });
                else source = new JArray();
            }
            var editor = new Rashidi.Accountant.Windows.Views.SettingsCollectionEditorWindow(title, schema, (JArray)source.DeepClone()) { Owner = Window.GetWindow(this) };
            if (editor.ShowDialog() != true || editor.Result == null) return;
            var unsavedValues = new Dictionary<string, string>(StringComparer.Ordinal);
            var currentSpecs = CurrentSpecs().ToDictionary(x => x.Key, x => x, StringComparer.Ordinal);
            foreach (var pair in _fields)
            {
                FieldSpec fieldSpec;
                if (currentSpecs.TryGetValue(pair.Key, out fieldSpec))
                    unsavedValues[pair.Key] = ReadControl(pair.Value, fieldSpec);
            }
            _editedCollections[key] = (JArray)editor.Result.DeepClone();
            LoadSection(_section, true);
            var refreshedSpecs = CurrentSpecs().ToDictionary(x => x.Key, x => x, StringComparer.Ordinal);
            foreach (var pair in unsavedValues)
            {
                FrameworkElement control;
                FieldSpec fieldSpec;
                if (_fields.TryGetValue(pair.Key, out control) && refreshedSpecs.TryGetValue(pair.Key, out fieldSpec))
                    ApplyControlValue(control, fieldSpec, pair.Value);
            }
            MarkDirty();
            SetStatus("تم تحديث القائمة مؤقتاً. احفظ القسم لتثبيت التغييرات.");
        }

        private void AddLogoControls()
        {
            var panel = new StackPanel { Margin = new Thickness(0, 12, 0, 12) };
            panel.Children.Add(new TextBlock { Text = "شعار المحل المستخدم في الفواتير وملفات PDF", FontWeight = FontWeights.Bold, Foreground = Brush(DarkTheme ? "#F1F5F9" : "#243B53"), Margin = new Thickness(0, 3, 0, 8) });
            _logoPreview = new Image { Width = 180, Height = 90, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 8) };
            _logoPreview.Source = DecodeLogo(_logoDataUrl);
            panel.Children.Add(_logoPreview);
            var buttons = new WrapPanel();
            buttons.Children.Add(new Button { Content = "اختيار شعار PNG / JPG", Background = Brush("#F2B544"), Foreground = Brush("#142B45"), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 2, 6, 2) });
            buttons.Children.Add(new Button { Content = "إزالة الشعار", Background = Brush(DarkTheme ? "#475569" : "#E2E8F0"), Foreground = Brush(DarkTheme ? "#F8FAFC" : "#142B45"), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 2, 6, 2) });
            var choose = buttons.Children[0] as Button; choose.Click += ChooseLogo_Click;
            var remove = buttons.Children[1] as Button; remove.Click += RemoveLogo_Click;
            panel.Children.Add(buttons);
            panel.Children.Add(new TextBlock { Text = "سيتم ضغط الشعار وتصغير عرضه إلى 300 بكسل كحد أقصى قبل حفظه داخل بيانات المتجر.", Foreground = Brush(DarkTheme ? "#CBD5E1" : "#64748B"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) });
            sectionFieldsHost.Children.Add(panel);
        }
        private void ChooseLogo_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Filter = "صور الشعار|*.png;*.jpg;*.jpeg|PNG|*.png|JPEG|*.jpg;*.jpeg", CheckFileExists = true, Multiselect = false };
            if (dialog.ShowDialog() != true) return;
            try
            {
                BitmapImage source = new BitmapImage();
                using (var stream = new FileStream(dialog.FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    source.BeginInit(); source.CacheOption = BitmapCacheOption.OnLoad; source.StreamSource = stream; source.EndInit(); source.Freeze();
                }
                var scale = source.PixelWidth > 300 ? 300d / source.PixelWidth : 1d;
                BitmapSource output = scale < 1d ? (BitmapSource)new TransformedBitmap(source, new ScaleTransform(scale, scale)) : source;
                var encoder = new JpegBitmapEncoder { QualityLevel = 82 }; encoder.Frames.Add(BitmapFrame.Create(output));
                using (var buffer = new MemoryStream())
                {
                    encoder.Save(buffer);
                    _logoDataUrl = "data:image/jpeg;base64," + Convert.ToBase64String(buffer.ToArray());
                }
                _logoChanged = true; MarkDirty(); if (_logoPreview != null) _logoPreview.Source = DecodeLogo(_logoDataUrl);
            }
            catch (Exception ex) { Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("قراءة شعار المتجر", ex, "تعذر قراءة ملف الشعار. اختر صورة PNG أو JPG صالحة."); SetStatus("تعذر قراءة ملف الشعار. اختر صورة PNG أو JPG صالحة."); }
        }
        private void RemoveLogo_Click(object sender, RoutedEventArgs e)
        {
            _logoDataUrl = String.Empty; _logoChanged = true; MarkDirty(); if (_logoPreview != null) _logoPreview.Source = null;
        }
        private static BitmapSource DecodeLogo(string dataUrl)
        {
            if (String.IsNullOrWhiteSpace(dataUrl) || !dataUrl.Contains("base64,")) return null;
            try
            {
                var encoded = dataUrl.Substring(dataUrl.IndexOf("base64,", StringComparison.Ordinal) + 7);
                var bytes = Convert.FromBase64String(encoded);
                BitmapImage image = new BitmapImage(); using (var stream = new MemoryStream(bytes))
                { image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream; image.EndInit(); image.Freeze(); }
                return image;
            }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Settings logo decode: " + ex); return null; }
        }

        private void Section_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button; if (button == null || button.Tag == null) return;
            var target = button.Tag.ToString();
            if (String.Equals(target, _section, StringComparison.Ordinal)) return;
            if (!ConfirmPendingChangesForNavigation()) return;
            LoadSection(target);
        }
        private void AttachDirtyTracking(FrameworkElement control)
        {
            var text = control as TextBox; if (text != null) { text.TextChanged += SettingChanged; return; }
            var combo = control as ComboBox; if (combo != null) { combo.SelectionChanged += SettingChanged; return; }
            var check = control as CheckBox;
            if (check != null) { check.Checked += SettingChanged; check.Unchecked += SettingChanged; return; }
            var password = control as PasswordBox; if (password != null) password.PasswordChanged += SettingChanged;
        }
        private void SettingChanged(object sender, RoutedEventArgs e) { if (!_buildingSection) MarkDirty(); }
        private void MarkDirty()
        {
            if (_buildingSection) return;
            _isDirty = true;
            if (txtSettingsStatus != null) SetStatus("توجد تغييرات غير محفوظة في هذا القسم.");
        }
        private bool RequestSave()
        {
            if (SaveRequestCallback != null) return SaveRequestCallback();
            SaveRequested?.Invoke(this, EventArgs.Empty);
            return !_isDirty;
        }
        public void AcceptSavedSnapshot(JObject store)
        {
            if (store != null) _store = (JObject)store.DeepClone();
            _editedCollections.Clear(); _logoChanged = false; _isDirty = false;
        }
        private void DiscardPendingChanges()
        {
            _editedCollections.Clear();
            _logoChanged = false;
            _logoDataUrl = _store["logoDataUrl"] == null ? String.Empty : _store["logoDataUrl"].ToString();
            _isDirty = false;
        }
        private static System.Windows.Media.SolidColorBrush Brush(string value)
        {
            var key = (value ?? "#000000").Trim();
            lock (BrushCacheLock)
            {
                SolidColorBrush cached;
                if (BrushCache.TryGetValue(key, out cached)) return cached;
                var brush = (SolidColorBrush)new System.Windows.Media.BrushConverter().ConvertFromString(key);
                if (brush.CanFreeze) brush.Freeze();
                BrushCache[key] = brush;
                return brush;
            }
        }
        private ComboBox BuildCurrencyCombo(string selectedCurrency)
        {
            var values = (_editedCollections.ContainsKey("customCurrencies") ? _editedCollections["customCurrencies"] : _store["customCurrencies"] as JArray)
                ?? new JArray("ر.ي", "ر.س", "$", "د.إ");
            var combo = new ComboBox { MinHeight = 38, HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var token in values.Where(x => x != null && !String.IsNullOrWhiteSpace(x.ToString())).GroupBy(x => x.ToString(), StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
                combo.Items.Add(new ComboBoxItem { Content = token.ToString(), Tag = token.ToString() });
            if (!String.IsNullOrWhiteSpace(selectedCurrency) && !values.Any(x => String.Equals(x.ToString(), selectedCurrency, StringComparison.OrdinalIgnoreCase)))
                combo.Items.Add(new ComboBoxItem { Content = selectedCurrency + " (عملة محفوظة غير موجودة بالقائمة)", Tag = selectedCurrency });
            foreach (ComboBoxItem item in combo.Items)
                if (String.Equals(Convert.ToString(item.Tag, CultureInfo.InvariantCulture), selectedCurrency, StringComparison.OrdinalIgnoreCase)) { combo.SelectedItem = item; break; }
            if (combo.SelectedIndex < 0 && combo.Items.Count > 0) combo.SelectedIndex = 0;
            return combo;
        }

        private ComboBox BuildLookupCombo(IEnumerable<KeyValuePair<string, string>> options, string selectedId, string emptyLabel)
        {
            var combo = new ComboBox { MinHeight = 38, HorizontalAlignment = HorizontalAlignment.Stretch, DisplayMemberPath = "Content" };
            var values = (options ?? Enumerable.Empty<KeyValuePair<string, string>>()).ToList();
            foreach (var item in values)
                combo.Items.Add(new ComboBoxItem { Content = String.IsNullOrWhiteSpace(item.Value) ? item.Key : item.Value + "  •  " + item.Key, Tag = item.Key });
            if (!String.IsNullOrWhiteSpace(selectedId) && !values.Any(x => String.Equals(x.Key, selectedId, StringComparison.Ordinal)))
                combo.Items.Add(new ComboBoxItem { Content = selectedId + "  •  (القيمة الحالية غير موجودة في القائمة)", Tag = selectedId });
            if (combo.Items.Count == 0) combo.Items.Add(new ComboBoxItem { Content = emptyLabel, Tag = selectedId });
            foreach (ComboBoxItem item in combo.Items)
                if (String.Equals(Convert.ToString(item.Tag, CultureInfo.InvariantCulture), selectedId, StringComparison.Ordinal)) { combo.SelectedItem = item; break; }
            if (combo.SelectedIndex < 0 && combo.Items.Count > 0) combo.SelectedIndex = 0;
            return combo;
        }
        private static string SectionDescription(string section)
        {
            switch (section)
            {
                case "account_profile": return "بيانات حساب الدخول الحالي وتغيير اسم العرض وكلمة المرور. هذه البيانات منفصلة عن اسم المحل.";
                case "personal": return "اسم المنشأة والمالك ووسائل التواصل والشعار المستخدم في الفواتير وملفات PDF.";
                case "language": return "اللغة وثيم التطبيق والألوان والوضع الليلي وحجم الخط وكثافة الواجهة.";
                case "categories_and_services": return "إدارة فئات المنتجات وأنواع خدمات البرمجة والصيانة مع أسعارها الافتراضية.";
                case "daily_closing_settings": return "الحقول التي تظهر في الإغلاق اليومي وسياسة إظهار القيم الصفرية وموعد إتاحة الإغلاق السنوي.";
                case "printing": return "ترقيم الفواتير والكميات الافتراضية وحساب القبض والمخزن والتذييل والشعار والتوقيعات وإعدادات PDF.";
                case "notifications": return "حد المخزون وتنبيهات سقف الدين وأصوات التنبيه وإعدادات الإشعارات التي يدعمها Windows.";
                case "whatsapp": return "إعدادات وقوالب واتساب المشتركة مع Android. خيارات العودة التلقائية وحزم الهاتف لا تعمل من سطح مكتب Windows.";
                case "ai_assistant": return "يدعم Gemini وOpenRouter وGroq عبر اتصال HTTPS. أدخل اسم النموذج المطابق للمزود. عند التفعيل يُرسل سؤالك وملخص التحليل المحلي إلى المزود الخارجي؛ لا تُرسل المفتاح ضمن سجل المحادثة.";
                case "security": return "قفل التطبيق ورمز PIN ومهلة الخمول وحماية الإجراءات الحساسة.";
                case "users": return "إدارة الحسابات الفرعية والصلاحيات التفصيلية الست والخمسين المطابقة لمرجع Android.";
                case "devices": return "الأجهزة المسجلة في الغرفة السحابية، حالة الاتصال وآخر ظهور، مع صلاحيات الطرد أو إلغاء تسجيل الجهاز وفق نوع الحساب.";
                case "archive": return "استعادة السجلات المؤرشفة والمحذوفة من أقسامها مع الحفاظ على الروابط المحاسبية.";
                case "system": return "العملات والضريبة والمخزون وتكلفة البضاعة والمزامنة والنسخ الاحتياطي وإدارة الأجهزة والمخازن.";
                case "smart_recap": return "الملخصات الأسبوعية والشهرية وتوقيت نهاية الأسبوع وإشعارات الملخص.";
                default: return "معلومات تشخيصية عن قاعدة البيانات والجهاز وحالة التطبيق والدعم الفني.";
            }
        }
        private void UpdateNavigationSelection()
        {
            var query = txtSettingsSearch == null ? String.Empty : (txtSettingsSearch.Text ?? String.Empty).Trim();
            foreach (var button in settingsNavigation.Children.OfType<Button>())
            {
                var key = Convert.ToString(button.Tag, CultureInfo.InvariantCulture) ?? String.Empty;
                var label = Convert.ToString(button.Content, CultureInfo.InvariantCulture) ?? String.Empty;
                var title = _titles.ContainsKey(key) ? _titles[key] : String.Empty;
                var description = SectionDescription(key);
                var matches = String.IsNullOrWhiteSpace(query) || label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || description.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                button.Visibility = IsSectionAllowed(key) && matches ? Visibility.Visible : Visibility.Collapsed;
                var active = String.Equals(key, _section, StringComparison.Ordinal);
                button.Background = active ? Brush(DarkTheme ? "#33415F" : "#FFF3C4") : Brush("#00FFFFFF");
                button.Foreground = active ? Brush(DarkTheme ? "#FFD54F" : "#090F1D") : Brush(DarkTheme ? "#CBD5E1" : "#475569");
                button.BorderBrush = active ? Brush("#EEC643") : Brush("#00FFFFFF");
                button.BorderThickness = new Thickness(1);
                button.FontWeight = active ? FontWeights.Bold : FontWeights.SemiBold;
            }
            var children = settingsNavigation.Children;
            for (var index = 0; index < children.Count; index++)
            {
                var heading = children[index] as TextBlock;
                if (heading == null) continue;
                var hasVisibleItem = false;
                for (var next = index + 1; next < children.Count && !(children[next] is TextBlock); next++)
                {
                    var nextButton = children[next] as Button;
                    if (nextButton != null && nextButton.Visibility == Visibility.Visible) { hasVisibleItem = true; break; }
                }
                heading.Visibility = hasVisibleItem ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        private void SearchSettings_TextChanged(object sender, TextChangedEventArgs e)
        {
            _settingsSearchDebounce.Stop();
            _settingsSearchDebounce.Tick -= SettingsSearchDebounce_Tick;
            _settingsSearchDebounce.Tick += SettingsSearchDebounce_Tick;
            _settingsSearchDebounce.Start();
        }
        private void SettingsSearchDebounce_Tick(object sender, EventArgs e)
        {
            _settingsSearchDebounce.Stop();
            UpdateNavigationSelection();
        }
        private void ApplySectionTheme()
        {
            if (sectionFieldsHost == null) return;
            var dark = DarkTheme;
            foreach (var card in sectionFieldsHost.Children.OfType<Border>())
            {
                card.Background = Brush(dark ? (card.Child is CheckBox ? "#24314F" : "#1B2742") :
                    (card.Child is CheckBox ? "#FFF8E1" : "#FFFFFF"));
                card.BorderBrush = Brush(dark ? "#334155" : (card.Child is CheckBox ? "#EEC643" : "#EDE4CC"));
                var check = card.Child as CheckBox;
                if (check != null) check.Foreground = Brush(dark ? "#F8FAFC" : "#1F2937");
                var stack = card.Child as StackPanel;
                if (stack != null)
                    foreach (var label in stack.Children.OfType<TextBlock>()) label.Foreground = Brush(dark ? "#F8FAFC" : "#1F2937");
                var info = card.Child as TextBlock;
                if (info != null)
                {
                    info.Foreground = Brush(dark ? "#CBD5E1" : "#475569");
                    info.Background = Brush(dark ? "#111A2E" : "#F4F6FA");
                }
            }
            if (settingsSectionHeaderBorder != null)
            {
                settingsSectionHeaderBorder.Background = Brush(dark ? "#1B2742" : "#FFF8E1");
                settingsSectionHeaderBorder.BorderBrush = Brush(dark ? "#334155" : "#EDE4CC");
            }
            if (txtSettingsSectionLabel != null) txtSettingsSectionLabel.Foreground = Brush(dark ? "#FFD54F" : "#B8860B");
            if (txtSettingsPageTitle != null) txtSettingsPageTitle.Foreground = Brush(dark ? "#F8FAFC" : "#090F1D");
            if (txtSettingsSectionDescription != null) txtSettingsSectionDescription.Foreground = Brush(dark ? "#CBD5E1" : "#64748B");
            if (txtSettingsHeaderTitle != null) txtSettingsHeaderTitle.Foreground = Brush("#F8FAFC");
            if (txtSettingsHeaderSubtitle != null) txtSettingsHeaderSubtitle.Foreground = Brush("#CBD5E1");
            if (settingsNavigationBorder != null)
            {
                settingsNavigationBorder.Background = Brush(dark ? "#111A2E" : "#FFFFFF");
                settingsNavigationBorder.BorderBrush = Brush(dark ? "#334155" : "#EDE4CC");
            }
            if (txtSettingsSearch != null)
            {
                txtSettingsSearch.Background = Brush(dark ? "#1B2742" : "#F4F6FA");
                txtSettingsSearch.Foreground = Brush(dark ? "#F8FAFC" : "#090F1D");
                txtSettingsSearch.BorderBrush = Brush(dark ? "#334155" : "#E2E8F0");
                txtSettingsSearch.CaretBrush = Brush(dark ? "#F8FAFC" : "#090F1D");
            }
            if (txtSettingsFooter != null) txtSettingsFooter.Foreground = Brush(dark ? "#CBD5E1" : "#64748B");
            if (settingsContentBorder != null)
            {
                settingsContentBorder.Background = Brush(dark ? "#111A2E" : "#FFFFFF");
                settingsContentBorder.BorderBrush = Brush(dark ? "#334155" : "#EDE4CC");
            }
            if (settingsHeaderBorder != null)
            {
                var headerGradient = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
                headerGradient.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(dark ? "#090F1D" : "#0B1224"), 0d));
                headerGradient.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#1B2742"), 1d));
                settingsHeaderBorder.Background = headerGradient;
                settingsHeaderBorder.BorderBrush = Brush("#F5B800");
            }
            if (settingsFooterBorder != null)
            {
                settingsFooterBorder.Background = Brush(dark ? "#1B2742" : "#F8FAFC");
                settingsFooterBorder.BorderBrush = Brush(dark ? "#334155" : "#EDE4CC");
            }
        }
        private static string DisplayOption(string key, string option)
        {
            var labels = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
            {
                { "language", new Dictionary<string,string> { {"ar","العربية"},{"en","English"} } },
                { "themeColor", new Dictionary<string,string> { {"amber","ذهبي"},{"blue","أزرق"},{"teal","فيروزي"},{"green","أخضر"},{"purple","بنفسجي"} } },
                { "fontSize", new Dictionary<string,string> { {"small","صغير"},{"medium","متوسط"},{"large","كبير"} } },
                { "uiDensity", new Dictionary<string,string> { {"comfortable","مريح"},{"compact","مضغوط"} } },
                { "profitMethod", new Dictionary<string,string> { {"weighted_average","متوسط التكلفة المرجح"},{"last_purchase","آخر سعر شراء"} } },
                { "aiProvider", new Dictionary<string,string> { {"local","محلي"},{"gemini","Google Gemini"},{"openrouter","OpenRouter"},{"groq","Groq"} } },
                { "aiAnalysisLevel", new Dictionary<string,string> { {"daily","ملخص يومي"},{"expense_anomaly","اكتشاف المصروفات غير المعتادة"},{"inventory_forecast","توقع المخزون"} } },
                { "defaultPaperSize", new Dictionary<string,string> { {"A4","A4 طولي"},{"80mm","حراري 80 مم"},{"58mm","حراري 58 مم"} } },
                { "annualClosingAvailabilityMode", new Dictionary<string,string> { {"all_year","طوال العام"},{"december_onward","من شهر ديسمبر فصاعداً"},{"specific_date","من تاريخ محدد"} } },
                { "whatsappPreferredPackageV62", new Dictionary<string,string> { {"auto","تلقائي"},{"com.whatsapp","واتساب العادي"},{"com.whatsapp.w4b","واتساب الأعمال"} } },
                { "whatsappSaleFormatV69", new Dictionary<string,string> { {"text","رسالة نصية"},{"pdf","ملف PDF"} } },
                { "whatsappReceiptFormatV69", new Dictionary<string,string> { {"text","رسالة نصية"},{"pdf","ملف PDF"} } },
                { "whatsappDebtReminderScheduleV60", new Dictionary<string,string> { {"disabled","معطل"},{"daily","يومي"},{"weekly","أسبوعي"},{"specific_date","تاريخ محدد"} } },
                { "uiCardStyle", new Dictionary<string,string> { {"elevated","بطاقات بارزة"},{"flat","مسطحة"} } },
                { "smartRecapWeekEndDay", new Dictionary<string,string> { {"FRIDAY","الجمعة"},{"SATURDAY","السبت"},{"SUNDAY","الأحد"} } }
            };
            Dictionary<string, string> values;
            string label;
            return labels.TryGetValue(key, out values) && values.TryGetValue(option, out label) ? label : option;
        }
        private bool _saving;
        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_saving) return;
            _saving = true;
            if (btnSaveSection != null) btnSaveSection.IsEnabled = false;
            try
            {
                if (SaveRequestAsyncCallback != null)
                {
                    await SaveRequestAsyncCallback();
                    return;
                }
                RequestSave();
            }
            catch (Exception ex) { SetStatus("تعذر حفظ الإعدادات: " + ex.Message); }
            finally
            {
                _saving = false;
                if (btnSaveSection != null) btnSaveSection.IsEnabled = IsSectionAllowed(_section);
            }
        }
        private void Pin_Click(object sender, RoutedEventArgs e) { PinRequested?.Invoke(this, EventArgs.Empty); }
        private void Lock_Click(object sender, RoutedEventArgs e) { LockRequested?.Invoke(this, EventArgs.Empty); }
        private void Backup_Click(object sender, RoutedEventArgs e) { BackupRequested?.Invoke(this, EventArgs.Empty); }
        private void Restore_Click(object sender, RoutedEventArgs e) { RestoreRequested?.Invoke(this, EventArgs.Empty); }
        private void Diagnostics_Click(object sender, RoutedEventArgs e) { DiagnosticsRequested?.Invoke(this, EventArgs.Empty); }
        private void ManageUsers_Click(object sender, RoutedEventArgs e) { UsersRequested?.Invoke(this, EventArgs.Empty); }
        private void EditAccountProfile_Click(object sender, RoutedEventArgs e) { AccountProfileRequested?.Invoke(this, EventArgs.Empty); }
        private void SystemTools_Click(object sender, RoutedEventArgs e) { SystemToolsRequested?.Invoke(this, EventArgs.Empty); }
        private void SystemDevices_Click(object sender, RoutedEventArgs e) { SystemDevicesRequested?.Invoke(this, EventArgs.Empty); }
        private void OpenDevices_Click(object sender, RoutedEventArgs e) { DevicesRequested?.Invoke(this, EventArgs.Empty); }
        private void ManageArchive_Click(object sender, RoutedEventArgs e) { ArchiveRequested?.Invoke(this, EventArgs.Empty); }
        public SettingsView()
        {
            InitializeComponent();
            Unloaded += (s, e) => _settingsSearchDebounce.Stop();
            LoadSection("account_profile");
        }
    }
}
