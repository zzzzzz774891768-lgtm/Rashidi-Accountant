using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Rashidi.Accountant.Windows.Models;

namespace Rashidi.Accountant.Windows.Services
{
    /// <summary>
    /// Optional phone-service tools. All command execution is asynchronous, line-streamed,
    /// cancellable and time-bounded for low-memory Windows 7 x86 computers.
    /// </summary>
    public sealed class PhoneProgrammingService
    {
        private readonly string _root;
        private readonly DeviceToolsService _deviceTools;
        public AndroidDeviceInfo LastDetectedAndroidInfo { get; private set; }

        public PhoneProgrammingService()
            : this(AppDomain.CurrentDomain.BaseDirectory)
        {
        }

        internal PhoneProgrammingService(string baseDirectory)
        {
            _root = Path.GetFullPath(baseDirectory ?? AppDomain.CurrentDomain.BaseDirectory);
            _deviceTools = new DeviceToolsService(_root);
        }

        public string ToolsRoot { get { return Path.Combine(_root, "Tools"); } }
        public string CustomerRoot { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Rashidi Accountant", "Phone Jobs"); } }
        public string LastDiagnosticReportPath { get; private set; }

        public string GetToolStatus()
        {
            var lines = new List<string>();
            lines.Add(Status("ADB / Fastboot", FindTool("PlatformTools", "adb.exe") != null && FindTool("PlatformTools", "fastboot.exe") != null));
            lines.Add(Status("scrcpy", FindTool("Scrcpy", "scrcpy.exe") != null));
            lines.Add(Status("iOS libimobiledevice", FindTool("iOS", "ideviceinfo.exe") != null &&
                FindTool("iOS", "idevicediagnostics.exe") != null && FindTool("iOS", "idevicebackup2.exe") != null));
            lines.Add(Status("Heimdall", FindTool("Heimdall", "heimdall.exe") != null && FindTool("Heimdall", "heimdall-frontend.exe") != null));
            lines.Add(Status("PhotoRec", FindTool("Recovery", "qphotorec_win.exe") != null || FindTool("Recovery", "photorec_win.exe") != null));
            return String.Join(Environment.NewLine, lines);
        }

        public async Task<PhoneToolResult> ReadAndroidDetailsAsync(CancellationToken token, Action<string> output)
        {
            var properties = await RunAdbAsync("shell getprop", 20000, token, output).ConfigureAwait(false);
            if (!properties.Success) return properties;
            var battery = await RunAdbAsync("shell dumpsys battery", 15000, token, output).ConfigureAwait(false);
            var memory = await RunAdbAsync("shell dumpsys meminfo", 20000, token, output).ConfigureAwait(false);
            var storage = await RunAdbAsync("shell df /data", 15000, token, output).ConfigureAwait(false);
            var network = await RunAdbAsync("shell dumpsys telephony.registry", 20000, token, output).ConfigureAwait(false);
            var serialNumber = await GetAdbSerialAsync(token, output).ConfigureAwait(false);
            var board = ExtractProperty(properties.Output, "ro.board.platform");
            var hardware = ExtractProperty(properties.Output, "ro.hardware");
            LastDetectedAndroidInfo = new AndroidDeviceInfo
            {
                Model = ExtractProperty(properties.Output, "ro.product.model"),
                Manufacturer = ExtractProperty(properties.Output, "ro.product.manufacturer"),
                DeviceName = ExtractProperty(properties.Output, "ro.product.device"),
                BoardPlatform = board,
                Hardware = hardware,
                ProcessorFamily = DetectProcessor(board, hardware),
                AndroidVersion = ExtractProperty(properties.Output, "ro.build.version.release"),
                SerialNumber = serialNumber,
                BatterySummary = SafeOutput(battery)
            };
            var result = new StringBuilder();
            result.AppendLine("=== خصائص Android ===");
            AppendProperty(result, properties.Output, "ro.product.model", "الموديل");
            AppendProperty(result, properties.Output, "ro.product.manufacturer", "الشركة");
            AppendProperty(result, properties.Output, "ro.product.device", "اسم الجهاز");
            AppendProperty(result, properties.Output, "ro.board.platform", "منصة اللوحة");
            AppendProperty(result, properties.Output, "ro.hardware", "Hardware");
            AppendProperty(result, properties.Output, "ro.build.version.release", "إصدار Android");
            AppendProperty(result, properties.Output, "ro.build.version.sdk", "API Level");
            result.AppendLine("الرقم التسلسلي: " + serialNumber);
            result.AppendLine("\n=== البطارية والحرارة ===\n" + SafeOutput(battery));
            result.AppendLine("\n=== الذاكرة ===\n" + SafeOutput(memory));
            result.AppendLine("\n=== التخزين /data ===\n" + SafeOutput(storage));
            result.AppendLine("\n=== حالة الشبكة ===\n" + SelectNetworkLines(SafeOutput(network)));
            return PhoneToolResult.SuccessResult(result.ToString());
        }

        public async Task<PhoneToolResult> ReadNetworkAsync(CancellationToken token, Action<string> output)
        {
            var props = await RunAdbAsync("shell getprop", 20000, token, output).ConfigureAwait(false);
            if (!props.Success) return props;
            var registry = await RunAdbAsync("shell dumpsys telephony.registry", 20000, token, output).ConfigureAwait(false);
            var builder = new StringBuilder();
            AppendProperty(builder, props.Output, "gsm.operator.alpha", "المشغّل الحالي");
            AppendProperty(builder, props.Output, "gsm.sim.operator.alpha", "مشغّل الشريحة");
            AppendProperty(builder, props.Output, "gsm.operator.numeric", "رمز المشغّل الحالي");
            AppendProperty(builder, props.Output, "gsm.sim.operator.numeric", "رمز مشغّل الشريحة");
            AppendProperty(builder, props.Output, "gsm.network.type", "نوع الشبكة");
            AppendProperty(builder, props.Output, "gsm.data.network.type", "نوع شبكة البيانات");
            AppendProperty(builder, props.Output, "gsm.voice.network.type", "نوع شبكة المكالمات");
            builder.AppendLine(SelectNetworkLines(SafeOutput(registry)));
            return PhoneToolResult.SuccessResult(builder.ToString());
        }

        public async Task<PhoneToolResult> ReadFastbootDetailsAsync(CancellationToken token, Action<string> output)
        {
            var fastboot = FindTool("PlatformTools", "fastboot.exe");
            if (fastboot == null) return PhoneToolResult.Failed("أداة Fastboot غير متوفرة في Tools\\PlatformTools.");
            var devices = await RunProcessAsync(fastboot, "devices", 15000, token, output).ConfigureAwait(false);
            if (!devices.Success) return devices;
            var rows = SafeOutput(devices).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries)).Where(parts => parts.Length >= 2).ToList();
            if (rows.Count != 1) return PhoneToolResult.Failed(rows.Count == 0 ? "لا يوجد جهاز في وضع Fastboot." : "يوجد أكثر من جهاز Fastboot؛ اترك جهازاً واحداً فقط.");
            var serial = rows[0][0];
            var product = await RunProcessAsync(fastboot, "-s " + Quote(serial) + " getvar product", 15000, token, output).ConfigureAwait(false);
            var unlocked = await RunProcessAsync(fastboot, "-s " + Quote(serial) + " getvar unlocked", 15000, token, output).ConfigureAwait(false);
            var secure = await RunProcessAsync(fastboot, "-s " + Quote(serial) + " getvar secure", 15000, token, output).ConfigureAwait(false);
            var info = "Serial: " + serial + Environment.NewLine + "Product: " + SafeOutput(product) + Environment.NewLine +
                       "Unlocked: " + SafeOutput(unlocked) + Environment.NewLine + "Secure: " + SafeOutput(secure);
            return new PhoneToolResult { Success = product.Success, Output = info, DeviceSerial = serial };
        }

