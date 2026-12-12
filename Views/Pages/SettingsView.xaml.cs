using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
        private readonly List<KeyValuePair<string, string>> _cashboxOptions = new List<KeyValuePair<string, string>>();
        private readonly List<KeyValuePair<string, string>> _warehouseOptions = new List<KeyValuePair<string, string>>();
        private string _section = "account_profile";
        private string _logoDataUrl = String.Empty;
        private bool _logoChanged;
        private Image _logoPreview;
        private readonly Dictionary<string, string> _titles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            {"account_profile","ملف الحساب والنشاط التجاري"},{"personal","المظهر وإمكانية الوصول"},{"language","اللغة والعملة والضريبة"},
            {"categories_and_services","الفئات والخدمات والخصائص"},{"invoice_defaults","افتراضيات الفواتير والحسابات"},
            {"daily_closing_settings","اليومية والإغلاق"},{"printing","الطباعة والفواتير وPDF"},
            {"inventory","المخزون والباركود والتكلفة"},{"notifications","التنبيهات والإشعارات"},{"whatsapp","واتساب والرسائل الجاهزة"},
            {"ai_assistant","المساعد الذكي"},{"security","الأمان وقفل التطبيق"},{"users","المستخدمون والصلاحيات"},
            {"sync","المزامنة والاتصال"},{"archive","الأرشيف والنسخ الاحتياطي"},{"smart_recap","الملخص الذكي"},{"developer","المطور والتشخيص المتقدم"},
            {"system","المزامنة والاتصال"}
        };
        public DataGrid RecordsGrid { get { return null; } }
        public Action<string> SectionSelected;
        public event EventHandler SaveRequested;
        public event EventHandler PinRequested;
        public event EventHandler LockRequested;
        public event EventHandler BackupRequested;
        public event EventHandler RestoreRequested;
        public event EventHandler DiagnosticsRequested;
        public event EventHandler UsersRequested;
        public string SelectedSection { get { return _section; } }
        public bool DarkTheme { get { return GetLocal("darkMode", "0") == "1"; } }
        public void SetDarkTheme(bool value)
        {
            _localValues["darkMode"] = value ? "1" : "0";
            ApplySectionTheme();
        }
        public void SetStoreSnapshot(JObject store)
        {
            _store = store == null ? new JObject() : (JObject)store.DeepClone();
            _logoDataUrl = _store["logoDataUrl"] == null ? String.Empty : _store["logoDataUrl"].ToString();
            _logoChanged = false;
            if (!_localValues.ContainsKey("darkMode")) _localValues["darkMode"] = MoneyBool(_store, "darkMode") ? "1" : "0";
            LoadSection(_section);
        }
        public void SetLookupOptions(IEnumerable<KeyValuePair<string, string>> cashboxes, IEnumerable<KeyValuePair<string, string>> warehouses)
        {
            _cashboxOptions.Clear(); _warehouseOptions.Clear();
            if (cashboxes != null) _cashboxOptions.AddRange(cashboxes.Where(x => !String.IsNullOrWhiteSpace(x.Key)));
            if (warehouses != null) _warehouseOptions.AddRange(warehouses.Where(x => !String.IsNullOrWhiteSpace(x.Key)));
            if (_section == "invoice_defaults") LoadSection(_section);
        }
        public void SetLocalValue(string key, string value)
        {
            if (String.IsNullOrWhiteSpace(key)) return;
            _localValues[key] = value ?? "";
            if (String.Equals(key, "darkMode", StringComparison.Ordinal)) ApplySectionTheme();
        }
        public void SetStatus(string message) { txtSettingsStatus.Text = message ?? ""; }
        public void ShowSectionNotice(string section) { LoadSection(section); }
        public void SetStoreValues(string name, string owner, string currency, bool tax, string rate, bool inclusive)
        {
            _store["name"] = name ?? ""; _store["ownerName"] = owner ?? ""; _store["currency"] = currency ?? "ر.ي";
            _store["taxEnabled"] = tax; _store["taxRate"] = rate ?? "0"; _store["taxIncluded"] = inclusive;
            LoadSection(_section);
        }
        public JObject BuildStorePatch()
        {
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
            if (_section == "language" && patch["taxRate"] != null && ((double)patch["taxRate"] < 0d || (double)patch["taxRate"] > 100d))
                throw new InvalidOperationException("نسبة الضريبة يجب أن تكون بين صفر و100.");
            if (_section == "account_profile" && _logoChanged) patch["logoDataUrl"] = _logoDataUrl;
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
            foreach (var pair in _fields)
            {
                var spec = CurrentSpecs().FirstOrDefault(x => x.Key == pair.Key);
                if (spec == null || !spec.Local) continue;
                result[spec.Key] = ReadControl(pair.Value, spec);
            }
            if (_localValues.ContainsKey("darkMode")) result["darkMode"] = _localValues["darkMode"];
            return result;
        }
        private string GetLocal(string key, string fallback) { string value; return _localValues.TryGetValue(key, out value) ? value : fallback; }
        private static bool MoneyBool(JObject o, string key) { return o != null && o[key] != null && (o[key].Type == JTokenType.Boolean ? o[key].Value<bool>() : String.Equals(o[key].ToString(), "true", StringComparison.OrdinalIgnoreCase)); }
        private string Value(FieldSpec spec)
        {
            if (spec.Local) return GetLocal(spec.Key, spec.DefaultValue);
            var token = _store[spec.Key];
            if (token == null || token.Type == JTokenType.Null) return spec.DefaultValue;
            if (spec.Kind == "bool") return token.Value<bool>() ? "1" : "0";
            if (spec.Kind == "list" && token is JArray) return String.Join(", ", ((JArray)token).Select(x => x.ToString()));
            return token.ToString();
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
                    new FieldSpec("name","اسم المحل / الشركة *"), new FieldSpec("ownerName","اسم المالك"), new FieldSpec("phone","رقم الهاتف"),
                    new FieldSpec("whatsapp","رقم واتساب"), new FieldSpec("email","البريد الإلكتروني"), new FieldSpec("address","العنوان"),
                    new FieldSpec("country","الدولة","text","اليمن"), new FieldSpec("taxNumber","الرقم الضريبي"), new FieldSpec("commercialRegister","السجل التجاري"),
                    new FieldSpec("invoiceFooterNote","تذييل الفاتورة","multiline") };
                case "personal": return new List<FieldSpec> {
                    new FieldSpec("darkMode","الوضع الليلي","bool","0",true), new FieldSpec("themeColor","اللون الأساسي","select","amber",true,new[]{"amber","blue","teal","green","purple"}),
                    new FieldSpec("fontSize","حجم الخط","select","medium",true,new[]{"small","medium","large"}), new FieldSpec("uiDensity","كثافة القوائم والجداول","select","comfortable",true,new[]{"comfortable","compact"}),
                    new FieldSpec("smallScreenMode","وضع الشاشات الصغيرة","bool","0",true) };
                case "language": return new List<FieldSpec> {
                    new FieldSpec("language","لغة الواجهة","select","ar",false,new[]{"ar","en"}),new FieldSpec("currency","العملة الافتراضية","select","ر.ي",false,new[]{"ر.ي","ر.س","د.أ","$","د.إ"}),
                    new FieldSpec("decimals","الخانات العشرية","integer","0"),new FieldSpec("taxEnabled","تفعيل الضريبة","bool","0"),new FieldSpec("taxRate","نسبة الضريبة %","number","0"),new FieldSpec("taxIncluded","الأسعار شاملة الضريبة","bool","0") };
                case "categories_and_services": return new List<FieldSpec> {
                    new FieldSpec("productCategories","فئات المنتجات (افصل بينها بفاصلة)","list"),new FieldSpec("productUnits","وحدات القياس (افصل بينها بفاصلة)","list","حبة, كرتون, متر, علبة, كيلو"),
                    new FieldSpec("customServiceCategoryNames","فئات البرمجة والصيانة (افصل بينها بفاصلة)","list","برمجة, سوفت وير, فك شفرة, صيانة هاردوير, شاشة, بطارية, أخرى"),
                    new FieldSpec("printingQuickNotes","اختصارات الطباعة (افصل بينها بفاصلة)","list","تصوير ملون, تصوير أبيض وأسود, طباعة مستند, تغليف حراري") };
                case "invoice_defaults": return new List<FieldSpec> {
                    new FieldSpec("defaultCashboxId","الحساب الافتراضي لاستلام المبالغ","cashbox_lookup","ACC-CASH-MAIN"),
                    new FieldSpec("defaultWarehouseId","المخزن الافتراضي للفواتير","warehouse_lookup","WH-MAIN") };
                case "daily_closing_settings": return new List<FieldSpec> {
                    new FieldSpec("dailyClosingTime","وقت الإغلاق الموصى به","text","21:00"),
                    new FieldSpec("allowDailyClosingDifference","السماح بالإغلاق مع وجود عجز أو زيادة","bool","1"),new FieldSpec("autoPostDailyClosingDifference","ترحيل الفروق إلى حساب 3105","bool","1"),new FieldSpec("printDailyClosingReport","طباعة محضر الإغلاق تلقائياً","bool","0"),
                    new FieldSpec("allowDeleteDailyClosingAfter24Hours","السماح بحذف الإغلاق بعد 24 ساعة","bool","0") };
                case "printing": return new List<FieldSpec> {
                    new FieldSpec("defaultPrinter","الطابعة الافتراضية"),new FieldSpec("defaultPaperSize","حجم الورق","select","A4",false,new[]{"A4","80mm","58mm"}),
                    new FieldSpec("showLogoOnInvoice","إظهار الشعار","bool","1"),new FieldSpec("showQrOnInvoice","إظهار QR / باركود","bool","0"),new FieldSpec("showRemainingBalanceOnPrint","إظهار الرصيد السابق والمتبقي","bool","1"),
                    new FieldSpec("showLockOnServiceReceipt","إظهار رمز القفل في إيصال الصيانة","bool","0"),new FieldSpec("pdfOutputFolder","مجلد حفظ PDF") };
                case "inventory": return new List<FieldSpec> {
                    new FieldSpec("allowNegativeStock","السماح بالبيع بالمخزون السالب","bool","0"),new FieldSpec("barcodeContinuousScan","زيادة كمية السطر عند تكرار مسح الباركود","bool","1"),
                    new FieldSpec("profitMethod","طريقة احتساب تكلفة البضاعة","select","weighted_average",false,new[]{"weighted_average","last_purchase"}),
                    new FieldSpec("defaultMinStock","حد المخزون الافتراضي","integer","5") };
                case "notifications": return new List<FieldSpec> {
                    new FieldSpec("lowStockAlert","تنبيه نقص المخزون","bool","1"),new FieldSpec("overdueInvoiceAlerts","تنبيه الفواتير الآجلة المتأخرة","bool","1"),new FieldSpec("lateInvoiceDays","أيام التأخير قبل التنبيه","integer","30"),
                    new FieldSpec("readyServiceAlerts","تنبيه طلبات الصيانة الجاهزة غير المستلمة","bool","1"),new FieldSpec("soundEnabled","أصوات التنبيهات","bool","1"),new FieldSpec("syncAlerts","تنبيه العمليات التي تحتاج مزامنة","bool","1") };
                case "whatsapp": return new List<FieldSpec> {
                    new FieldSpec("whatsappCountryCode","رمز الدولة الافتراضي","text","967"),new FieldSpec("whatsappDebtAlertTemplate","قالب رسالة كشف الحساب","multiline"),new FieldSpec("whatsappSaleInvoiceTemplateV62","قالب رسالة الفاتورة","multiline"),
                    new FieldSpec("whatsappServiceReadyTemplateV62","قالب رسالة جاهزية الصيانة","multiline"),new FieldSpec("whatsappWelcomeEnabledV60","تفعيل رسالة الترحيب","bool","0") };
                case "ai_assistant": return new List<FieldSpec> {
                    new FieldSpec("aiEnabled","تفعيل المساعد الذكي","bool","0"),new FieldSpec("aiProvider","مزود الذكاء الاصطناعي","select","gemini",false,new[]{"local","gemini","openrouter","groq"}),
                    new FieldSpec("geminiApiKey","مفتاح Gemini API (يحفظ محلياً مشفراً)","secret","",true),new FieldSpec("aiModel","النموذج"),new FieldSpec("aiAnalysisLevel","مستوى التحليل","select","daily",false,new[]{"daily","expense_anomaly","inventory_forecast"}) };
                case "security": return new List<FieldSpec> {
                    new FieldSpec("pinEnabled","حالة حماية PIN (استخدم زر تعيين / تغيير PIN)","info","غير مفعل",true),
                    new FieldSpec("autoLockOnStart","القفل عند بدء التشغيل","bool","0",true),new FieldSpec("autoLockMinutes","القفل بعد مدة خمول بالدقائق (0 = أبداً)","integer","0",true),
                    new FieldSpec("pinRequiredForSensitiveActions","طلب PIN للعمليات الحساسة","bool","1",true),new FieldSpec("deviceId","بصمة الجهاز (للقراءة فقط)","info","تُعرض من مركز المعلومات",true) };
                case "users": return new List<FieldSpec> {
                    new FieldSpec("usersInfo","إدارة المستخدمين","info","إدارة الحسابات الفرعية والصلاحيات التفصيلية الأربعين من خلال شاشة إدارة المستخدمين."),
                    new FieldSpec("defaultCashierPreset","قالب صلاحيات الكاشير","info","تُدار القوالب من شاشة المستخدمين الفعليين؛ لا يتم إنشاء مستخدم افتراضي عند حفظ الإعدادات.") };
                case "sync": case "system": return new List<FieldSpec> {
                    new FieldSpec("autoSyncEnabled","تفعيل المزامنة التلقائية","bool","1"),new FieldSpec("autoSyncMinutes","الفاصل بين المزامنات بالدقائق","integer","5"),
                    new FieldSpec("syncAttachments","مزامنة الصور والمرفقات","bool","0"),
                    new FieldSpec("syncInfo","حالة الاتصال","info","تظهر حالة الاتصال وطابور التغييرات في الشريط العلوي ومركز الحالة.") };
                case "archive": return new List<FieldSpec> {
                    new FieldSpec("archiveInfo","الأرشيف والنسخ الاحتياطي","info","يمكن إنشاء نسخة بيانات JSON قابلة للاستعادة أو استعادة نسخة سابقة من الأزرار أدناه."),new FieldSpec("cleanupDeletedAfterDays","مدة الاحتفاظ قبل تنظيف المحذوفات (أيام)","integer","90") };
                case "smart_recap": return new List<FieldSpec> {
                    new FieldSpec("smartRecapEnabled","تفعيل الملخص الذكي","bool","1"),new FieldSpec("smartRecapWeeklyEnabled","إظهار ملخص أسبوعي","bool","1"),new FieldSpec("smartRecapMonthlyEnabled","إظهار ملخص شهري","bool","1"),
                    new FieldSpec("smartRecapShowDashboardBanner","إظهار إشعار في لوحة التحكم","bool","1"),new FieldSpec("smartRecapNotifyEnabled","إشعار نهاية اليوم","bool","1"),new FieldSpec("smartRecapWeekEndDay","يوم نهاية الأسبوع","select","FRIDAY",false,new[]{"FRIDAY","SATURDAY","SUNDAY"}) };
                case "developer": return new List<FieldSpec> {
                    new FieldSpec("developerInfo","معلومات التشخيص","info","يُعرض مسار قاعدة البيانات وسجل الأخطاء وطابور المزامنة من مركز المعلومات. الفحص البنيوي لا يغني عن اختبار MSBuild على Windows."),
                    new FieldSpec("deviceId","معرف الجهاز","info","يُعرض من شاشة مركز المعلومات",true),new FieldSpec("localDatabasePath","مسار قاعدة البيانات","info",@"%LocalAppData%\RashidiAccountant\rashidi.db",true) };
                default: return new List<FieldSpec>();
            }
        }
        public void LoadSection(string section)
        {
            if (!String.IsNullOrWhiteSpace(section) && _titles.ContainsKey(section)) _section = section;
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
                else if (spec.Kind == "info")
                    control = new TextBlock { Text = String.IsNullOrWhiteSpace(value) ? spec.DefaultValue : value, TextWrapping = TextWrapping.Wrap, Foreground = Brush(DarkTheme ? "#CBD5E1" : "#475569"), FontSize = 12, Padding = new Thickness(11), Background = Brush(DarkTheme ? "#17263A" : "#F1F6FC") };
                else if (spec.Kind == "secret")
                    control = new PasswordBox { Password = value, MinHeight = 38, HorizontalAlignment = HorizontalAlignment.Stretch };
                else
                    control = new TextBox { Text = value, AcceptsReturn = spec.Kind == "multiline" || spec.Kind == "list", TextWrapping = spec.Kind == "multiline" || spec.Kind == "list" ? TextWrapping.Wrap : TextWrapping.NoWrap,
                        MinHeight = spec.Kind == "multiline" || spec.Kind == "list" ? 82 : 38, MaxHeight = spec.Kind == "multiline" || spec.Kind == "list" ? 150 : Double.PositiveInfinity,
                        VerticalScrollBarVisibility = spec.Kind == "multiline" || spec.Kind == "list" ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center };

                var card = new Border { Background = DarkTheme ? Brush(spec.Kind == "bool" ? "#334155" : "#26364A") : Brush(spec.Kind == "bool" ? "#FFF9E9" : "#F8FAFC"), BorderBrush = Brush(DarkTheme ? "#475569" : "#E1E8F0"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(12), Margin = new Thickness(2, 3, 2, 6) };
                if (spec.Kind == "bool" || spec.Kind == "info") card.Child = control;
                else
                {
                    var fieldStack = new StackPanel();
                    fieldStack.Children.Add(new TextBlock { Text = spec.Label, FontWeight = FontWeights.SemiBold, Foreground = Brush(DarkTheme ? "#F1F5F9" : "#243B53"), FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(1, 0, 1, 2) });
                    fieldStack.Children.Add(control);
                    card.Child = fieldStack;
                }
                sectionFieldsHost.Children.Add(card);
                if (spec.Kind != "info") _fields[spec.Key] = control;
            }
            UpdateNavigationSelection();
            ApplySectionTheme();
            if (_section == "account_profile") AddLogoControls();
            btnManageUsers.Visibility = _section == "users" ? Visibility.Visible : Visibility.Collapsed;
            btnBackup.Visibility = _section == "archive" ? Visibility.Visible : Visibility.Collapsed;
            btnRestore.Visibility = _section == "archive" ? Visibility.Visible : Visibility.Collapsed;
            btnRunDiagnostics.Visibility = _section == "developer" ? Visibility.Visible : Visibility.Collapsed;
            txtSettingsStatus.Text = "";
            SectionSelected?.Invoke(_section);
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
                _logoChanged = true; if (_logoPreview != null) _logoPreview.Source = DecodeLogo(_logoDataUrl);
            }
            catch (Exception ex) { SetStatus("تعذر قراءة الشعار: " + ex.Message); }
        }
        private void RemoveLogo_Click(object sender, RoutedEventArgs e)
        {
            _logoDataUrl = String.Empty; _logoChanged = true; if (_logoPreview != null) _logoPreview.Source = null;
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
            catch { return null; }
        }

        private void Section_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button; if (button == null || button.Tag == null) return;
            LoadSection(button.Tag.ToString());
        }
        private static System.Windows.Media.SolidColorBrush Brush(string value)
        {
            return (System.Windows.Media.SolidColorBrush)new System.Windows.Media.BrushConverter().ConvertFromString(value);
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
                case "account_profile": return "بيانات المنشأة ووسائل التواصل التي تظهر في المستندات والفواتير.";
                case "personal": return "خصص الألوان والخط وحجم القوائم. تُحفظ هذه الخيارات على هذا الجهاز فقط.";
                case "language": return "حدد اللغة والعملة وعدد الخانات وإعدادات احتساب ضريبة المبيعات.";
                case "categories_and_services": return "أدر القوائم التي تستخدم في المنتجات والخدمات والطباعة.";
                case "invoice_defaults": return "اختر حساب القبض والمخزن اللذين يستخدمهما محرر الفاتورة افتراضياً.";
                case "daily_closing_settings": return "تحكم في وقت الإغلاق وسياسة فروق الجرد والتسوية ومحضر الإغلاق.";
                case "printing": return "إعدادات شعار الفواتير والورق والرصيد السابق ومسار ملفات PDF.";
                case "inventory": return "حدد سياسة المخزون السالب والباركود وطريقة تقييم تكلفة البضاعة وحد التنبيه الافتراضي.";
                case "notifications": return "تحكم في تنبيهات المخزون والفواتير المتأخرة وطلبات الصيانة والمزامنة.";
                case "whatsapp": return "خصص رمز الدولة والرسائل الجاهزة للعملاء وإشعارات الخدمات.";
                case "ai_assistant": return "اختر مزود الذكاء الاصطناعي ومستوى التحليل واحفظ المفتاح محلياً بشكل محمي.";
                case "security": return "إدارة قفل التطبيق وPIN ومهلة الخمول وحماية العمليات الحساسة.";
                case "users": return "افتح شاشة إدارة المستخدمين والصلاحيات التفصيلية حسب حساب المالك.";
                case "sync": case "system": return "حدد تفعيل المزامنة وتواترها ومزامنة المرفقات. تبقى التغييرات المحلية محفوظة عند انقطاع الشبكة.";
                case "archive": return "أنشئ نسخة بيانات قابلة للاستعادة أو استعد نسخة موجودة.";
                case "smart_recap": return "تحكم في الملخصات اليومية والأسبوعية والشهرية وإشعاراتها.";
                default: return "معلومات تشخيصية عن قاعدة البيانات والجهاز وحالة التطبيق.";
            }
        }
        private void UpdateNavigationSelection()
        {
            foreach (var button in settingsNavigation.Children.OfType<Button>())
            {
                var active = String.Equals(Convert.ToString(button.Tag, CultureInfo.InvariantCulture), _section, StringComparison.Ordinal);
                button.Background = active ? Brush("#2A4664") : Brush("#00142B45");
                button.Foreground = active ? Brush("#F2B544") : Brush("#E2E8F0");
                button.BorderBrush = active ? Brush("#F2B544") : Brush("#00142B45");
                button.BorderThickness = active ? new Thickness(1.2) : new Thickness(1);
                button.FontWeight = active ? FontWeights.Bold : FontWeights.SemiBold;
            }
        }
        private void SearchSettings_TextChanged(object sender, TextChangedEventArgs e)
        {
            var query = (txtSettingsSearch.Text ?? "").Trim();
            var children = settingsNavigation.Children;
            for (var index = 0; index < children.Count; index++)
            {
                var button = children[index] as Button;
                if (button != null)
                {
                    var tag = Convert.ToString(button.Tag, CultureInfo.InvariantCulture) ?? String.Empty;
                    var label = Convert.ToString(button.Content, CultureInfo.InvariantCulture) ?? String.Empty;
                    var title = _titles.ContainsKey(tag) ? _titles[tag] : String.Empty;
                    var description = SectionDescription(tag);
                    var matches = String.IsNullOrWhiteSpace(query) || label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || description.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    button.Visibility = matches ? Visibility.Visible : Visibility.Collapsed;
                }
                else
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
        }
        private void ApplySectionTheme()
        {
            if (sectionFieldsHost == null) return;
            var dark = DarkTheme;
            foreach (var card in sectionFieldsHost.Children.OfType<Border>())
            {
                card.Background = Brush(dark ? (card.Child is CheckBox ? "#334155" : "#26364A") :
                    (card.Child is CheckBox ? "#FFF9E9" : "#F8FAFC"));
                card.BorderBrush = Brush(dark ? "#475569" : "#E1E8F0");
                var check = card.Child as CheckBox;
                if (check != null) check.Foreground = Brush(dark ? "#F1F5F9" : "#243B53");
                var stack = card.Child as StackPanel;
                if (stack != null)
                    foreach (var label in stack.Children.OfType<TextBlock>()) label.Foreground = Brush(dark ? "#F1F5F9" : "#243B53");
                var info = card.Child as TextBlock;
                if (info != null)
                {
                    info.Foreground = Brush(dark ? "#CBD5E1" : "#475569");
                    info.Background = Brush(dark ? "#17263A" : "#F1F6FC");
                }
            }
            if (txtSettingsPageTitle != null) txtSettingsPageTitle.Foreground = Brush(dark ? "#F8FAFC" : "#142B45");
            if (txtSettingsSectionDescription != null) txtSettingsSectionDescription.Foreground = Brush(dark ? "#CBD5E1" : "#64748B");
            if (txtSettingsHeaderTitle != null) txtSettingsHeaderTitle.Foreground = Brush(dark ? "#F8FAFC" : "#142B45");
            if (txtSettingsHeaderSubtitle != null) txtSettingsHeaderSubtitle.Foreground = Brush(dark ? "#CBD5E1" : "#64748B");
            if (settingsContentBorder != null)
            {
                settingsContentBorder.Background = Brush(dark ? "#1E293B" : "#FFFFFF");
                settingsContentBorder.BorderBrush = Brush(dark ? "#475569" : "#E1E8F0");
            }
            if (settingsHeaderBorder != null) settingsHeaderBorder.Background = Brush(dark ? "#1E293B" : "#FFFFFF");
            if (settingsFooterBorder != null)
            {
                settingsFooterBorder.Background = Brush(dark ? "#26364A" : "#F7F9FC");
                settingsFooterBorder.BorderBrush = Brush(dark ? "#475569" : "#E2E8F0");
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
                { "smartRecapWeekEndDay", new Dictionary<string,string> { {"FRIDAY","الجمعة"},{"SATURDAY","السبت"},{"SUNDAY","الأحد"} } }
            };
            Dictionary<string, string> values;
            string label;
            return labels.TryGetValue(key, out values) && values.TryGetValue(option, out label) ? label : option;
        }
        private void Save_Click(object sender, RoutedEventArgs e) { SaveRequested?.Invoke(this, EventArgs.Empty); }
        private void Pin_Click(object sender, RoutedEventArgs e) { PinRequested?.Invoke(this, EventArgs.Empty); }
        private void Lock_Click(object sender, RoutedEventArgs e) { LockRequested?.Invoke(this, EventArgs.Empty); }
        private void Backup_Click(object sender, RoutedEventArgs e) { BackupRequested?.Invoke(this, EventArgs.Empty); }
        private void Restore_Click(object sender, RoutedEventArgs e) { RestoreRequested?.Invoke(this, EventArgs.Empty); }
        private void Diagnostics_Click(object sender, RoutedEventArgs e) { DiagnosticsRequested?.Invoke(this, EventArgs.Empty); }
        private void ManageUsers_Click(object sender, RoutedEventArgs e) { UsersRequested?.Invoke(this, EventArgs.Empty); }
        public SettingsView() { InitializeComponent(); LoadSection("account_profile"); }
    }
}
