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
        private string _section = "account_profile";
        private string _logoDataUrl = String.Empty;
        private bool _logoChanged;
        private Image _logoPreview;
        private readonly Dictionary<string, string> _titles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            {"account_profile","ملف الحساب والنشاط التجاري"},{"personal","الإعدادات الشخصية والمظهر"},{"language","اللغة والعملة والضريبة"},
            {"categories_and_services","الفئات والخدمات والخصائص"},{"daily_closing_settings","إعدادات اليومية والإغلاق اليومي"},
            {"printing","إعدادات الطباعة والفواتير وPDF"},{"notifications","إعدادات التنبيهات والإشعارات"},{"whatsapp","إعدادات واتساب والرسائل الجاهزة"},
            {"ai_assistant","إعدادات الذكاء الاصطناعي"},{"security","إعدادات الأمان وقفل التطبيق"},{"users","إدارة المستخدمين والصلاحيات"},
            {"archive","الأرشيف والنسخ الاحتياطي"},{"system","إعدادات النظام والمخزون والمزامنة"},{"smart_recap","إعدادات الملخص الذكي"},{"developer","المطور والتشخيص المتقدم"}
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
        public void SetDarkTheme(bool value) { _localValues["darkMode"] = value ? "1" : "0"; }
        public void SetStoreSnapshot(JObject store)
        {
            _store = store == null ? new JObject() : (JObject)store.DeepClone();
            _logoDataUrl = _store["logoDataUrl"] == null ? String.Empty : _store["logoDataUrl"].ToString();
            _logoChanged = false;
            if (!_localValues.ContainsKey("darkMode")) _localValues["darkMode"] = MoneyBool(_store, "darkMode") ? "1" : "0";
            LoadSection(_section);
        }
        public void SetLocalValue(string key, string value) { if (!String.IsNullOrWhiteSpace(key)) _localValues[key] = value ?? ""; }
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
            patch["storeUpdatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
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
            var combo = element as ComboBox; if (combo != null) return Convert.ToString(combo.SelectedItem, CultureInfo.InvariantCulture) ?? spec.DefaultValue;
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
                    new FieldSpec("fontSize","حجم الخط","select","medium",true,new[]{"small","medium","large"}), new FieldSpec("uiDensity","كثافة الواجهة","select","comfortable",true,new[]{"comfortable","compact"}),
                    new FieldSpec("compactNumbers","عرض الأرقام مختصرة","bool","0",true), new FieldSpec("smallScreenMode","وضع الشاشات الصغيرة","bool","0",true) };
                case "language": return new List<FieldSpec> {
                    new FieldSpec("language","لغة الواجهة","select","ar",false,new[]{"ar","en"}),new FieldSpec("currency","العملة الافتراضية","select","ر.ي",false,new[]{"ر.ي","ر.س","د.أ","$","د.إ"}),
                    new FieldSpec("decimals","الخانات العشرية","integer","0"),new FieldSpec("taxEnabled","تفعيل الضريبة","bool","0"),new FieldSpec("taxRate","نسبة الضريبة %","number","0"),new FieldSpec("taxIncluded","الأسعار شاملة الضريبة","bool","0") };
                case "categories_and_services": return new List<FieldSpec> {
                    new FieldSpec("productCategories","فئات المنتجات (افصل بينها بفاصلة)","list"),new FieldSpec("productUnits","وحدات القياس (افصل بينها بفاصلة)","list","حبة, كرتون, متر, علبة, كيلو"),
                    new FieldSpec("customServiceCategoryNames","فئات البرمجة والصيانة (افصل بينها بفاصلة)","list","برمجة, سوفت وير, فك شفرة, صيانة هاردوير, شاشة, بطارية, أخرى"),
                    new FieldSpec("printingQuickNotes","اختصارات الطباعة (افصل بينها بفاصلة)","list","تصوير ملون, تصوير أبيض وأسود, طباعة مستند, تغليف حراري") };
                case "daily_closing_settings": return new List<FieldSpec> {
                    new FieldSpec("defaultCashboxId","معرف الصندوق الافتراضي"),new FieldSpec("defaultWarehouseId","معرف المخزن الافتراضي"),new FieldSpec("dailyClosingTime","وقت الإغلاق الموصى به","text","21:00"),
                    new FieldSpec("allowDailyClosingDifference","السماح بالإغلاق مع وجود عجز أو زيادة","bool","1"),new FieldSpec("autoPostDailyClosingDifference","ترحيل الفروق إلى حساب 3105","bool","1"),new FieldSpec("printDailyClosingReport","طباعة محضر الإغلاق تلقائياً","bool","0"),
                    new FieldSpec("allowDeleteDailyClosingAfter24Hours","السماح بحذف الإغلاق بعد 24 ساعة","bool","0") };
                case "printing": return new List<FieldSpec> {
                    new FieldSpec("defaultPrinter","الطابعة الافتراضية"),new FieldSpec("defaultPaperSize","حجم الورق","select","A4",false,new[]{"A4","80mm","58mm"}),
                    new FieldSpec("showLogoOnInvoice","إظهار الشعار","bool","1"),new FieldSpec("showQrOnInvoice","إظهار QR / باركود","bool","0"),new FieldSpec("showRemainingBalanceOnPrint","إظهار الرصيد السابق والمتبقي","bool","1"),
                    new FieldSpec("showLockOnServiceReceipt","إظهار رمز القفل في إيصال الصيانة","bool","0"),new FieldSpec("pdfOutputFolder","مجلد حفظ PDF") };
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
                    new FieldSpec("pinRequiredForSensitiveActions","طلب PIN للعمليات الحساسة","bool","1",true),new FieldSpec("deviceId","بصمة الجهاز (للقراءة فقط)","info","تُعرض من مركز المعلومات") };
                case "users": return new List<FieldSpec> {
                    new FieldSpec("usersInfo","إدارة المستخدمين","info","إدارة الحسابات الفرعية والصلاحيات التفصيلية الأربعين تحتاج ربط خدمة المستخدمين السحابية ولا يمكن تغييرها من إعدادات المتجر العامة هنا."),
                    new FieldSpec("defaultCashierPreset","قالب صلاحيات الكاشير","info","إعدادات القوالب الحالية تُعرض من خلال المستخدمين الفعليين، ولا يتم إنشاء مستخدم وهمي عند الحفظ.") };
                case "archive": return new List<FieldSpec> {
                    new FieldSpec("archiveInfo","الأرشيف والنسخ الاحتياطي","info","يمكن إنشاء نسخة JSON أو استعادتها من الأزرار أسفل الصفحة. استرجاع السجلات الفردية من الأرشيف يحتاج شاشة إدارة سجلّات متخصصة."),
                    new FieldSpec("cleanupDeletedAfterDays","مدة الاحتفاظ قبل تنظيف المحذوفات (أيام)","integer","90") };
                case "system": return new List<FieldSpec> {
                    new FieldSpec("allowNegativeStock","السماح بالبيع بالمخزون السالب","bool","0"),new FieldSpec("barcodeContinuousScan","زيادة كمية السطر عند تكرار مسح الباركود","bool","1"),
                    new FieldSpec("profitMethod","طريقة احتساب تكلفة البضاعة","select","weighted_average",false,new[]{"weighted_average","last_purchase"}),new FieldSpec("autoSyncEnabled","المزامنة التلقائية","bool","1"),
                    new FieldSpec("autoSyncMinutes","الفاصل بالدقائق للمزامنة","integer","5"),new FieldSpec("syncAttachments","مزامنة الصور والمرفقات","bool","0"),new FieldSpec("defaultMinStock","حد المخزون الافتراضي","integer","5") };
                case "smart_recap": return new List<FieldSpec> {
                    new FieldSpec("smartRecapEnabled","تفعيل الملخص الذكي","bool","1"),new FieldSpec("smartRecapWeeklyEnabled","إظهار ملخص أسبوعي","bool","1"),new FieldSpec("smartRecapMonthlyEnabled","إظهار ملخص شهري","bool","1"),
                    new FieldSpec("smartRecapShowDashboardBanner","إظهار إشعار في لوحة التحكم","bool","1"),new FieldSpec("smartRecapNotifyEnabled","إشعار نهاية اليوم","bool","1"),new FieldSpec("smartRecapWeekEndDay","يوم نهاية الأسبوع","select","FRIDAY",false,new[]{"FRIDAY","SATURDAY","SUNDAY"}) };
                case "developer": return new List<FieldSpec> {
                    new FieldSpec("developerInfo","معلومات التشخيص","info","يُعرض مسار قاعدة البيانات وسجل الأخطاء وطابور المزامنة من مركز المعلومات. الفحص البنيوي لا يغني عن اختبار MSBuild على Windows."),
                    new FieldSpec("deviceId","معرف الجهاز","info","يُعرض من شاشة مركز المعلومات"),new FieldSpec("localDatabasePath","مسار قاعدة البيانات","info","%LocalAppData%\\RashidiAccountant\\rashidi.db") };
                default: return new List<FieldSpec>();
            }
        }
        public void LoadSection(string section)
        {
            if (!String.IsNullOrWhiteSpace(section) && _titles.ContainsKey(section)) _section = section;
            txtSettingsPageTitle.Text = _titles.ContainsKey(_section) ? _titles[_section] : _section;
            txtSettingsSectionDescription.Text = "إعدادات مستقلة للقسم المحدد. تُحفظ المفاتيح المشتركة في بيانات المتجر، وتُحفظ التفضيلات والأسرار المحلية على هذا الجهاز.";
            _fields.Clear(); sectionFieldsHost.Children.Clear();
            foreach (var spec in CurrentSpecs())
            {
                var label = new TextBlock { Text = spec.Label, FontWeight = FontWeights.SemiBold, Foreground = System.Windows.Media.Brushes.DarkSlateGray, Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap };
                sectionFieldsHost.Children.Add(label);
                FrameworkElement control;
                var value = Value(spec);
                if (spec.Kind == "bool") control = new CheckBox { Content = spec.Label, IsChecked = value == "1", Margin = new Thickness(2, 4, 2, 10), MinHeight = 28 };
                else if (spec.Kind == "select")
                {
                    var combo = new ComboBox { MinHeight = 32, Margin = new Thickness(0, 4, 0, 10) };
                    foreach (var option in spec.Options) combo.Items.Add(option);
                    combo.SelectedItem = spec.Options.Contains(value) ? value : (spec.Options.Length > 0 ? spec.Options[0] : null);
                    control = combo;
                }
                else if (spec.Kind == "info") control = new TextBlock { Text = String.IsNullOrWhiteSpace(value) ? spec.DefaultValue : value, TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.DimGray, Background = System.Windows.Media.Brushes.AliceBlue, Padding = new Thickness(9), Margin = new Thickness(0, 4, 0, 12) };
                else if (spec.Kind == "secret") control = new PasswordBox { Password = value, Height = 32, Margin = new Thickness(0, 4, 0, 10), Padding = new Thickness(8, 5, 8, 5) };
                else control = new TextBox { Text = value, AcceptsReturn = spec.Kind == "multiline", TextWrapping = spec.Kind == "multiline" ? TextWrapping.Wrap : TextWrapping.NoWrap, Height = spec.Kind == "multiline" ? 84 : 32, VerticalScrollBarVisibility = spec.Kind == "multiline" ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled };
                sectionFieldsHost.Children.Add(control);
                if (spec.Kind != "info") _fields[spec.Key] = control;
            }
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
            panel.Children.Add(new TextBlock { Text = "شعار المحل المستخدم في الفواتير وملفات PDF", FontWeight = FontWeights.Bold, Foreground = Brushes.DarkSlateGray, Margin = new Thickness(0, 3, 0, 8) });
            _logoPreview = new Image { Width = 180, Height = 90, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 8) };
            _logoPreview.Source = DecodeLogo(_logoDataUrl);
            panel.Children.Add(_logoPreview);
            var buttons = new WrapPanel();
            buttons.Children.Add(new Button { Content = "اختيار شعار PNG / JPG", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 2, 6, 2) });
            buttons.Children.Add(new Button { Content = "إزالة الشعار", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 2, 6, 2) });
            var choose = buttons.Children[0] as Button; choose.Click += ChooseLogo_Click;
            var remove = buttons.Children[1] as Button; remove.Click += RemoveLogo_Click;
            panel.Children.Add(buttons);
            panel.Children.Add(new TextBlock { Text = "سيتم ضغط الشعار وتصغير عرضه إلى 300 بكسل كحد أقصى قبل حفظه داخل بيانات المتجر.", Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) });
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
        private void SearchSettings_TextChanged(object sender, TextChangedEventArgs e)
        {
            var query = (txtSettingsSearch.Text ?? "").Trim();
            foreach (var button in settingsNavigation.Children.OfType<Button>())
                button.Visibility = String.IsNullOrWhiteSpace(query) || (Convert.ToString(button.Content) ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ? Visibility.Visible : Visibility.Collapsed;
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