        public async Task<PhoneToolResult> BackupAndroidAsync(string customerName, CancellationToken token, Action<string> output)
        {
            var target = CreateCustomerDirectory(customerName, "AndroidBackup");
            var mappings = new[] { new KeyValuePair<string, string>("/sdcard/DCIM", "DCIM"), new KeyValuePair<string, string>("/sdcard/Download", "Download"), new KeyValuePair<string, string>("/sdcard/Documents", "Documents") };
            var errors = new List<string>();
            foreach (var mapping in mappings)
            {
                token.ThrowIfCancellationRequested();
                var local = Path.Combine(target, mapping.Value);
                Directory.CreateDirectory(local);
                var result = await RunAdbAsync("pull " + Quote(mapping.Key) + " " + Quote(local), 180000, token, output).ConfigureAwait(false);
                if (result.WasCancelled || result.TimedOut) return result;
                if (!result.Success) errors.Add(mapping.Key + ": " + result.Output);
            }
            var summary = "مسار النسخة الاحتياطية: " + target + Environment.NewLine +
                          (errors.Count == 0 ? "اكتمل نسخ DCIM وDownload وDocuments." : "اكتمل النسخ جزئياً:\n" + String.Join("\n", errors));
            return new PhoneToolResult { Success = errors.Count == 0, Output = summary, FilePath = target };
        }

        public async Task<PhoneToolResult> RestoreAndroidAsync(string customerName, CancellationToken token, Action<string> output)
        {
            var source = CreateCustomerDirectory(customerName, "AndroidBackup");
            var mappings = new[] { new KeyValuePair<string, string>("DCIM", "/sdcard/DCIM"), new KeyValuePair<string, string>("Download", "/sdcard/Download"), new KeyValuePair<string, string>("Documents", "/sdcard/Documents") };
            var errors = new List<string>();
            foreach (var mapping in mappings)
            {
                token.ThrowIfCancellationRequested();
                var local = Path.Combine(source, mapping.Key);
                if (!Directory.Exists(local)) { errors.Add("المجلد غير موجود: " + local); continue; }
                var result = await RunAdbAsync("push " + Quote(local) + " " + Quote(mapping.Value), 180000, token, output).ConfigureAwait(false);
                if (result.WasCancelled || result.TimedOut) return result;
                if (!result.Success) errors.Add(mapping.Key + ": " + result.Output);
            }
            return new PhoneToolResult { Success = errors.Count == 0, Output = errors.Count == 0 ? "تمت استعادة مجلدات النسخة الاحتياطية إلى الهاتف." : String.Join(Environment.NewLine, errors), FilePath = source };
        }

