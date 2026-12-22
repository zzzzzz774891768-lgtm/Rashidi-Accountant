using System;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Concurrent;
using System.Text;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Rashidi.Accountant.Windows.Models;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class PhoneProgrammingWindow : Window
    {
        private readonly PhoneProgrammingService _service = new PhoneProgrammingService();
        private CancellationTokenSource _operationCts;
        private AndroidDeviceInfo _lastDevice;
        private bool _closeAfterOperation;
        private readonly ConcurrentQueue<string> _pendingOutput = new ConcurrentQueue<string>();
        private int _outputDispatchPending;
        private int _pendingOutputLineCount;

        public event Action<AndroidDeviceInfo, string> DeviceServiceOrderRequested;

        public PhoneProgrammingWindow()
        {
            InitializeComponent();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            txtToolStatus.Text = "جارٍ فحص مجلد الأدوات في الخلفية...";
            try
            {
                var status = await Task.Run(() => _service.GetToolStatus());
                if (IsLoaded) txtToolStatus.Text = status;
                await RefreshAdbDeviceListAsync();
            }
            catch (Exception ex)
            {
                if (IsLoaded) txtToolStatus.Text = "تعذر فحص الأدوات: " + ex.Message;
            }
        }

        private int _streamedLines;

        private void AppendOutput(string line)
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished || !IsLoaded) return;
            if (Interlocked.Increment(ref _pendingOutputLineCount) > 6000)
            {
                Interlocked.Decrement(ref _pendingOutputLineCount);
                return; // Do not allow the UI-only queue to grow without bound on old PCs.
            }
            _pendingOutput.Enqueue(line ?? String.Empty);
            if (Interlocked.Exchange(ref _outputDispatchPending, 1) != 0) return;
            try { Dispatcher.BeginInvoke(new Action(DrainPendingOutput), System.Windows.Threading.DispatcherPriority.Background); }
            catch (InvalidOperationException) { Interlocked.Exchange(ref _outputDispatchPending, 0); }
        }

        private void DrainPendingOutput()
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished || !IsLoaded)
            { Interlocked.Exchange(ref _outputDispatchPending, 0); return; }
            try
            {
                var batch = new StringBuilder();
                string line;
                var count = 0;
                while (count < 120 && _pendingOutput.TryDequeue(out line))
                {
                    Interlocked.Decrement(ref _pendingOutputLineCount);
                    var translated = PhoneOutputTranslator.TranslateBlock(line ?? String.Empty);
                    if (translated.Length > 0) batch.AppendLine(translated);
                    count++;
                }
                if (batch.Length > 0)
                {
                    if (txtOutput.Text.Length + batch.Length > 60000)
                        txtOutput.Text = txtOutput.Text.Substring(Math.Max(0, txtOutput.Text.Length - 30000));
                    txtOutput.AppendText(batch.ToString());
                    txtOutput.ScrollToEnd();
                    _streamedLines += count;
                }
            }
            finally
            {
                Interlocked.Exchange(ref _outputDispatchPending, 0);
                if (!_pendingOutput.IsEmpty && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished &&
                    Interlocked.Exchange(ref _outputDispatchPending, 1) == 0)
                {
                    try { Dispatcher.BeginInvoke(new Action(DrainPendingOutput), System.Windows.Threading.DispatcherPriority.Background); }
                    catch (InvalidOperationException) { Interlocked.Exchange(ref _outputDispatchPending, 0); }
                }
            }
        }

        private async Task RunConfirmedAsync(string title, string detailedWarning, Func<CancellationToken, Task<PhoneToolResult>> action)
        {
            if (_operationCts != null) return;
            var firstText = detailedWarning + Environment.NewLine + Environment.NewLine +
                "التأكيد الأول: هل تريد الانتقال إلى التأكيد النهائي؟";
            if (MessageBox.Show(this, firstText, title + " - شرح العملية", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            if (MessageBox.Show(this, "هل أنت متأكد من المتابعة الآن؟", title + " - التأكيد النهائي", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            _operationCts = new CancellationTokenSource();
            btnCancelOperation.IsEnabled = true;
            prgOperation.Visibility = Visibility.Visible;
            _streamedLines = 0;
            txtOperationStatus.Text = "جارٍ التنفيذ: " + title;
            AppendOutput(Environment.NewLine + "=== " + title + " | " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " ===");
            try
            {
                var result = await action(_operationCts.Token);
                var output = result == null ? "لم تُرجع العملية نتيجة." : PhoneOutputTranslator.TranslateBlock(result.Output);
                // المخرجات تُبثّ سطراً بسطر أثناء التنفيذ؛ نتجنب تكرار الكتلة النهائية إن كانت قد ظهرت.
                if (_streamedLines == 0 || !String.IsNullOrWhiteSpace(output) && !txtOutput.Text.Contains(output))
                    AppendOutput(output);
                txtOperationStatus.Text = result != null && result.Success ? "اكتملت العملية: " + title :
                    result != null && result.WasCancelled ? "تم إلغاء العملية: " + title : "لم تكتمل العملية: " + title;
                if (String.Equals(title, "فحص الأدوات المدمجة", StringComparison.Ordinal) && result != null)
                    txtToolStatus.Text = output ?? String.Empty;
                if (result == null || !result.Success)
                    MessageBox.Show(this, output ?? "تعذر تنفيذ العملية.", title, MessageBoxButton.OK,
                        result != null && result.WasCancelled ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (OperationCanceledException)
            {
                txtOperationStatus.Text = "تم إلغاء العملية: " + title;
                AppendOutput("تم إلغاء العملية.");
            }
            catch (Exception ex)
            {
                txtOperationStatus.Text = "حدث خطأ: " + title;
                AppendOutput(ex.ToString());
                MessageBox.Show(this, ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _operationCts.Dispose();
                _operationCts = null;
                btnCancelOperation.IsEnabled = false;
                prgOperation.Visibility = Visibility.Collapsed;
                if (_closeAfterOperation)
                {
                    _closeAfterOperation = false;
                    Dispatcher.BeginInvoke(new Action(Close));
                }
            }
        }

        private void AdbDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var item = cmbAdbDevice == null ? null : cmbAdbDevice.SelectedItem as ComboBoxItem;
            if (item == null || item.Tag == null) return;
            _service.SelectAdbDevice(Convert.ToString(item.Tag, System.Globalization.CultureInfo.InvariantCulture));
        }

        private async void RefreshAdbDevices_Click(object sender, RoutedEventArgs e)
        {
            await RefreshAdbDeviceListAsync();
        }

        private async Task RefreshAdbDeviceListAsync()
        {
            if (!IsLoaded || cmbAdbDevice == null) return;
            var prior = _service.SelectedAdbSerial;
            IList<string> serials;
            try { serials = await _service.GetConnectedAdbDevicesAsync(CancellationToken.None); }
            catch (Exception ex)
            {
                if (IsLoaded) txtOperationStatus.Text = "تعذر تحديث أجهزة ADB: " + ex.Message;
                return;
            }
            if (!IsLoaded) return;
            cmbAdbDevice.SelectionChanged -= AdbDevice_SelectionChanged;
            try
            {
                cmbAdbDevice.Items.Clear();
                foreach (var serial in serials)
                    cmbAdbDevice.Items.Add(new ComboBoxItem { Content = serial, Tag = serial });
                var wanted = serials.FirstOrDefault(value => String.Equals(value, prior, StringComparison.OrdinalIgnoreCase));
                if (wanted == null && serials.Count == 1) wanted = serials[0];
                var selected = cmbAdbDevice.Items.Cast<ComboBoxItem>().FirstOrDefault(item =>
                    String.Equals(Convert.ToString(item.Tag), wanted, StringComparison.OrdinalIgnoreCase));
                cmbAdbDevice.SelectedItem = selected;
                if (selected != null) _service.SelectAdbDevice(Convert.ToString(selected.Tag));
                else
                {
                    _service.ClearAdbDeviceSelection();
                    txtOperationStatus.Text = serials.Count == 0
                        ? "لا يوجد هاتف ADB مصرح حالياً."
                        : "اختر الهاتف المطلوب من قائمة الأجهزة المتصلة.";
                }
            }
            finally { cmbAdbDevice.SelectionChanged += AdbDevice_SelectionChanged; }
        }

        private async void RefreshTools_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("فحص الأدوات المدمجة",
                "سيتم فحص وجود ملفات الأدوات داخل مجلد Tools فقط. لن يتم الاتصال بأي هاتف ولن تتغير أي بيانات.",
                async token => PhoneToolResult.SuccessResult(await Task.Run(() => _service.GetToolStatus(), token)));
        }

        private async void ReadAndroid_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("قراءة معلومات Android",
                "سيقرأ البرنامج خصائص Android العامة والرقم التسلسلي وحالة البطارية والحرارة والذاكرة والتخزين ومعلومات الشبكة المتاحة عبر ADB. لا تُمسح أو تُعدّل بيانات الهاتف. يتطلب ذلك تفعيل USB debugging والموافقة على هذا الكمبيوتر.",
                async token =>
                {
                    var result = await _service.ReadAndroidDetailsAsync(token, AppendOutput);
                    if (result.Success)
                    {
                        _lastDevice = _service.LastDetectedAndroidInfo;
                        btnCreateServiceTicket.IsEnabled = _lastDevice != null;
                        ShowDeviceInfo(_lastDevice);
                    }
                    return result;
                });
        }

        // يعرض ملخص الجهاز المكتشف في بطاقات «معلومات الهاتف» تحت التبويبات.
        private void ShowDeviceInfo(AndroidDeviceInfo info)
        {
            if (info == null) return;
            txtInfoModel.Text = ShowValue(info.Model);
            txtInfoManufacturer.Text = ShowValue(info.Manufacturer);
            txtInfoAndroid.Text = ShowValue(info.AndroidVersion);
            txtInfoSerial.Text = ShowValue(info.SerialNumber);
            txtInfoProcessor.Text = ShowValue(info.ProcessorFamily);
            var battery = FirstBatteryLine(info.BatterySummary);
            txtInfoBattery.Text = ShowValue(battery);
        }

        private static string ShowValue(string value)
        {
            return String.IsNullOrWhiteSpace(value) ? "غير متاح" : value.Trim();
        }

        private static string FirstBatteryLine(string summary)
        {
            if (String.IsNullOrWhiteSpace(summary)) return String.Empty;
            var lines = summary.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                if (line.IndexOf("level", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var value = line.Replace("level:", String.Empty).Replace("level", String.Empty).Trim();
                    return value.EndsWith("%", StringComparison.Ordinal) ? value : value + "%";
                }
            }
            return lines.Length > 0 ? lines[0].Trim() : String.Empty;
        }

        private async void DisableSwipeLock_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("إزالة شاشة السحب (لا يتجاوز PIN)",
                "سيتصل البرنامج بالهاتف عبر ADB وينتظر حتى يظهر كجهاز مصرّح (اضغط «موافق» على نافذة «السماح بتصحيح USB» إن ظهرت)، ثم يوقظ الشاشة ويحاول إزاحة شاشة القفل وينفّذ أمر Android الرسمي (locksettings set-disabled true)، ثم يتحقق من الحالة الفعلية بأمر locksettings get-disabled ولا يعتبر العملية ناجحة إلا إذا أعاد الهاتف true. تنبيه صريح: هذا الأمر لا يزيل القفل الآمن (PIN أو النمط أو كلمة المرور) ولا يتجاوزه — إن كان الهاتف محمياً بقفل آمن فسينتهي التقرير برفض واضح. للعميل الذي نسي رمزه: الحلول الرسمية هي إدخال الرمز أو استرداد الحساب من الشركة المصنّعة، وإلا فإعادة ضبط المصنع (Fastboot) التي تمسح كل البيانات وقد تزيل قفل الشاشة المحلي، لكنها لا تضمن إزالة حماية FRP وقد يطلب Android حساب Google السابق بعد إعادة الضبط.",
                token => _service.DisableSwipeLockscreenAsync(token, AppendOutput));
        }

        private async void ReadNetwork_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("فحص الشبكة و4G",
                "سيقرأ اسم مشغل الشبكة ونوع الاتصال الحالي وبعض بيانات خدمة الهاتف عبر ADB. قد لا تعرض بعض الشركات كل الحقول. لن يغيّر وضع الشبكة أو إعدادات الشريحة.",
                token => _service.ReadNetworkAsync(token, AppendOutput));
        }

        private async void OpenApn_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("فتح إعدادات APN",
                "سيرسل البرنامج أمراً لفتح صفحة نقاط الوصول APN على الهاتف. لن يضيف أو يغيّر أي نقطة وصول بنفسه، ويمكنك مراجعة الإعدادات على شاشة الهاتف.",
                token => _service.OpenApnAsync(token));
        }

        private async void OpenRadioInfo_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("فتح RadioInfo",
                "سيحاول فتح شاشة معلومات الهاتف/اختبار الشبكة RadioInfo. توافر الشاشة يعتمد على إصدار Android والشركة. لن يغيّر نوع الشبكة تلقائياً.",
                token => _service.OpenRadioInfoAsync(token));
        }

        private async void ForgotPasscodeGuide_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("إرشادات استعادة الوصول الرسمية",
                "سيعرض البرنامج خيارات الاستعادة الرسمية عند نسيان رمز القفل فقط. لن يجرّب رموزاً أو يستغل ثغرات أو يعطّل الحماية. قد تتطلب إجراءات الشركة المصنّعة إثبات الملكية أو إعادة ضبط المصنع، وقد تمسح بيانات الهاتف نهائياً.",
                token =>
                {
                    const string guidance = "عند نسيان رمز قفل الهاتف:\n\n" +
                        "1) استخدم حساب الشركة المصنّعة أو وسائل استرداد الحساب الرسمية المرتبطة بالجهاز.\n" +
                        "2) راجع تعليمات الدعم الرسمية لطراز الجهاز واحتفظ بإثبات الملكية.\n" +
                        "3) إذا لم يوجد خيار استرداد يحافظ على البيانات، فقد تكون إعادة ضبط المصنع الرسمية هي الخيار المتاح، وهي تمسح بيانات المستخدم.\n" +
                        "4) بعد إعادة الضبط، قد يطلب Android حساب Google السابق بسبب حماية FRP؛ استخدم بيانات الحساب الأصلي أو دعم الشركة مع إثبات الشراء.\n\n" +
                        "لا توفر هذه الشاشة تجاوز PIN أو النمط أو كلمة المرور أو قفل التنشيط، ولا تستخرج بيانات القفل.";
                    MessageBox.Show(this, guidance, "استعادة الوصول دون تجاوز الحماية", MessageBoxButton.OK, MessageBoxImage.Information);
                    return Task.FromResult(PhoneToolResult.SuccessResult("تم عرض إرشادات الاستعادة الرسمية؛ لم يُرسل أي أمر إلى الهاتف."));
                });
        }

        private async void RebootRecovery_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("إعادة التشغيل إلى Recovery",
                "سيُعاد تشغيل الهاتف إلى بيئة Recovery. لن يتم مسح البيانات بمجرد إعادة التشغيل، لكن بعض خيارات Recovery مثل Wipe data قد تمسحها إذا اخترتها يدوياً. احفظ عملك وتأكد من أن الهاتف متصل ومصرح عبر ADB.",
                token => _service.RebootRecoveryAsync(token));
        }

        private async void RebootBootloader_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("إعادة التشغيل إلى Bootloader",
                "سيُعاد تشغيل الهاتف إلى Bootloader/Download/Fastboot بحسب الشركة. لا يمسح الأمر البيانات بحد ذاته، لكن أوامر التفليش أو المسح اللاحقة قد تتلف النظام أو تحذف الملفات.",
                token => _service.RebootBootloaderAsync(token));
        }

        private async void CreateTicket_Click(object sender, RoutedEventArgs e)
        {
            if (_lastDevice == null) return;
            await RunConfirmedAsync("إنشاء طلب صيانة",
                "سيُفتح محرر طلب صيانة جديد ويُعبّأ بمعلومات الموديل والرقم التسلسلي التي قرأها ADB. لن يتم حفظ الطلب إلا بعد مراجعتك والضغط على حفظ.",
                token =>
                {
                    DeviceServiceOrderRequested?.Invoke(_lastDevice, "طلب صيانة من شاشة برمجة الجوال بعد فحص USB.");
                    return Task.FromResult(PhoneToolResult.SuccessResult("تم فتح محرر طلب الصيانة للمراجعة."));
                });
        }

        private async void BackupAndroid_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("نسخ Android الاحتياطي",
                "سينسخ البرنامج مجلدات DCIM وDownload وDocuments من الهاتف إلى مجلد العميل على الكمبيوتر. قد تحتوي هذه المجلدات على صور ومستندات شخصية؛ احفظ النسخة في مكان آمن ولا تشاركها دون إذن المالك. لا يحذف الأمر الملفات من الهاتف.",
                token => _service.BackupAndroidAsync(txtCustomerName.Text, token, AppendOutput));
        }

        private async void RestoreAndroid_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("استعادة نسخة Android",
                "سينسخ البرنامج مجلدات DCIM وDownload وDocuments من مجلد العميل على الكمبيوتر إلى الهاتف، وقد يستبدل ملفات ذات أسماء متطابقة. راجع مصدر النسخة والعميل قبل التنفيذ. لا يستخدم هذا الإجراء لتجاوز قفل الشاشة.",
                token => _service.RestoreAndroidAsync(txtCustomerName.Text, token, AppendOutput));
        }

        private async void InstallApk_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("تثبيت تطبيق APK",
                "سيُطلب منك اختيار ملف APK ثم يرسل ADB أمر install -r لتثبيته أو تحديثه. ثبّت فقط ملفاً موثوقاً ومناسباً لطراز الهاتف؛ التطبيقات قد تطلب صلاحيات للوصول إلى بيانات الجهاز.",
                token =>
                {
                    var dialog = new OpenFileDialog { Filter = "Android APK (*.apk)|*.apk", CheckFileExists = true, Multiselect = false };
                    if (dialog.ShowDialog(this) != true) return Task.FromResult(PhoneToolResult.Cancelled("لم يتم اختيار ملف APK."));
                    return _service.InstallApkAsync(dialog.FileName, token, AppendOutput);
                });
        }

        private async void UninstallPackage_Click(object sender, RoutedEventArgs e)
        {
            var packageName = txtPackageName.Text.Trim();
            if (String.IsNullOrWhiteSpace(packageName))
            {
                MessageBox.Show(this, "اضغط «البحث عن التطبيقات المثبّتة» أولاً واختر التطبيق الذي تريد إزالته من القائمة.", "إزالة تطبيق", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            await RunConfirmedAsync("إزالة تطبيق Android",
                "سيحاول ADB تنفيذ pm uninstall --user 0 للحزمة " + packageName + ". ستُزال الحزمة لهذا المستخدم فقط، وقد تتوقف وظيفة التطبيق أو ميزة مرتبطة به؛ بعض حزم النظام لا يمكن إزالتها وقد يؤدي تعطيلها إلى خلل. لا تدخل أسماء الإعدادات أو الهاتف أو واجهة النظام أو مزودي النظام. لن ينفذ البرنامج إزالة جماعية؛ تحقق من اسم الحزمة قبل الموافقة.",
                token => _service.UninstallPackageAsync(packageName, token, AppendOutput));
        }

        private async void BrowseApps_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("قراءة قائمة التطبيقات المثبّتة",
                "سيقرأ البرنامج قائمة التطبيقات المثبّتة على الهاتف عبر ADB (pm list packages) لعرضها في نافذة اختيار مع بحث فوري. القراءة فقط ولا تمسّ أي تطبيق.",
                async token =>
                {
                    var result = await _service.ListInstalledAppsAsync(token, AppendOutput);
                    if (!result.Success) return result;
                    var rows = (result.Output ?? String.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                    var picker = new AppPickerWindow(rows, txtSelectedApp.Text) { Owner = this };
                    if (picker.ShowDialog() == true && !String.IsNullOrWhiteSpace(picker.SelectedPackage))
                    {
                        txtPackageName.Text = picker.SelectedPackage;
                        txtSelectedApp.Text = picker.SelectedPackage;
                    }
                    return PhoneToolResult.SuccessResult("عدد التطبيقات المعروضة: " + rows.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                });
        }

        private async void DiagnosticReport_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("إنشاء تقرير فحص",
                "سيقرأ البرنامج معلومات البطارية والحرارة والذاكرة والتخزين والمشغل ونوع الشبكة، ثم يحفظ تقريراً نصياً في مجلد العميل على الكمبيوتر. قد يتضمن التقرير معلومات تعريفية للجهاز؛ احتفظ به بسرية.",
                token => _service.CreateDiagnosticReportAsync(txtCustomerName.Text, token, AppendOutput));
        }

        private async void OpenReport_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("فتح التقرير للطباعة",
                "سيتم فتح آخر تقرير فحص محفوظ في المفكرة. لن يتم إرسال الطباعة تلقائياً؛ راجع محتوى التقرير ثم اختر طباعة من المفكرة عند رغبتك.",
                token => _service.OpenLastDiagnosticReport());
        }

        private async void Screenshot_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("تصوير شاشة الهاتف",
                "سيأخذ البرنامج لقطة للشاشة الحالية عبر screencap وينقلها إلى مجلد العميل على الكمبيوتر. قد تظهر في اللقطة إشعارات أو بيانات شخصية؛ لا تشاركها دون إذن صاحب الجهاز.",
                token => _service.CaptureScreenshotAsync(txtCustomerName.Text, token, AppendOutput));
        }

        private async void ScreenRecord_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("تسجيل شاشة الهاتف",
                "سيبدأ تسجيل شاشة الهاتف لمدة 30 ثانية ثم ينقل ملف MP4 إلى مجلد العميل. قد يسجل التسجيل إشعارات أو معلومات حساسة. يمكن إلغاء الأمر، وتحتاج مساحة كافية على الهاتف والكمبيوتر.",
                token => _service.RecordScreenAsync(txtCustomerName.Text, 30, token, AppendOutput));
        }

        private async void Sideload_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("تحديث رسمي عبر Recovery sideload",
                "سيُطلب منك اختيار حزمة تحديث ZIP ثم يرسل ADB sideload إلى Recovery. الحزمة غير الصحيحة أو المعدلة قد تفشل في التثبيت أو تعطل النظام. استخدم فقط تحديثاً رسمياً مطابقاً لطراز الهاتف وإصداره، ووصل الشاحن ولا تفصل الكابل أثناء التثبيت.",
                token =>
                {
                    var dialog = new OpenFileDialog { Filter = "Recovery update (*.zip)|*.zip", CheckFileExists = true, Multiselect = false };
                    if (dialog.ShowDialog(this) != true) return Task.FromResult(PhoneToolResult.Cancelled("لم يتم اختيار حزمة تحديث."));
                    return _service.SideloadUpdateAsync(dialog.FileName, token, AppendOutput);
                });
        }

        private async void ReadFastboot_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("فحص Fastboot",
                "سيقرأ البرنامج قائمة الأجهزة وProduct وحالتي unlocked وsecure المتاحتين في Bootloader. هذه قراءة فقط ولا تنفذ أي مسح أو تفليش.",
                token => _service.ReadFastbootDetailsAsync(token, AppendOutput));
        }

        private async void FastbootFormat_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("التحقق من جهاز Fastboot قبل المسح",
                "سيبدأ أولاً بفحص جهاز Fastboot وقراءة رقمه التسلسلي وProduct فقط. بعد ظهور بيانات الجهاز سيُطلب تأكيدان إضافيان منفصلان لمسح البيانات. لن يحدث مسح في هذه المرحلة.",
                async token =>
                {
                    var detected = await _service.ReadFastbootDetailsAsync(token, AppendOutput);
                    if (!detected.Success) return detected;
                    AppendOutput("تم اكتشاف الجهاز المراد مسحه:\n" + detected.Output);
                    var first = MessageBox.Show(this,
                        "التأكيد الأول للمسح:\n" + detected.Output + "\n\nfastboot -w سيمسح بيانات المستخدم والذاكرة المؤقتة وقد يحذف الملفات والصور نهائياً. هل تريد المتابعة إلى التأكيد النهائي؟",
                        "تحذير مسح Fastboot", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                    if (first != MessageBoxResult.Yes) return PhoneToolResult.Cancelled("أُلغي المسح بعد التأكيد الأول.");
                    var second = MessageBox.Show(this, "هل أنت متأكد من المتابعة الآن ومسح الجهاز ذي الرقم " + detected.DeviceSerial + "؟", "التأكيد النهائي للمسح", MessageBoxButton.YesNo, MessageBoxImage.Stop);
                    if (second != MessageBoxResult.Yes) return PhoneToolResult.Cancelled("أُلغي المسح قبل التنفيذ.");
                    txtOperationStatus.Text = "جارٍ التحقق من الرقم التسلسلي ثم تنفيذ fastboot -w...";
                    return await _service.FormatFastbootAsync(detected.DeviceSerial, token, AppendOutput);
                });
        }

        private async void FactoryResetFastboot_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("التحقق من جهاز Fastboot قبل إعادة ضبط المصنع",
                "إعادة ضبط المصنع تمسح بيانات المستخدم مثل الصور وجهات الاتصال والتطبيقات والرسائل وإعدادات قفل الشاشة المحلية. لا تضمن إزالة حماية FRP، وقد يطلب Android حساب Google السابق بعد إعادة الضبط. لا يمكن التراجع. سيبدأ البرنامج بفحص جهاز Fastboot وقراءة الرقم التسلسلي ثم يطلب تأكيدين إضافيين.",
                async token =>
                {
                    var detected = await _service.ReadFastbootDetailsAsync(token, AppendOutput);
                    if (!detected.Success) return detected;
                    AppendOutput("تم اكتشاف الجهاز المراد إعادة ضبطه:\n" + detected.Output);
                    var first = MessageBox.Show(this,
                        "التأكيد الأول لإعادة ضبط المصنع:\n" + detected.Output + "\n\nسيتم مسح userdata وcache نهائياً. قد يُزال قفل الشاشة المحلي، لكن قد تبقى حماية FRP ويُطلب حساب Google السابق عند الإعداد. هل تريد المتابعة إلى التأكيد النهائي؟",
                        "تحذير إعادة ضبط المصنع", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                    if (first != MessageBoxResult.Yes) return PhoneToolResult.Cancelled("أُلغيت إعادة الضبط بعد التأكيد الأول.");
                    var second = MessageBox.Show(this, "هل أنت متأكد من المتابعة الآن وإعادة ضبط الجهاز ذي الرقم " + detected.DeviceSerial + "؟", "التأكيد النهائي", MessageBoxButton.YesNo, MessageBoxImage.Stop);
                    if (second != MessageBoxResult.Yes) return PhoneToolResult.Cancelled("أُلغيت إعادة الضبط قبل التنفيذ.");
                    txtOperationStatus.Text = "جارٍ التحقق من الرقم التسلسلي ثم مسح userdata وcache...";
                    return await _service.FactoryResetFastbootAsync(detected.DeviceSerial, token, AppendOutput);
                });
        }

        private async void FactoryResetAdb_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("إعادة ضبط المصنع عبر ADB",
                "إعادة ضبط المصنع تمسح بيانات المستخدم وإعدادات قفل الشاشة المحلية. لا تضمن إزالة حماية FRP، وقد يطلب Android حساب Google السابق بعد إعادة الضبط. الطريقة الثانية تعمل إذا كان الهاتف يسمح بتصحيح USB مصرّحاً. إن رفض الهاتف الأمر استخدم «إعادة ضبط المصنع (Fastboot)».",
                token => _service.FactoryResetAdbAsync(token, AppendOutput));
        }

        private async void LaunchScrcpy_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("عرض شاشة الهاتف والتحكم بها",
                "سيتم تشغيل scrcpy من مجلد Tools\\Scrcpy في نافذة مستقلة لعرض شاشة Android والتحكم بالماوس والكيبورد. يتطلب USB debugging وموافقة الهاتف. لا يُتجاوز قفل الشاشة ولا تُقرأ رموزه.",
                token => _service.LaunchScrcpyAsync());
        }

        private async void ReadIos_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("قراءة معلومات iPhone / iPad",
                "سيشغّل libimobiledevice ideviceinfo لقراءة معلومات الجهاز عبر USB. يجب فتح الجهاز والموافقة على الوثوق بهذا الكمبيوتر. لن تتم محاولة تخطي رمز القفل أو قفل التنشيط.",
                token => _service.ReadIosInfoAsync(token, AppendOutput));
        }

        private async void IosDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("تشخيص iPhone / iPad",
                "سيشغّل idevicediagnostics diagnostics لطلب معلومات تشخيصية يتيحها نظام iOS بعد الوثوق بهذا الكمبيوتر. قد يرفض الجهاز بعض البيانات حسب الإصدار؛ لن ينفذ إعادة تشغيل أو تغيير إعدادات.",
                token => _service.ReadIosDiagnosticsAsync(token, AppendOutput));
        }

        private async void BackupIos_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("نسخ iPhone / iPad احتياطياً",
                "سيستخدم idevicebackup2 لإنشاء نسخة احتياطية محلية داخل مجلد العميل. قد تتطلب العملية فتح الهاتف والوثوق بالكمبيوتر ومساحة تخزين كافية، وقد لا تشمل بيانات محمية أو غير متاحة عبر واجهات Apple. لن تتجاوز رمز القفل أو قفل التنشيط.",
                token => _service.BackupIosAsync(txtCustomerName.Text, token, AppendOutput));
        }

        private async void LaunchHeimdall_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("تشغيل Heimdall لسامسونج",
                "سيتم فتح Heimdall Frontend/CLI. لا يبدأ التفليش تلقائياً؛ اختيار ملفات خاطئة أو bootloader غير متوافق أو انقطاع USB/الطاقة قد يتسبب في تعطيل الهاتف. تحقق من رقم الطراز وملفات firmware ومخطط PIT قبل بدء التفليش داخل الأداة.",
                token => _service.LaunchHeimdallAsync());
        }


        private async void ApplyApn_Click(object sender, RoutedEventArgs e)
        {
            var selected = cmbApnProfile.SelectedItem as ComboBoxItem;
            var code = selected == null || selected.Tag == null ? String.Empty : selected.Tag.ToString();
            var profile = PhoneProgrammingService.GetApnProfile(code);
            if (profile == null)
            {
                MessageBox.Show(this, "اختر شبكة APN صحيحة.", "إعداد APN", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var details = "سيحاول البرنامج أولاً إضافة نقطة الوصول مباشرة عبر content insert إلى content://telephony/carriers. قد يمنع Android ذلك لعدم توفر صلاحية WRITE_APN_SETTINGS. عند الرفض سيفتح محرر ACTION_INSERT ويرسل الحقول الإضافية التي تدعمها بعض واجهات الشركات. قد تتجاهل واجهة AOSP هذه الحقول؛ راجع القيم واحفظها يدوياً إن لزم. لن تُمسح بيانات ولا يُغيّر APN الافتراضي تلقائياً.\n\n" +
                "الشبكة: " + profile.Name + "\nAPN: " + profile.Apn + "\nالمستخدم: " + (String.IsNullOrEmpty(profile.User) ? "فارغ" : profile.User) +
                "\nكلمة المرور: " + (String.IsNullOrEmpty(profile.Password) ? "فارغة" : profile.Password) +
                "\nMCC/MNC: " + (String.IsNullOrEmpty(profile.Mcc) ? "حسب الشريحة" : profile.Mcc + "/" + profile.Mnc);
            await RunConfirmedAsync("إعداد APN - " + profile.Name, details,
                token => _service.ConfigureApnAsync(profile, token, AppendOutput));
        }

        private async void ApnGuide_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("عرض دليل APN و4G لشبكات اليمن",
                "سيعرض البرنامج دليلاً إرشادياً محلياً لقيم APN الشائعة وكود فحص الشبكة. فتح الدليل لا يرسل أو يغيّر إعدادات الهاتف. القيم غير الرسمية يجب تأكيدها من مزود الخدمة قبل تطبيقها.",
                token =>
                {
                    ShowApnGuide();
                    return Task.FromResult(PhoneToolResult.SuccessResult("تم فتح دليل APN و4G."));
                });
        }

        private void ShowApnGuide()
        {
            var window = new Window
            {
                Title = "دليل إعدادات APN و4G لشبكات اليمن",
                Width = 760, Height = 680, MinWidth = 560, MinHeight = 480,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this, FlowDirection = FlowDirection.RightToLeft,
                Background = (Brush)FindResource("AppBackgroundBrush"), FontFamily = new FontFamily("Segoe UI")
            };
            var root = new DockPanel { Margin = new Thickness(14) };
            var close = new Button { Content = "إغلاق الدليل", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(4), HorizontalAlignment = HorizontalAlignment.Left };
            close.Click += (s, args) => window.Close();
            DockPanel.SetDock(close, Dock.Bottom);
            root.Children.Add(close);
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = "إعداد نقاط الوصول واختيار شبكة 4G", FontSize = 20, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("AppPrimaryBrush"), Margin = new Thickness(0, 0, 0, 10) });
            AddGuideSection(content, "يمن موبايل 4G", "اسم نقطة الوصول: Yemen Mobile 4G\nAPN: ymdata\nاسم المستخدم: ymdata\nكلمة المرور: ymdata\nاختيار LTE/4G يعتمد على الشريحة والطراز وتغطية الخدمة.");
            AddGuideSection(content, "سبأفون", "APN = internet. اترك بقية الحقول فارغة ما لم تزودك الشركة بقيم مختلفة. يمكن طلب إعدادات الإنترنت بإرسال كلمة Net إلى 6633 وفق تعليمات الشركة.");
            AddGuideSection(content, "YOU", "تعرض إرشادات الخدمة APN باسم YOU-DATA، ويُترك اسم المستخدم وكلمة المرور فارغين ما لم توجّه الشركة بخلاف ذلك. قد تحتاج الشريحة إلى تفعيل/استبدال لتعمل خدمة 4G.");
            AddGuideSection(content, "واي (Y / Y Telecom)", "قيمة Internet.ytel متداولة وغير مؤكدة من مصدر رسمي. لا تستبدل إعداداً موجوداً إلا بعد تأكيد القيمة من دعم الشركة.");
            AddGuideSection(content, "قائمة اختبار الهاتف", "كود معلومات الهاتف: *#*#4636#*#*\nقد لا يعمل على بعض إصدارات Android أو الشركات. تجنب تغيير نمط الشبكة إلى LTE only دون معرفة أثره على المكالمات.");
            content.Children.Add(new TextBlock
            {
                Text = "المعالج الذي جرى اكتشافه: " + (_lastDevice == null ? "لم يتم فحص جهاز" : _lastDevice.ProcessorFamily) + ". معرفة المعالج وحدها لا تثبت دعم ترددات 4G؛ يجب التحقق من طراز الهاتف وترددات الشبكة.",
                TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("AppMutedBrush"), Margin = new Thickness(3, 8, 3, 12)
            });
            scroll.Content = content;
            root.Children.Add(scroll);
            window.Content = root;
            window.ShowDialog();
        }

        private void AddGuideSection(Panel parent, string title, string text)
        {
            var border = new Border
            {
                Background = Brushes.White, BorderBrush = (Brush)FindResource("AppBorderBrush"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7),
                Padding = new Thickness(11), Margin = new Thickness(0, 0, 0, 9)
            };
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Bold, FontSize = 15, Foreground = (Brush)FindResource("AppPrimaryBrush"), Margin = new Thickness(0, 0, 0, 5) });
            stack.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("AppTextBrush"), Margin = new Thickness(0, 0, 0, 2) });
            border.Child = stack;
            parent.Children.Add(border);
        }

        private async void CreateRecoveryTicket_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("إنشاء تذكرة خدمة لاستعادة الملفات",
                "سيفتح محرر طلب صيانة جديد بعنوان استعادة الصور والملفات. يمكنك إدخال العميل والتكلفة والتفاصيل قبل الحفظ. لا يبدأ هذا الزر عملية استعادة جديدة.",
                token =>
                {
                    DeviceServiceOrderRequested?.Invoke(_lastDevice, "طلب خدمة: استعادة الصور والملفات المحذوفة من بطاقة ذاكرة أو وحدة USB باستخدام PhotoRec. لا تحفظ النتائج على وسيط المصدر.");
                    return Task.FromResult(PhoneToolResult.SuccessResult("تم فتح محرر تذكرة الاستعادة."));
                });
        }

        private async void LaunchPhotoRec_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("استعادة الملفات عبر PhotoRec",
                "سيتم فتح PhotoRec لاستعادة الملفات من قرص/بطاقة ذاكرة تحددها بنفسك. لا تحفظ الملفات المستعادة على المصدر نفسه حتى لا تُكتب فوق البيانات. تشغيل الأداة قد يطلب صلاحيات المسؤول لقراءة الأقراص منخفضة المستوى.",
                token => _service.LaunchPhotoRecAsync());
        }

        // ==================================================================
        // تبويب الشبكة و 4G — تشخيص وإصلاح وإدارة APN وWi-Fi
        // ==================================================================

        private async void DiagnoseNetwork_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("تشخيص شبكة عميق",
                "قراءة فقط: سيتم فحص حالة الشريحة والمشغّل ووضع الطيران ووضع الشبكة وقوة الإشارة وAPN المفعّل وسجل الراديو، ثم عرض السبب الأرجح والخطوات بالعربية. لن يتغيّر أي إعداد في الهاتف.",
                token => _service.DiagnoseNetworkAsync(token, AppendOutput));
        }

        private async void TestConnectivity_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("اختبار اتصال فعلي",
                "سيقرأ حالة اتصال البيانات ثم يرسل 3 نبضات إلى خادم DNS عالمي لاختبار وصول الإنترنت فعلياً. الاختبار آمن ولا يغيّر أي إعداد.",
                token => _service.TestConnectivityAsync(token, AppendOutput));
        }

        private async void EnableData_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("تفعيل بيانات الجوال",
                "سيُرسل الأمر svc data enable لتفعيل بيانات الجوال ثم يتحقق من الحالة. لن تُحذف أو تُغيَّر أي بيانات؛ إن كان الاشتراك موقوفاً عند المزود لن ينفع التفعيل.",
                token => _service.SetMobileDataAsync(true, token, AppendOutput));
        }

        private async void CycleAirplane_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("إعادة تسجيل الشبكة (دورة وضع الطيران)",
                "سيُفعّل وضع الطيران ثم يُطفئه لإجبار الهاتف على إعادة البحث عن الشبكة — سيختفي الاتصال لثوانٍ. لا تُمسح أي بيانات. إن منع الجهاز بثّ وضع الطيران يظهر تنبيه واضح في التقرير.",
                token => _service.CycleAirplaneModeAsync(token, AppendOutput));
        }

        private async void ForceLte_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("فرض وضع 4G فقط",
                "سيضبط إعداد وضع الشبكة على LTE فقط ثم يعيد تسجيل الشبكة ويتحقق من النوع الفعلي. بعض الأجهزة (خاصة بعض موديلات سامسونج) تتجاهل هذا الإعداد؛ يظهر ذلك صراحة في التقرير ولا يُخفي.",
                token => _service.SetPreferredNetworkModeAsync(11, "وضع 4G فقط", token, AppendOutput));
        }

        private async void ForceAutoNetwork_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("وضع تلقائي يسمح بـ4G",
                "سيضبط وضع الشبكة على الوضع التلقائي الذي يسمح بـ4G مع الهبوط إلى 3G/2G حسب التغطية، ثم يعيد التسجيل ويتحقق. هذا الخيار آمن للاستخدام اليومي.",
                token => _service.SetPreferredNetworkModeAsync(9, "تلقائي يسمح بـ4G", token, AppendOutput));
        }

        private async void ResetNetworkMode_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("إعادة وضع الشبكة الافتراضي",
                "سيحذف إعدادات وضع الشبكة المكتوبة سابقاً ليعود الجهاز لوضعه التلقائي الأصلي ثم يعيد تسجيل الشبكة. لا تُمسح بيانات.",
                token => _service.ResetPreferredNetworkModeAsync(token, AppendOutput));
        }

        private async void ListApns_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("قراءة كل نقاط الوصول APN",
                "قراءة فقط: سيتم عرض كل نقاط الوصول المكتوبة في الجوال مع تحديد النقطة المفعّلة حالياً. لن يُغيَّر شيء.",
                token => _service.ListApnsAsync(token, AppendOutput));
        }

        private async void PickApn_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("تفعيل APN من القائمة",
                "سيتم قراءة قائمة نقاط الوصول ثم فتح نافذة اختيار؛ بعد اختيارك سُفعّل النقطة المختارة كافتراضية ويتضح التحقق من النتيجة. يُغيَّر APN المفعّل فقط دون حذف أي نقطة.",
                async token =>
                {
                    var list = await _service.ListApnsAsync(token, AppendOutput);
                    if (!list.Success) return list;
                    var rows = _service.LastApnRows;
                    if (rows == null || rows.Count == 0) return PhoneToolResult.Failed("لا توجد نقاط وصول لعرضها.");
                    var display = rows.Select(FormatApnRow).ToList();
                    var picker = new AppPickerWindow(display, String.Empty,
                        "تفعيل نقطة وصول (APN)", "نقاط الوصول المتاحة",
                        "اختر النقطة التي تريد جعلها افتراضية ثم اضغط «اختيار».",
                        "تفعيل النقطة", "عدد نقاط الوصول: ", "لا توجد نقاط وصول للعرض.",
                        "اختر نقطة وصول من القائمة أولاً.") { Owner = this };
                    if (picker.ShowDialog() != true) return PhoneToolResult.Cancelled("أُلغي اختيار نقطة الوصول.");
                    var id = ParseApnId(picker.SelectedPackage);
                    if (id <= 0) return PhoneToolResult.Failed("تعذّر تحديد النقطة المختارة.");
                    return await _service.ActivateApnAsync(id, token, AppendOutput);
                });
        }

        private async void AddApn_Click(object sender, RoutedEventArgs e)
        {
            var editor = new ApnEditorWindow(null) { Owner = this };
            if (editor.ShowDialog() != true || editor.Entry == null) return;
            var entry = editor.Entry;
            await RunConfirmedAsync("إضافة APN: " + entry.Name,
                "سيُضاف الوصف الجديد إلى جدول APN عبر content insert ثم يُفعَّل تلقائياً إن سمح النظام. إن منع النظام الإدراج (صلاحية WRITE_APN_SETTINGS محظورة) يُفتح محرر APN الرسمي في الجوال بالقيم نفسها لحفظها يدوياً. لن تُحذف نقاط موجودة.",
                token => _service.SaveApnAsync(entry, token, AppendOutput));
        }

        private async void EditApn_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("تعديل نقطة وصول (APN)",
                "سيتم قراءة القائمة ثم فتح نافذة الاختيار ومحرر بالقيم الحالية؛ بعد الحفظ تُحدَّث النقطة في الجوال. تعديل حقول نقطة موجودة فقط دون حذف أو إضافة.",
                async token =>
                {
                    var list = await _service.ListApnsAsync(token, AppendOutput);
                    if (!list.Success) return list;
                    var id = await PickApnIdAsync("تعديل نقطة وصول", "اختر النقطة التي تريد تعديلها.");
                    if (id < 0) return PhoneToolResult.Cancelled("أُلغي التعديل.");
                    if (id == 0) return PhoneToolResult.Failed("تعذّر تحديد النقطة المختارة.");
                    var entry = (_service.LastApnRows ?? new List<PhoneApnEntry>()).FirstOrDefault(x => x.Id == id);
                    if (entry == null) return PhoneToolResult.Failed("تعذّر قراءة بيانات النقطة المختارة.");
                    var editor = new ApnEditorWindow(entry) { Owner = this };
                    if (editor.ShowDialog() != true || editor.Entry == null) return PhoneToolResult.Cancelled("أُلغي حفظ التعديلات.");
                    return await _service.SaveApnAsync(editor.Entry, token, AppendOutput);
                });
        }

        private async void DeleteApn_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("حذف نقطة وصول (APN)",
                "سيتم قراءة القائمة ثم فتح نافذة الاختيار؛ بعد اختيارك تظهر رسالة تأكيد إضافية قبل الحذف النهائي للنقطة المختارة. لا يُحذف إلا ما تختاره أنت.",
                async token =>
                {
                    var list = await _service.ListApnsAsync(token, AppendOutput);
                    if (!list.Success) return list;
                    var id = await PickApnIdAsync("حذف نقطة وصول", "اختر النقطة التي تريد حذفها نهائياً.");
                    if (id < 0) return PhoneToolResult.Cancelled("أُلغي الحذف.");
                    if (id == 0) return PhoneToolResult.Failed("تعذّر تحديد النقطة المختارة.");
                    var entry = (_service.LastApnRows ?? new List<PhoneApnEntry>()).FirstOrDefault(x => x.Id == id);
                    var label = entry == null ? ("#" + id) : (entry.Name + " (" + entry.Apn + ")");
                    var answer = MessageBox.Show(this,
                        "سيُحذف هذا الوصف نهائياً من الجوال:\n\n" + label + "\n\nهل تريد المتابعة؟",
                        "تأكيد الحذف", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                    if (answer != MessageBoxResult.Yes) return PhoneToolResult.Cancelled("أُلغي الحذف.");
                    return await _service.DeleteApnAsync(id, token, AppendOutput);
                });
        }

        private async void RestoreApns_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("استعادة APNs الافتراضية",
                "سيُنفَّذ أمر الاستعادة نفسه المستخدم في إعدادات الجوال (content delete على carriers/restore) لإعادة نقاط وصول المزود الأصلية. نقاطك المضافة يدوياً قد تُزال من الجدول. إن منع النظام يُفتح شاشة APN للاستعادة اليدوية. لا تُمسح بيانات أو حسابات.",
                token => _service.RestoreDefaultApnsAsync(token, AppendOutput));
        }

        private async void WifiDiagnose_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("فحص Wi-Fi",
                "قراءة فقط: حالة Wi-Fi، الشبكة المتصلة وقوة إشارة، الشبكات المحفوظة، والشبكات المحيطة بعد مسح. لن يتغيّر شيء.",
                token => _service.WifiDiagnoseAsync(token, AppendOutput));
        }

        private async void ToggleWifi_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("تشغيل/إيقاف Wi-Fi",
                "سيقرأ الحالة الحالية ثم يعكسها (تشغيل إن كان متوقفاً أو إيقاف إن كان مفعّلاً) ويتحقق من النتيجة. لا تُحذف شبكات محفوظة.",
                token => _service.ToggleWifiAsync(token, AppendOutput));
        }

        private async void ForgetWifi_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("نسيان شبكات Wi-Fi المحفوظة",
                "سيقرأ قائمة الشبكات المحفوظة وينسى كل واحدة منها عبر cmd wifi forget-network. تحذير: ستحتاج لإعادة إدخال كلمات مرور كل شبكة عند الاتصال بها لاحقاً. لا تُمسح بيانات أخرى.",
                token => _service.ForgetAllWifiAsync(token, AppendOutput));
        }

        private async void ResetNetwork_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("إعادة ضبط إعدادات الشبكة (قبل الإصلاح)",
                "خطوات معلنة بالترتيب مع تقرير بعد كل خطوة: 1) استعادة APNs إلى إعدادات المزود، 2) حذف إعدادات وضع الشبكة لتعود تلقائية، 3) نسيان شبكات Wi-Fi المحفوظة (ستُعاد كلمة مرورها لاحقاً)، 4) تفعيل بيانات الجوال، 5) دورة وضع الطيران لإعادة التسجيل. تحذير: لن تُحذف تطبيقات ولا ملفات ولا حسابات، لكن إعدادات الشبكة والشبكات المحفوظة ستعود للحالة الأصلية. اقتران Bluetooth لا يُعاد ضبطه هنا.",
                token => _service.ResetNetworkAsync(token, AppendOutput));
        }

        private async void FullNetworkRepair_Click(object sender, RoutedEventArgs e)
        {
            await RunConfirmedAsync("إصلاح شبكة كامل مع تقرير عربي",
                "تدرّج تلقائي: تشخيص الحالة ← إطفاء وضع الطيران إن كان مفعّلاً ← تفعيل البيانات إن كانت معطّلة ← ضبط وضع يسمح بـ4G إن كان يمنعه ← استعادة APN إن لم يوجد مفعّل ← إعادة تسجيل الشبكة ← اختبار نبضات إنترنت ← حكم نهائي بالعربية. كل خطوة تُبلَّغ بنجاحها أو فشلها بصراحة. لا تُمسح بيانات أو تطبيقات.",
                token => _service.FullNetworkRepairAsync(token, AppendOutput));
        }

        private static string FormatApnRow(PhoneApnEntry row)
        {
            var text = (String.IsNullOrWhiteSpace(row.Name) ? "(بدون اسم)" : row.Name) + " — " + row.Apn +
                (String.IsNullOrWhiteSpace(row.Numeric) ? String.Empty : " (" + row.Numeric + ")");
            if (row.IsCurrent) text = "✔ " + text;
            return text + "  |  #" + row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private async Task<int> PickApnIdAsync(string title, string hint)
        {
            var rows = _service.LastApnRows;
            if (rows == null || rows.Count == 0) return 0;
            var picker = new AppPickerWindow(rows.Select(FormatApnRow).ToList(), String.Empty,
                title, "نقاط الوصول المتاحة", hint, "اختيار النقطة", "عدد نقاط الوصول: ", "لا توجد نقاط وصول للعرض.",
                "اختر نقطة وصول من القائمة أولاً.") { Owner = this };
            if (picker.ShowDialog() != true) return -1;
            return ParseApnId(picker.SelectedPackage);
        }

        private static int ParseApnId(string selected)
        {
            if (String.IsNullOrWhiteSpace(selected)) return 0;
            var text = selected.Trim();
            if (text.StartsWith("#", StringComparison.Ordinal)) text = text.Substring(1);
            int id;
            return Int32.TryParse(text, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out id) ? id : 0;
        }

        private void CancelOperation_Click(object sender, RoutedEventArgs e)
        {
            if (_operationCts != null && !_operationCts.IsCancellationRequested)
            {
                _operationCts.Cancel();
                txtOperationStatus.Text = "تم إرسال طلب الإلغاء؛ جارٍ إيقاف العملية الخارجية...";
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e) { Close(); }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (_operationCts != null)
            {
                var answer = MessageBox.Show(this, "توجد عملية جارية. هل تريد إلغاءها وإغلاق شاشة برمجة الجوال؟", "عملية جارية", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes) { e.Cancel = true; return; }
                _closeAfterOperation = true;
                _operationCts.Cancel();
                e.Cancel = true;
                return;
            }
            base.OnClosing(e);
        }
    }

}