        public Task<PhoneToolResult> InstallApkAsync(string apkPath, CancellationToken token, Action<string> output)
        {
            if (String.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath) || !String.Equals(Path.GetExtension(apkPath), ".apk", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(PhoneToolResult.Failed("اختر ملف APK موجوداً وصالحاً."));
            return RunAdbAsync("install -r " + Quote(apkPath), 180000, token, output);
        }

        public Task<PhoneToolResult> UninstallPackageAsync(string packageName, CancellationToken token, Action<string> output)
        {
            if (String.IsNullOrWhiteSpace(packageName) || !Regex.IsMatch(packageName, @"^[A-Za-z0-9_]+(\.[A-Za-z0-9_]+)+$"))
                return Task.FromResult(PhoneToolResult.Failed("اسم الحزمة غير صالح. مثال: com.example.app"));
            return RunAdbAsync("shell pm uninstall --user 0 " + packageName, 30000, token, output);
        }

        public async Task<PhoneToolResult> CreateDiagnosticReportAsync(string customerName, CancellationToken token, Action<string> output)
        {
            var sections = new List<string>();
            var failures = new List<string>();
            var commands = new[] { "shell dumpsys battery", "shell dumpsys meminfo", "shell df -h /data", "shell getprop gsm.operator.alpha", "shell getprop gsm.network.type" };
            foreach (var command in commands)
            {
                token.ThrowIfCancellationRequested();
                var result = await RunAdbAsync(command, 30000, token, output).ConfigureAwait(false);
                if (result.WasCancelled || result.TimedOut) return result;
                sections.Add("$ adb " + command + Environment.NewLine + SafeOutput(result));
                if (!result.Success) failures.Add(command);
            }
            var target = CreateCustomerDirectory(customerName, "Reports");
            var reportPath = Path.Combine(target, "Phone-Diagnostic-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".txt");
            var report = "تقرير فحص محاسب الراشدي" + Environment.NewLine + "التاريخ: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + Environment.NewLine + String.Join(Environment.NewLine + Environment.NewLine, sections);
            await Task.Run(() => File.WriteAllText(reportPath, report, new UTF8Encoding(true)), token).ConfigureAwait(false);
            LastDiagnosticReportPath = reportPath;
            var status = failures.Count == 0 ? "اكتمل تقرير الفحص بجميع الأقسام." : "حُفظ التقرير جزئياً؛ تعذر تنفيذ: " + String.Join("، ", failures);
            return new PhoneToolResult { Success = failures.Count == 0, Output = status + Environment.NewLine + "مسار التقرير: " + reportPath + Environment.NewLine + report, FilePath = reportPath };
        }

        public async Task<PhoneToolResult> CaptureScreenshotAsync(string customerName, CancellationToken token, Action<string> output)
        {
            var target = CreateCustomerDirectory(customerName, "Captures");
            var name = "Screen-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".png";
            var remote = "/sdcard/" + name;
            var capture = await RunAdbAsync("shell screencap -p " + remote, 20000, token, output).ConfigureAwait(false);
            if (!capture.Success) return capture;
            var local = Path.Combine(target, name);
            var pull = await RunAdbAsync("pull " + Quote(remote) + " " + Quote(local), 60000, token, output).ConfigureAwait(false);
            if (pull.WasCancelled || pull.TimedOut) return pull;
            await RunAdbAsync("shell rm " + remote, 10000, token, output).ConfigureAwait(false);
            return new PhoneToolResult { Success = pull.Success, Output = pull.Success ? "تم حفظ لقطة الشاشة: " + local : pull.Output, FilePath = local };
        }

        public async Task<PhoneToolResult> RecordScreenAsync(string customerName, int seconds, CancellationToken token, Action<string> output)
        {
            if (seconds < 5 || seconds > 180) return PhoneToolResult.Failed("مدة التسجيل يجب أن تكون بين 5 و180 ثانية.");
            var target = CreateCustomerDirectory(customerName, "Captures");
            var name = "Recording-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".mp4";
            var remote = "/sdcard/" + name;
            var record = await RunAdbAsync("shell screenrecord --time-limit " + seconds.ToString(CultureInfo.InvariantCulture) + " " + remote, (seconds + 30) * 1000, token, output).ConfigureAwait(false);
            if (!record.Success) return record;
            var local = Path.Combine(target, name);
            var pull = await RunAdbAsync("pull " + Quote(remote) + " " + Quote(local), 120000, token, output).ConfigureAwait(false);
            if (pull.WasCancelled || pull.TimedOut) return pull;
            await RunAdbAsync("shell rm " + remote, 10000, token, output).ConfigureAwait(false);
            return new PhoneToolResult { Success = pull.Success, Output = pull.Success ? "تم حفظ تسجيل الشاشة: " + local : pull.Output, FilePath = local };
        }

        public Task<PhoneToolResult> SideloadUpdateAsync(string packagePath, CancellationToken token, Action<string> output)
        {
            if (String.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath) || !String.Equals(Path.GetExtension(packagePath), ".zip", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(PhoneToolResult.Failed("اختر ملف تحديث Recovery بامتداد ZIP."));
            return RunAdbAsync("sideload " + Quote(packagePath), 900000, token, output);
        }

        public Task<PhoneToolResult> OpenApnAsync(CancellationToken token)
        {
            return RunAdbAsync("shell am start -a android.settings.APN_SETTINGS", 20000, token, null);
        }

        public static PhoneApnProfile GetApnProfile(string code)
        {
            switch ((code ?? String.Empty).Trim().ToLowerInvariant())
            {
                case "yemenmobile":
                    return new PhoneApnProfile
                    {
                        Name = "Yemen Mobile 4G", Apn = "ymdata", User = "ymdata", Password = "ymdata",
                        Mcc = String.Empty, Mnc = String.Empty, Type = "default"
                    };
                case "sabafon":
                    return new PhoneApnProfile
                    {
                        Name = "SabaFon Net", Apn = "internet", User = String.Empty, Password = String.Empty,
                        Mcc = String.Empty, Mnc = String.Empty, Type = "default"
                    };
                case "you":
                    return new PhoneApnProfile
                    {
                        Name = "YOU", Apn = "YOU-DATA", User = String.Empty, Password = String.Empty,
                        Mcc = String.Empty, Mnc = String.Empty, Type = "default"
                    };
                default:
                    return null;
            }
        }

        public async Task<PhoneToolResult> ConfigureApnAsync(PhoneApnProfile profile, CancellationToken token, Action<string> output)
        {
            if (profile == null || String.IsNullOrWhiteSpace(profile.Name) || String.IsNullOrWhiteSpace(profile.Apn))
                return PhoneToolResult.Failed("ملف APN المختار غير صالح.");

            // If the profile does not declare MCC/MNC, obtain them from the connected SIM.
            // This avoids inserting an APN with a hard-coded carrier code for another SIM.
            var mcc = profile.Mcc ?? String.Empty;
            var mnc = profile.Mnc ?? String.Empty;
            if (String.IsNullOrWhiteSpace(mcc) || String.IsNullOrWhiteSpace(mnc))
            {
                var sim = await RunAdbAsync("shell getprop gsm.sim.operator.numeric", 12000, token, output).ConfigureAwait(false);
                if (sim.WasCancelled || sim.TimedOut) return sim;
                var numeric = ParseOperatorNumeric(sim.Output);
                if (String.IsNullOrWhiteSpace(numeric))
                {
                    var current = await RunAdbAsync("shell getprop gsm.operator.numeric", 12000, token, output).ConfigureAwait(false);
                    if (current.WasCancelled || current.TimedOut) return current;
                    numeric = ParseOperatorNumeric(current.Output);
                }
                if (!String.IsNullOrWhiteSpace(numeric))
                {
                    mcc = numeric.Substring(0, 3);
                    mnc = numeric.Substring(3);
                }
            }

            // Only fixed, reviewed profiles reach this command. Values are separately quoted
            // for the Android shell; user-entered text is never concatenated into a command.
            var binds = new List<string>
            {
                "--bind name:s:" + ShellQuote(profile.Name),
                "--bind apn:s:" + ShellQuote(profile.Apn),
                "--bind type:s:" + ShellQuote(profile.Type ?? "default")
            };
            if (!String.IsNullOrWhiteSpace(profile.User)) binds.Add("--bind user:s:" + ShellQuote(profile.User));
            if (!String.IsNullOrWhiteSpace(profile.Password)) binds.Add("--bind password:s:" + ShellQuote(profile.Password));
            if (!String.IsNullOrWhiteSpace(mcc)) binds.Add("--bind mcc:s:" + ShellQuote(mcc));
            if (!String.IsNullOrWhiteSpace(mnc)) binds.Add("--bind mnc:s:" + ShellQuote(mnc));
            if (!String.IsNullOrWhiteSpace(mcc) && !String.IsNullOrWhiteSpace(mnc))
                binds.Add("--bind numeric:s:" + ShellQuote(mcc + mnc));

            var directText = "تعذر قراءة MCC/MNC من الشريحة؛ تم تجاوز الإدراج المباشر لتفادي APN برمز مشغل خاطئ.";
            if (!String.IsNullOrWhiteSpace(mcc) && !String.IsNullOrWhiteSpace(mnc))
            {
                var directCommand = "shell content insert --uri content://telephony/carriers " + String.Join(" ", binds);
                var direct = await RunAdbAsync(directCommand, 25000, token, output).ConfigureAwait(false);
                if (direct.WasCancelled || direct.TimedOut) return direct;
                directText = SafeOutput(direct);
                if (direct.Success && directText.IndexOf("Error", StringComparison.OrdinalIgnoreCase) < 0 &&
                    directText.IndexOf("Permission Denial", StringComparison.OrdinalIgnoreCase) < 0 &&
                    directText.IndexOf("SecurityException", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return new PhoneToolResult
                    {
                        Success = true,
                        Output = "تم إرسال طلب إضافة APN مباشرة إلى مزود الهاتف باستخدام MCC/MNC المقروءين من الشريحة. قد يتطلب تفعيل النقطة من قائمة APN يدوياً؛ لم يتم تغيير APN الافتراضي تلقائياً.\n" +
                            FormatApnProfile(profile, mcc, mnc) + "\nمخرجات Android: " + directText
                    };
                }
            }

            // AOSP ACTION_INSERT creates an APN editor. It does not define standard extras
            // for field values; some OEM builds may honour the extras below, but others ignore them.
            var launchCommand = "shell am start -a android.intent.action.INSERT -d content://telephony/carriers" +
                " --es name " + ShellQuote(profile.Name) + " --es apn " + ShellQuote(profile.Apn) +
                " --es user " + ShellQuote(profile.User ?? String.Empty) + " --es password " + ShellQuote(profile.Password ?? String.Empty) +
                " --es mcc " + ShellQuote(mcc) + " --es mnc " + ShellQuote(mnc) +
                " --es type " + ShellQuote(profile.Type ?? "default");
            var opened = await RunAdbAsync(launchCommand, 25000, token, output).ConfigureAwait(false);
            if (!opened.Success) return PhoneToolResult.Failed("تعذر فتح محرر APN.\n" + directText + "\n" + opened.Output);
            return new PhoneToolResult
            {
                Success = true,
                Output = "فُتح محرر APN القياسي عبر ACTION_INSERT. أُرسلت الحقول الإضافية للأجهزة التي تدعمها واجهة الشركة المصنّعة؛ واجهة AOSP قد تتجاهلها، لذلك راجع القيم التالية وأدخلها/احفظها يدوياً عند الحاجة.\n" +
                    FormatApnProfile(profile, mcc, mnc) + "\nلم يتم اختيار APN كافتراضي تلقائياً. نتيجة الإدراج المباشر: " + directText + "\nنتيجة فتح المحرر: " + opened.Output
            };
        }

        private static string ParseOperatorNumeric(string output)
        {
            foreach (var candidate in (output ?? String.Empty).Split(new[] { ',', '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var value = candidate.Trim();
                if (Regex.IsMatch(value, @"^\d{5,6}$")) return value;
            }
            return String.Empty;
        }

        private static string FormatApnProfile(PhoneApnProfile profile, string mcc, string mnc)
        {
            return "اسم الشبكة: " + profile.Name + "\nAPN: " + profile.Apn +
                "\nاسم المستخدم: " + (String.IsNullOrEmpty(profile.User) ? "فارغ" : profile.User) +
                "\nكلمة المرور: " + (String.IsNullOrEmpty(profile.Password) ? "فارغة" : profile.Password) +
                "\nMCC/MNC: " + (String.IsNullOrEmpty(mcc) ? "غير متاح؛ أدخل رمز الشريحة يدوياً إن طلبه الهاتف" : mcc + "/" + mnc) +
                "\nAPN type: " + profile.Type;
        }

        private static string ShellQuote(string value)
        {
            return "'" + (value ?? String.Empty).Replace("'", "'\\''") + "'";
        }

        public async Task<PhoneToolResult> OpenRadioInfoAsync(CancellationToken token)
        {
            var first = await RunAdbAsync("shell am start -n com.android.settings/.RadioInfo", 15000, token, null).ConfigureAwait(false);
            if (first.WasCancelled || first.TimedOut) return first;
            if (first.Success && first.Output.IndexOf("Error", StringComparison.OrdinalIgnoreCase) < 0 &&
                first.Output.IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) < 0)
                return first;
            var second = await RunAdbAsync("shell am start -n com.android.phone/.settings.MobileNetworkSettings", 15000, token, null).ConfigureAwait(false);
            if (second.WasCancelled || second.TimedOut) return second;
            if (second.Success && second.Output.IndexOf("Error", StringComparison.OrdinalIgnoreCase) < 0 &&
                second.Output.IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) < 0)
                return second;
            return PhoneToolResult.Failed("لم يسمح إصدار Android بفتح RadioInfo أو إعدادات شبكة الهاتف مباشرة. افتح إعدادات الشبكة يدوياً من الهاتف. " +
                (String.IsNullOrWhiteSpace(second.Output) ? first.Output : second.Output));
        }

        /// <summary>
        /// «تخطي رمز الجوال للبرمجة»: يستخدم أمر Android الرسمي locksettings set-disabled true
        /// بعد إيقاظ الشاشة وإزاحة قفل الشاشة. لا يخترق الرمز ولا يستخرجه، ولا يعمل إلا على
        /// جهاز مصرّح عبر ADB. بعد البرمجة يُستحسن إعادة تفعيل القفل من إعدادات الهاتف.
        /// </summary>
        public async Task<PhoneToolResult> SkipPasscodeForProgrammingAsync(CancellationToken token, Action<string> output)
        {
            var notes = new StringBuilder();
            notes.AppendLine("=== تخطي رمز الجوال للبرمجة ===");
            var wake = await RunAdbAsync("shell input keyevent KEYCODE_WAKEUP", 10000, token, output).ConfigureAwait(false);
            if (!wake.Success) return wake;
            notes.AppendLine("إيقاظ الشاشة: " + SafeOutput(wake));
            var dismiss = await RunAdbAsync("shell wm dismiss-keyguard", 10000, token, output).ConfigureAwait(false);
            notes.AppendLine("إزاحة قفل الشاشة (إن كانت الشاشة بلا رمز): " + SafeOutput(dismiss));
            var disable = await RunAdbAsync("shell locksettings set-disabled true", 15000, token, output).ConfigureAwait(false);
            if (!disable.Success)
            {
                notes.AppendLine("لم يقبل الهاتف تعطيل رمز القفل: " + SafeOutput(disable));
                notes.AppendLine("الأسباب الشائعة: لم يتفعّل USB debugging والتصريح من الهاتف، أو أن الرمز مفروض بسياسة إدارة أجهزة (Device Admin/FRP)، أو أن إصدار Android أقدم من 7.");
                return new PhoneToolResult { Success = false, ExitCode = disable.ExitCode, Output = notes.ToString(), ErrorMessage = "تعذر تعطيل رمز القفل عبر ADB." };
            }
            notes.AppendLine("تم تعطيل رمز القفل للبرمجة: " + SafeOutput(disable));
            var verify = await RunAdbAsync("shell locksettings get-disabled", 10000, token, output).ConfigureAwait(false);
            if (verify.Success) notes.AppendLine("التحقق من الحالة (true تعني معطّل): " + SafeOutput(verify));
            notes.AppendLine("لا حاجة لإدخال أي رمز بعد الآن. بعد انتهاء البرمجة أعد تفعيل القفل من: الإعدادات ← الأمان ← قفل الشاشة.");
            return PhoneToolResult.SuccessResult(notes.ToString());
        }

        public Task<PhoneToolResult> RebootRecoveryAsync(CancellationToken token) { return RunAdbAsync("reboot recovery", 15000, token, null); }
        public Task<PhoneToolResult> RebootBootloaderAsync(CancellationToken token) { return RunAdbAsync("reboot bootloader", 15000, token, null); }

        public async Task<PhoneToolResult> FormatFastbootAsync(string approvedSerial, CancellationToken token, Action<string> output)
        {
            var fastboot = FindTool("PlatformTools", "fastboot.exe");
            if (fastboot == null) return PhoneToolResult.Failed("Fastboot غير مرفق.");
            var devices = await RunProcessAsync(fastboot, "devices", 15000, token, output).ConfigureAwait(false);
            if (!devices.Success) return devices;
            var rows = SafeOutput(devices).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries)).Where(parts => parts.Length >= 2).ToList();
            if (rows.Count != 1 || !String.Equals(rows[0][0], approvedSerial, StringComparison.OrdinalIgnoreCase))
                return PhoneToolResult.Failed("تغير جهاز Fastboot بعد التأكيد. ألغيت العملية دون مسح.");
            var product = await RunProcessAsync(fastboot, "-s " + Quote(approvedSerial) + " getvar product", 15000, token, output).ConfigureAwait(false);
            if (!product.Success || String.IsNullOrWhiteSpace(product.Output)) return PhoneToolResult.Failed("تعذر التحقق من المنتج؛ لم ينفّذ المسح.");
            var wipe = await RunProcessAsync(fastboot, "-s " + Quote(approvedSerial) + " -w", 180000, token, output).ConfigureAwait(false);
            if (!wipe.Success) return wipe;
            return await RunProcessAsync(fastboot, "-s " + Quote(approvedSerial) + " reboot", 30000, token, output).ConfigureAwait(false);
        }

        public Task<PhoneToolResult> ReadIosInfoAsync(CancellationToken token, Action<string> output)
        {
            var exe = FindTool("iOS", "ideviceinfo.exe");
            return exe == null ? Task.FromResult(PhoneToolResult.Failed("libimobiledevice غير مرفق في Tools\\iOS.")) : RunProcessAsync(exe, "", 30000, token, output);
        }

        public Task<PhoneToolResult> ReadIosDiagnosticsAsync(CancellationToken token, Action<string> output)
        {
            var exe = FindTool("iOS", "idevicediagnostics.exe");
            return exe == null ? Task.FromResult(PhoneToolResult.Failed("الأداة idevicediagnostics.exe غير مرفقة في Tools\\iOS.")) : RunProcessAsync(exe, "diagnostics", 60000, token, output);
        }

        public Task<PhoneToolResult> OpenLastDiagnosticReport()
        {
            return Task.Run(() =>
            {
                if (String.IsNullOrWhiteSpace(LastDiagnosticReportPath) || !File.Exists(LastDiagnosticReportPath))
                    return PhoneToolResult.Failed("أنشئ تقرير الفحص أولاً؛ لا يوجد تقرير محفوظ حالياً.");
                try
                {
                    Process.Start(new ProcessStartInfo { FileName = "notepad.exe", Arguments = Quote(LastDiagnosticReportPath), UseShellExecute = false, CreateNoWindow = false, WindowStyle = ProcessWindowStyle.Normal });
                    return PhoneToolResult.SuccessResult("تم فتح التقرير في المفكرة. استخدم ملف > طباعة لإرساله إلى الطابعة.");
                }
                catch (Exception ex) { return PhoneToolResult.Failed("تعذر فتح التقرير: " + ex.Message); }
            });
        }

        public Task<PhoneToolResult> BackupIosAsync(string customerName, CancellationToken token, Action<string> output)
        {
            var exe = FindTool("iOS", "idevicebackup2.exe");
            if (exe == null) return Task.FromResult(PhoneToolResult.Failed("الأداة idevicebackup2 غير مرفقة في Tools\\iOS."));
            var destination = CreateCustomerDirectory(customerName, "iOSBackup");
            return RunProcessAsync(exe, "backup " + Quote(destination), 900000, token, output);
        }

        public Task<PhoneToolResult> LaunchScrcpyAsync()
        {
            return Task.Run(() =>
            {
                var exe = FindTool("Scrcpy", "scrcpy.exe");
                if (exe == null) return PhoneToolResult.Failed("scrcpy غير مرفق في Tools\\Scrcpy.");
                try
                {
                    var vbs = Path.Combine(Path.GetDirectoryName(exe), "scrcpy-noconsole.vbs");
                    var start = new ProcessStartInfo
                    {
                        FileName = File.Exists(vbs) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wscript.exe") : exe,
                        Arguments = File.Exists(vbs) ? Quote(vbs) : String.Empty,
                        WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = false, CreateNoWindow = !File.Exists(vbs), WindowStyle = ProcessWindowStyle.Normal
                    };
                    Process.Start(start);
                    return PhoneToolResult.SuccessResult("تم تشغيل scrcpy. يتطلب الهاتف تفعيل USB debugging والموافقة على هذا الكمبيوتر.");
                }
                catch (Exception ex) { return PhoneToolResult.Failed("تعذر تشغيل scrcpy: " + ex.Message); }
            });
        }

        public Task<PhoneToolResult> LaunchHeimdallAsync()
        {
            return Task.Run(() =>
            {
                var exe = FindTool("Heimdall", "heimdall-frontend.exe") ?? FindTool("Heimdall", "heimdall.exe");
                if (exe == null) return PhoneToolResult.Failed("Heimdall غير مرفق في Tools\\Heimdall.");
                try
                {
                    Process.Start(new ProcessStartInfo { FileName = exe, WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = true, WindowStyle = ProcessWindowStyle.Normal });
                    return PhoneToolResult.SuccessResult("تم فتح Heimdall. تأكد من ملف PIT وتوافق ملفات firmware مع طراز الجهاز قبل أي تفليش.");
                }
                catch (Exception ex) { return PhoneToolResult.Failed("تعذر تشغيل Heimdall: " + ex.Message); }
            });
        }

        public Task<PhoneToolResult> LaunchPhotoRecAsync()
        {
            return Task.Run(() =>
            {
                var result = _deviceTools.LaunchRecoveryTool();
                return result.Success ? PhoneToolResult.SuccessResult(result.Message) : PhoneToolResult.Failed(result.Message);
            });
        }

        public string CreateCustomerDirectory(string customerName, string category)
        {
            var safe = Regex.Replace((customerName ?? String.Empty).Trim(), @"[^\p{L}\p{Nd}_ -]", "_");
            safe = safe.Trim(' ', '.', '_');
            if (safe.Length == 0) safe = "عميل_عام";
            if (safe.Length > 60) safe = safe.Substring(0, 60);
            var path = Path.Combine(CustomerRoot, safe, category ?? "Files");
            Directory.CreateDirectory(path);
            return path;
        }

        private async Task<PhoneToolResult> RunAdbAsync(string command, int timeout, CancellationToken token, Action<string> output)
        {
            var adb = FindTool("PlatformTools", "adb.exe");
            if (adb == null) return PhoneToolResult.Failed("ADB غير مرفق في Tools\\PlatformTools.");
            var devices = await RunProcessAsync(adb, "devices", 15000, token, output).ConfigureAwait(false);
            if (!devices.Success) return devices;
            var rows = SafeOutput(devices).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !line.TrimStart().StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
                .Select(line => line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length >= 2 && String.Equals(parts[1], "device", StringComparison.OrdinalIgnoreCase)).ToList();
            if (rows.Count != 1) return PhoneToolResult.Failed(rows.Count == 0
                ? "لم يتم العثور على جهاز ADB مصرح. فعّل USB debugging ووافق على رسالة الكمبيوتر في الهاتف."
                : "يوجد أكثر من جهاز ADB متصل؛ اترك جهازاً واحداً فقط.");
            return await RunProcessAsync(adb, "-s " + Quote(rows[0][0]) + " " + command, timeout, token, output).ConfigureAwait(false);
        }

        private static async Task<PhoneToolResult> RunProcessAsync(string executable, string arguments, int timeout, CancellationToken token, Action<string> output)
        {
            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                if (!File.Exists(executable)) return PhoneToolResult.Failed("الملف التنفيذي غير موجود: " + executable);
                var collected = new StringBuilder();
                var sync = new object();
                try
                {
                    var info = new ProcessStartInfo
                    {
                        FileName = executable, Arguments = arguments ?? String.Empty, WorkingDirectory = Path.GetDirectoryName(executable),
                        UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                        RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                    };
                    using (var process = new Process { StartInfo = info })
                    {
                        DataReceivedEventHandler handler = delegate(object sender, DataReceivedEventArgs args)
                        {
                            if (args.Data == null) return;
                            lock (sync) collected.AppendLine(args.Data);
                            if (output != null) output(args.Data);
                        };
                        process.OutputDataReceived += handler;
                        process.ErrorDataReceived += handler;
                        process.Start();
                        process.BeginOutputReadLine();
                        process.BeginErrorReadLine();
                        var watch = Stopwatch.StartNew();
                        while (!process.WaitForExit(150))
                        {
                            if (token.IsCancellationRequested)
                            {
                                try { process.Kill(); } catch { }
                                return PhoneToolResult.Cancelled("ألغى المستخدم العملية وتم إيقاف الأمر الخارجي.");
                            }
                            if (watch.ElapsedMilliseconds >= Math.Max(1000, timeout))
                            {
                                try { process.Kill(); } catch { }
                                try { process.WaitForExit(3000); } catch { }
                                return PhoneToolResult.TimedOut("انتهت مهلة التنفيذ بعد " + timeout.ToString(CultureInfo.InvariantCulture) + " ms.");
                            }
                        }
                        process.WaitForExit();
                        string text; lock (sync) text = collected.ToString();
                        return new PhoneToolResult { Success = process.ExitCode == 0, ExitCode = process.ExitCode, Output = text, ErrorMessage = process.ExitCode == 0 ? String.Empty : "Exit code " + process.ExitCode.ToString(CultureInfo.InvariantCulture) };
                    }
                }
                catch (OperationCanceledException) { return PhoneToolResult.Cancelled("تم إلغاء العملية."); }
                catch (Exception ex) { return PhoneToolResult.Failed(ex.Message); }
            }, token).ConfigureAwait(false);
        }

        private string FindTool(string folder, string fileName)
        {
            var path = Path.Combine(ToolsRoot, folder, fileName);
            if (File.Exists(path)) return path;
            var root = Path.Combine(ToolsRoot, folder);
            if (!Directory.Exists(root)) return null;
            try { return Directory.GetFiles(root, fileName, SearchOption.AllDirectories).FirstOrDefault(); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }


        private async Task<string> GetAdbSerialAsync(CancellationToken token, Action<string> output)
        {
            var adb = FindTool("PlatformTools", "adb.exe");
            if (adb == null) return "غير متاح";
            var devices = await RunProcessAsync(adb, "devices", 15000, token, output).ConfigureAwait(false);
            if (!devices.Success) return "غير متاح";
            var rows = SafeOutput(devices).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !line.TrimStart().StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
                .Select(line => line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length >= 2 && String.Equals(parts[1], "device", StringComparison.OrdinalIgnoreCase)).ToList();
            if (rows.Count != 1) return "غير متاح";
            var serialResult = await RunProcessAsync(adb, "-s " + Quote(rows[0][0]) + " get-serialno", 15000, token, output).ConfigureAwait(false);
            var serial = SafeOutput(serialResult);
            return serialResult.Success && !String.IsNullOrWhiteSpace(serial) && !String.Equals(serial, "unknown", StringComparison.OrdinalIgnoreCase)
                ? serial : rows[0][0];
        }

        private static string ExtractProperty(string source, string key)
        {
            var match = Regex.Match(source ?? String.Empty, @"\[" + Regex.Escape(key) + @"\]:\s*\[(?<value>[^\]]*)\]", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups["value"].Value : String.Empty;
        }

        private static string DetectProcessor(string platform, string hardware)
        {
            var text = ((platform ?? String.Empty) + " " + (hardware ?? String.Empty)).ToLowerInvariant();
            if (text.Contains("qcom") || text.Contains("qualcomm") || text.Contains("msm")) return "Qualcomm";
            if (text.Contains("mediatek") || text.Contains("mtk") || Regex.IsMatch(text, @"\bmt[0-9]+")) return "MediaTek";
            if (text.Contains("exynos")) return "Exynos";
            return String.IsNullOrWhiteSpace(text.Trim()) ? "غير معروف" : "غير محدد";
        }

        private static void AppendProperty(StringBuilder target, string source, string key, string label)
        {
            var match = Regex.Match(source ?? String.Empty, @"\[" + Regex.Escape(key) + @"\]:\s*\[(?<value>[^\]]*)\]", RegexOptions.IgnoreCase);
            target.AppendLine(label + ": " + (match.Success ? match.Groups["value"].Value : "غير متاح"));
        }

        private static string SelectNetworkLines(string text)
        {
            var lines = (text ?? String.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(line => line.IndexOf("operator", StringComparison.OrdinalIgnoreCase) >= 0 || line.IndexOf("networktype", StringComparison.OrdinalIgnoreCase) >= 0 || line.IndexOf("dataNetworkType", StringComparison.OrdinalIgnoreCase) >= 0 || line.IndexOf("voiceNetworkType", StringComparison.OrdinalIgnoreCase) >= 0)
                .Take(40).ToArray();
            return lines.Length == 0 ? "لم تعرض طبقة الاتصالات نوع الشبكة ضمن الصلاحيات المتاحة." : String.Join(Environment.NewLine, lines);
        }

        private static string SafeOutput(PhoneToolResult result) { return result == null || String.IsNullOrWhiteSpace(result.Output) ? "لا توجد مخرجات." : result.Output.Trim(); }
        private static string Status(string name, bool available) { return name + ": " + (available ? "متوفرة" : "غير مرفقة في مجلد Tools"); }
        private static string Quote(string value)
        {
            value = value ?? String.Empty;
            var builder = new StringBuilder();
            builder.Append('"');
            var backslashes = 0;
            foreach (var character in value)
            {
                if (character == '\\')
                {
                    backslashes++;
                }
                else if (character == '"')
                {
                    builder.Append('\\', backslashes * 2 + 1);
                    builder.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0) builder.Append('\\', backslashes);
                    builder.Append(character);
                    backslashes = 0;
                }
            }
            if (backslashes > 0) builder.Append('\\', backslashes * 2);
            builder.Append('"');
            return builder.ToString();
        }
    }

    public sealed class PhoneApnProfile
    {
        public string Name { get; set; }
        public string Apn { get; set; }
        public string User { get; set; }
        public string Password { get; set; }
        public string Mcc { get; set; }
        public string Mnc { get; set; }
        public string Type { get; set; }
    }

    public sealed class PhoneToolResult
    {
        public bool Success { get; set; }
        public bool WasCancelled { get; set; }
        public bool TimedOut { get; set; }
        public int ExitCode { get; set; }
        public string Output { get; set; }
        public string ErrorMessage { get; set; }
        public string DeviceSerial { get; set; }
        public string FilePath { get; set; }

        public static PhoneToolResult SuccessResult(string message) { return new PhoneToolResult { Success = true, ExitCode = 0, Output = message ?? String.Empty }; }
        public static PhoneToolResult Failed(string message) { return new PhoneToolResult { Success = false, ExitCode = -1, ErrorMessage = message ?? String.Empty, Output = message ?? String.Empty }; }
        public static PhoneToolResult TimedOut(string message) { return new PhoneToolResult { Success = false, TimedOut = true, ExitCode = -1, Output = message ?? String.Empty }; }
        public static PhoneToolResult Cancelled(string message) { return new PhoneToolResult { Success = false, WasCancelled = true, ExitCode = -1, Output = message ?? String.Empty }; }
    }
}
