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
    public sealed partial class PhoneProgrammingService
    {
        private readonly string _root;
        private readonly DeviceToolsService _deviceTools;
        private readonly object _adbDeviceSync = new object();
        private readonly AsyncLocal<AdbOperationContext> _adbOperation = new AsyncLocal<AdbOperationContext>();
        private string _selectedAdbSerial;

        private sealed class AdbOperationContext
        {
            public string Serial;
        }

        private sealed class AdbOperationLease : IDisposable
        {
            private readonly PhoneProgrammingService _owner;
            private readonly AdbOperationContext _previous;
            private bool _disposed;
            public AdbOperationLease(PhoneProgrammingService owner, AdbOperationContext previous)
            { _owner = owner; _previous = previous; }
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _owner._adbOperation.Value = _previous;
            }
        }

        private IDisposable BeginAdbOperation()
        {
            var previous = _adbOperation.Value;
            if (previous != null) return new AdbOperationLease(this, previous);
            _adbOperation.Value = new AdbOperationContext();
            return new AdbOperationLease(this, null);
        }

        /// <summary>اختيار جهاز ADB للمهمة التالية. العمليات الجارية تحتفظ بالرقم الذي ثُبّت عند بدايتها.</summary>
        public bool SelectAdbDevice(string serial)
        {
            if (String.IsNullOrWhiteSpace(serial)) return false;
            lock (_adbDeviceSync) _selectedAdbSerial = serial.Trim();
            // Never mutate a currently running operation's pinned identity.
            return true;
        }

        public void ClearAdbDeviceSelection()
        {
            lock (_adbDeviceSync) _selectedAdbSerial = null;
        }
        public AndroidDeviceInfo LastDetectedAndroidInfo { get; private set; }
        public string SelectedAdbSerial { get { lock (_adbDeviceSync) return _selectedAdbSerial ?? String.Empty; } }

        public PhoneProgrammingService()
            : this(AppDomain.CurrentDomain.BaseDirectory)
        {
        }

        internal PhoneProgrammingService(string baseDirectory)
        {
            _root = Path.GetFullPath(baseDirectory ?? AppDomain.CurrentDomain.BaseDirectory);
            _deviceTools = new DeviceToolsService(_root);
        }

        public async Task<IList<string>> GetConnectedAdbDevicesAsync(CancellationToken token)
        {
            var adb = FindTool("PlatformTools", "adb.exe");
            if (adb == null) return new List<string>();
            var result = await RunProcessAsync(adb, "devices", 12000, token, null).ConfigureAwait(false);
            if (!result.Success) return new List<string>();
            var serials = SafeOutput(result).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !line.TrimStart().StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
                .Select(line => line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length >= 2 && String.Equals(parts[1], "device", StringComparison.OrdinalIgnoreCase))
                .Select(parts => parts[0]).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToList();
            return serials;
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
            using (BeginAdbOperation())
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
            var model = ExtractProperty(properties.Output, "ro.product.model");
            var manufacturer = ExtractProperty(properties.Output, "ro.product.manufacturer");
            var result = new StringBuilder();
            result.AppendLine("=== ملخص نتيجة الفحص ===");
            result.AppendLine("تم الاتصال بالهاتف وقراءة بياناته بنجاح. النتيجة باختصار:");
            result.AppendLine("• الهاتف: " + DescribeValue(manufacturer, "الشركة غير معروفة") + " — " + DescribeValue(model, "الموديل غير معروف"));
            result.AppendLine("• إصدار أندرويد: " + DescribeValue(ExtractProperty(properties.Output, "ro.build.version.release"), "غير معروف"));
            result.AppendLine("• الرقم التسلسلي: " + DescribeValue(serialNumber, "غير متاح"));
            result.AppendLine("• المعالج: " + DescribeValue(DetectProcessor(board, hardware), "غير معروف"));
            result.AppendLine("• البطارية: " + DescribeBatterySummary(battery.Output));
            result.AppendLine("• الذاكرة: " + DescribeMemory(memory.Output));
            result.AppendLine("• التخزين الداخلي (/data): " + DescribeStorage(storage.Output));
            result.AppendLine("• الشبكة: " + (network.Success ? SelectNetworkLines(SafeOutput(network)) : "لم تُقرأ بيانات الشبكة"));
            result.AppendLine();
            result.AppendLine("=== تفاصيل الفحص ===");
            result.AppendLine("الموديل: " + DescribeValue(model, "غير متاح"));
            result.AppendLine("الشركة المصنعة: " + DescribeValue(manufacturer, "غير متاح"));
            result.AppendLine("اسم الجهاز الداخلي: " + DescribeValue(ExtractProperty(properties.Output, "ro.product.device"), "غير متاح"));
            result.AppendLine("منصة اللوحة: " + DescribeValue(board, "غير متاح"));
            result.AppendLine("نوع العتاد (Hardware): " + DescribeValue(hardware, "غير متاح"));
            result.AppendLine("إصدار أندرويد: " + DescribeValue(ExtractProperty(properties.Output, "ro.build.version.release"), "غير متاح"));
            result.AppendLine("مستوى واجهة البرمجة (API): " + DescribeValue(ExtractProperty(properties.Output, "ro.build.version.sdk"), "غير متاح"));
            result.AppendLine("الرقم التسلسلي: " + DescribeValue(serialNumber, "غير متاح"));
            result.AppendLine();
            result.AppendLine("=== البطارية ===");
            result.AppendLine(DescribeBattery(battery.Output));
            result.AppendLine();
            result.AppendLine("=== الذاكرة (RAM) ===");
            result.AppendLine(DescribeMemory(memory.Output));
            result.AppendLine();
            result.AppendLine("=== مساحة التخزين ===");
            result.AppendLine(DescribeStorage(storage.Output));
            result.AppendLine();
            result.AppendLine("=== حالة الشبكة والاتصال ===");
            result.AppendLine(network.Success ? SelectNetworkLines(SafeOutput(network)) : "لم تُقرأ بيانات الشبكة من الهاتف.");
            return PhoneToolResult.SuccessResult(result.ToString());
                    }
}

        public async Task<PhoneToolResult> ReadNetworkAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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
}

        public async Task<PhoneToolResult> ReadFastbootDetailsAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
            {
            var fastboot = FindTool("PlatformTools", "fastboot.exe");
            if (fastboot == null) return PhoneToolResult.Failed("أداة Fastboot غير متوفرة في Tools\\PlatformTools.");
            var devices = await RunProcessAsync(fastboot, "devices", 15000, token, output).ConfigureAwait(false);
            if (!devices.Success) return devices;
            var rows = SafeOutput(devices).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries)).Where(parts => parts.Length >= 2 && String.Equals(parts[1], "fastboot", StringComparison.OrdinalIgnoreCase)).ToList();
            if (rows.Count != 1) return PhoneToolResult.Failed(rows.Count == 0 ? "لا يوجد جهاز في وضع Fastboot." : "يوجد أكثر من جهاز Fastboot؛ اترك جهازاً واحداً فقط.");
            var serial = rows[0][0];
            var product = await RunProcessAsync(fastboot, "-s " + Quote(serial) + " getvar product", 15000, token, output).ConfigureAwait(false);
            var unlocked = await RunProcessAsync(fastboot, "-s " + Quote(serial) + " getvar unlocked", 15000, token, output).ConfigureAwait(false);
            var secure = await RunProcessAsync(fastboot, "-s " + Quote(serial) + " getvar secure", 15000, token, output).ConfigureAwait(false);
            var info = "=== معلومات وضع Bootloader (Fastboot) ===" + Environment.NewLine +
                       "• الرقم التسلسلي: " + serial + Environment.NewLine +
                       "• اسم المنتج/الطراز (Product): " + DescribeFastbootValue(product.Output, "product", "غير معروف") + Environment.NewLine +
                       "• حالة فتح Bootloader (Unlocked): " + DescribeFastbootValue(unlocked.Output, "unlocked", "غير معروفة") + Environment.NewLine +
                       "• حالة الحماية (Secure): " + DescribeFastbootValue(secure.Output, "secure", "غير معروفة") + Environment.NewLine +
                       "• النتيجة: تم الاتصال بالهاتف في وضع Fastboot وقراءة بياناته. لا يتيح Fastboot قراءة الأسماء التجارية؛ استخدم تبويب Android / ADB لقراءة تفاصيل الجهاز الكاملة بعد الإقلاع.";
            return new PhoneToolResult { Success = product.Success, Output = info, DeviceSerial = serial };
                    }
}

        public async Task<PhoneToolResult> BackupAndroidAsync(string customerName, CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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
}

        public async Task<PhoneToolResult> RestoreAndroidAsync(string customerName, CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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
}

        public Task<PhoneToolResult> InstallApkAsync(string apkPath, CancellationToken token, Action<string> output)
        {
            if (String.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath) || !String.Equals(Path.GetExtension(apkPath), ".apk", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(PhoneToolResult.Failed("اختر ملف APK موجوداً وصالحاً."));
            return RunAdbOperationAsync(() => RunAdbAsync("install -r " + Quote(apkPath), 180000, token, output));
        }

        public async Task<PhoneToolResult> UninstallPackageAsync(string packageName, CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
            {
            if (String.IsNullOrWhiteSpace(packageName) || !Regex.IsMatch(packageName, @"^[A-Za-z0-9_]+(\.[A-Za-z0-9_]+)+$"))
                return PhoneToolResult.Failed("اسم الحزمة غير صالح. مثال: com.example.app");
            var res = await RunAdbAsync("shell pm uninstall --user 0 " + packageName, 30000, token, output).ConfigureAwait(false);
            if (res.WasCancelled || res.TimedOut) return res;
            var text = SafeOutput(res);
            if (!res.Success ||
                text.IndexOf("Failure", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("DELETE_FAILED_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("Unknown package", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("Error:", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("SecurityException", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("Success", StringComparison.OrdinalIgnoreCase) < 0)
                return PhoneToolResult.Failed("فشلت إزالة الحزمة: " + text);
            return res;
                    }
}

        public async Task<PhoneToolResult> CreateDiagnosticReportAsync(string customerName, CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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
}

        public async Task<PhoneToolResult> CaptureScreenshotAsync(string customerName, CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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
}

        public async Task<PhoneToolResult> RecordScreenAsync(string customerName, int seconds, CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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
}

        public Task<PhoneToolResult> SideloadUpdateAsync(string packagePath, CancellationToken token, Action<string> output)
        {
            if (String.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath) || !String.Equals(Path.GetExtension(packagePath), ".zip", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(PhoneToolResult.Failed("اختر ملف تحديث Recovery بامتداد ZIP."));
            return RunAdbOperationAsync(() => RunAdbAsync("sideload " + Quote(packagePath), 900000, token, output, true));
        }

        public Task<PhoneToolResult> OpenApnAsync(CancellationToken token)
        {
            return RunAdbOperationAsync(() => RunAdbAsync("shell am start -a android.settings.APN_SETTINGS", 20000, token, null));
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
            using (BeginAdbOperation())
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
                var numerics = ParseOperatorNumerics(sim.Output);
                if (numerics.Count == 0)
                {
                    var current = await RunAdbAsync("shell getprop gsm.operator.numeric", 12000, token, output).ConfigureAwait(false);
                    if (current.WasCancelled || current.TimedOut) return current;
                    numerics = ParseOperatorNumerics(current.Output);
                }
                if (numerics.Count > 1)
                    return PhoneToolResult.Failed("اكتُشفت شريحتان برمزي مشغّل مختلفين (" + String.Join("، ", numerics) + "). أُوقف ضبط APN التلقائي لتجنب استخدام رمز الشريحة الأولى على الثانية؛ يلزم اختيار ملف APN محدد MCC/MNC للشريحة المقصودة.");
                if (numerics.Count == 1)
                {
                    mcc = numerics[0].Substring(0, 3);
                    mnc = numerics[0].Substring(3);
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
}

        /// <summary>جلب قائمة التطبيقات المثبّتة مع أسمائها المعروضة (بالعربية إن وُجدت).</summary>
        public async Task<PhoneToolResult> ListInstalledAppsAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
            {
            var packages = await ListPackageNamesInternalAsync(token, output, "shell pm list packages -3").ConfigureAwait(false);
            if (!packages.Success) return packages;
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var labels = await RunAdbAsync("shell pm list packages --show-label", 30000, token, output).ConfigureAwait(false);
            if (labels.Success)
            {
                foreach (var line in labels.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = line.Trim();
                    if (!trimmed.StartsWith("package:", StringComparison.OrdinalIgnoreCase)) continue;
                    var body = trimmed.Substring("package:".Length);
                    var cut = body.IndexOfAny(new[] { ' ', '=' });
                    if (cut <= 0) continue;
                    var name = body.Substring(0, cut).Trim().TrimEnd(':');
                    var label = body.Substring(cut + 1).Trim().TrimStart('\'').TrimEnd('\'');
                    if (name.Length > 0 && label.Length > 0) names[name] = label;
                }
            }
            var packageList = packages.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            var lines = new List<string>();
            foreach (var pkg in packageList)
            {
                string label;
                names.TryGetValue(pkg, out label);
                lines.Add((String.IsNullOrWhiteSpace(label) ? "" : label + "  |  ") + pkg);
            }
            return PhoneToolResult.SuccessResult(String.Join(Environment.NewLine, lines));
                    }
}

        // يعيد أسماء الحزم فقط (سطر لكل حزمة) لاستخدامها في نافذة اختيار التطبيقات.
        public async Task<PhoneToolResult> ListPackageNamesAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
            {
            return await ListPackageNamesInternalAsync(token, output, "shell pm list packages -3").ConfigureAwait(false);
                    }
}

        private async Task<PhoneToolResult> ListPackageNamesInternalAsync(CancellationToken token, Action<string> output, string command)
        {
            var list = await RunAdbAsync(command, 30000, token, output).ConfigureAwait(false);
            if (!list.Success) return list;
            var names = list.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => x.StartsWith("package:", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Substring("package:".Length).Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (names.Count == 0) return PhoneToolResult.Failed("لم يتم العثور على تطبيقات مثبتة للمستخدم على الهاتف. تأكد من تفعيل تصحيح USB والسماح للكمبيوتر.");
            return PhoneToolResult.SuccessResult(String.Join(Environment.NewLine, names));
        }

        /// <summary>
        /// إعادة ضبط المصنع الكاملة عبر Fastboot: يمسح userdata وcache (وmetadata إن وُجدت)
        /// ثم يعيد التشغيل. يتطلب جهاز Fastboot واحداً ومطابقة الرقم التسلسلي.
        /// </summary>
        public async Task<PhoneToolResult> FactoryResetFastbootAsync(string approvedSerial, CancellationToken token, Action<string> output)
        {
            var fastboot = FindTool("PlatformTools", "fastboot.exe");
            if (fastboot == null) return PhoneToolResult.Failed("أداة Fastboot غير متوفرة في Tools\\PlatformTools.");
            if (String.IsNullOrWhiteSpace(approvedSerial)) return PhoneToolResult.Failed("الرقم التسلسلي غير محدد؛ لم تُنفّذ إعادة الضبط.");
            var devices = await RunProcessAsync(fastboot, "devices", 15000, token, output).ConfigureAwait(false);
            if (!devices.Success) return devices;
            var rows = SafeOutput(devices).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries)).Where(parts => parts.Length >= 2 && String.Equals(parts[1], "fastboot", StringComparison.OrdinalIgnoreCase)).ToList();
            if (rows.Count != 1 || !String.Equals(rows[0][0], approvedSerial, StringComparison.OrdinalIgnoreCase))
                return PhoneToolResult.Failed("تغير جهاز Fastboot بعد التأكيد. ألغيت عملية إعادة الضبط دون مسح.");
            var product = await RunProcessAsync(fastboot, "-s " + Quote(approvedSerial) + " getvar product", 15000, token, output).ConfigureAwait(false);
            if (!product.Success || !HasFastbootProduct(product.Output)) return PhoneToolResult.Failed("تعذر التحقق من المنتج؛ لم تُنفّذ إعادة الضبط.");
            var erase = new StringBuilder();
            var userDataErased = false;
            foreach (var target in new[] { "userdata", "cache" })
            {
                if (token.IsCancellationRequested) return new PhoneToolResult { WasCancelled = true, Success = false, Output = erase + "\nأُلغيت العملية قبل إكمال المسح." };
                var result = await RunProcessAsync(fastboot, "-s " + Quote(approvedSerial) + " erase " + target, 180000, token, output).ConfigureAwait(false);
                var missingCache = target == "cache" && (SafeOutput(result).IndexOf("partition not found", StringComparison.OrdinalIgnoreCase) >= 0 || SafeOutput(result).IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) >= 0 || SafeOutput(result).IndexOf("unknown partition", StringComparison.OrdinalIgnoreCase) >= 0);
                if (result.WasCancelled || result.TimedOut)
                    return new PhoneToolResult { WasCancelled = result.WasCancelled, TimedOut = result.TimedOut, Success = false, Output = erase + Environment.NewLine + "مسح " + target + ": " + SafeOutput(result) + Environment.NewLine + "لم يتم إرسال أمر بديل بعد الإلغاء/المهلة." };
                if (target == "userdata" && !result.Success)
                    return new PhoneToolResult { Success = false, Output = erase + Environment.NewLine + "فشل مسح userdata: " + SafeOutput(result), ErrorMessage = "لم يكتمل مسح بيانات المستخدم." };
                if (target == "userdata") userDataErased = result.Success;
                if (missingCache && userDataErased)
                {
                    erase.AppendLine("مسح cache: غير موجود على جهاز A/B؛ تم تجاوزه بعد نجاح مسح userdata (تحذير غير مانع). " + SafeOutput(result));
                    continue;
                }
                erase.AppendLine("مسح " + target + ": " + (result.Success ? "تم" : "فشل") + " " + SafeOutput(result));
                if (!result.Success) return new PhoneToolResult { Success = false, Output = erase.ToString(), ErrorMessage = "فشل مسح " + target + "; لم يُرسل reboot." };
            }
            var metaErase = await RunProcessAsync(fastboot, "-s " + Quote(approvedSerial) + " erase metadata", 60000, token, output).ConfigureAwait(false);
            if (metaErase.WasCancelled || metaErase.TimedOut)
                return new PhoneToolResult { WasCancelled = metaErase.WasCancelled, TimedOut = metaErase.TimedOut, Success = false, Output = erase + Environment.NewLine + "مسح metadata: " + SafeOutput(metaErase) };
            erase.AppendLine("مسح metadata: " + (metaErase.Success ? "تم" : "غير متاح/تجاوز") + " " + SafeOutput(metaErase));
            var reboot = await RunProcessAsync(fastboot, "-s " + Quote(approvedSerial) + " reboot", 30000, token, output).ConfigureAwait(false);
            erase.AppendLine("إعادة تشغيل الهاتف: " + (reboot.Success ? "تم" : "فشل") + " " + SafeOutput(reboot));
            if (!reboot.Success)
                return new PhoneToolResult { Success = false, Output = erase.ToString(), ErrorMessage = "اكتمل مسح البيانات، لكن إعادة التشغيل فشلت؛ لا تعلن العملية نجاحاً." };
            return new PhoneToolResult { Success = true, Output = erase + Environment.NewLine + "اكتملت إعادة ضبط المصنع وأُعيد تشغيل الهاتف.", DeviceSerial = approvedSerial };
        }

        /// <summary>
        /// إعادة ضبط المصنع بدون Fastboot عبر ADB (يعمل على أجهزة كثيرة) ثم إعادة التشغيل.
        /// </summary>
        public async Task<PhoneToolResult> FactoryResetAdbAsync(CancellationToken token, Action<string> output)
        {
            // Exactly one destructive broadcast is allowed. Confirm the standard Android result=0 response explicitly.
            var reset = await RunAdbAsync("shell am broadcast -p android --receiver-foreground -a android.intent.action.FACTORY_RESET", 20000, token, output).ConfigureAwait(false);
            if (reset.WasCancelled || reset.TimedOut) return reset;
            var text = SafeOutput(reset);
            var broadcastCompleted = Regex.IsMatch(text, @"(?im)^\s*Broadcast completed:", RegexOptions.CultureInvariant);
            var resultZero = Regex.IsMatch(text, @"(?i)\bresult\s*=\s*0\b", RegexOptions.CultureInvariant);
            var resultFailure = Regex.IsMatch(text, @"(?i)\bresult\s*=\s*-1\b", RegexOptions.CultureInvariant);
            var errorText = new[] { "Permission Denial", "SecurityException", "Exception", "Error:", "Unknown command", "Unknown option", "not found" }
                .Any(marker => text.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0);
            if (reset.Success && broadcastCompleted && resultZero && !resultFailure && !errorText)
                return PhoneToolResult.SuccessResult("أكد أندرويد استلام أمر إعادة ضبط المصنع مرة واحدة (Broadcast completed: result=0). لم يُرسل أي أمر بديل. " + text);
            return PhoneToolResult.Failed("لم يؤكد الهاتف قبول أمر إعادة ضبط المصنع. لم يُرسل أمر بديل أو أمر مسح ثانٍ حمايةً من التكرار. " + text);
        }

        internal static bool HasFastbootProduct(string output)
        {
            var match = Regex.Match(output ?? String.Empty, @"(?im)^\s*(?:\(bootloader\)\s*)?product:\s*(?<value>\S+)");
            return match.Success && !String.Equals(match.Groups["value"].Value.Trim(), "unknown", StringComparison.OrdinalIgnoreCase) &&
                !String.Equals(match.Groups["value"].Value.Trim(), "(bootloader)", StringComparison.OrdinalIgnoreCase) &&
                (output ?? String.Empty).IndexOf("unknown variable", StringComparison.OrdinalIgnoreCase) < 0;
        }

        private static string DescribeValue(string value, string fallback)
        {
            return String.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        }

        private static string DescribeBatterySummary(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return "لم تُقرأ";
            var level = Regex.Match(text, @"level:\s*(?<v>\d+)", RegexOptions.IgnoreCase);
            var status = Regex.Match(text, @"status:\s*(?<v>\d+)", RegexOptions.IgnoreCase);
            var temp = Regex.Match(text, @"temperature:\s*(?<v>\d+)", RegexOptions.IgnoreCase);
            var parts = new List<string>();
            if (level.Success) parts.Add("نسبة الشحن " + level.Groups["v"].Value + "%");
            if (status.Success) parts.Add(ArabicBatteryStatus(status.Groups["v"].Value));
            if (temp.Success) parts.Add("الحرارة " + ArabicTemperature(temp.Groups["v"].Value));
            return parts.Count == 0 ? FirstMeaningfulLine(text) : String.Join(" — ", parts);
        }

        private static string FirstMeaningfulLine(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return String.Empty;
            foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("Current Battery Service state", StringComparison.OrdinalIgnoreCase)) continue;
                return line;
            }
            return String.Empty;
        }

        // بطارية: يترجم حقول dumpsys battery الشائعة إلى عربية مفهومة.
        private static string DescribeBattery(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return "لم تُقرأ بيانات البطارية.";
            var lines = new List<string>();
            foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("Current Battery Service state", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = line.Split(new[] { ':' }, 2);
                if (parts.Length < 2) { lines.Add("• " + line); continue; }
                var key = parts[0].Trim().ToLowerInvariant();
                var val = parts[1].Trim();
                switch (key)
                {
                    case "ac powered": lines.Add("• موصول بالكهرباء (AC): " + ArabicYesNo(val)); break;
                    case "usb powered": lines.Add("• موصول بمنفذ USB: " + ArabicYesNo(val)); break;
                    case "wireless powered": lines.Add("• شحن لاسلكي: " + ArabicYesNo(val)); break;
                    case "status": lines.Add("• حالة الشحن: " + ArabicBatteryStatus(val)); break;
                    case "health": lines.Add("• حالة البطارية: " + ArabicBatteryHealth(val)); break;
                    case "present": lines.Add("• البطارية موجودة: " + ArabicYesNo(val)); break;
                    case "level": lines.Add("• نسبة الشحن: " + val + "%"); break;
                    case "voltage": lines.Add("• الجهد: " + val + " ملي فولت"); break;
                    case "temperature": lines.Add("• الحرارة: " + ArabicTemperature(val)); break;
                    case "technology": lines.Add("• نوع البطارية: " + val); break;
                    default: lines.Add("• " + parts[0].Trim() + ": " + val); break;
                }
            }
            return lines.Count == 0 ? "لم تُقرأ بيانات البطارية." : String.Join(Environment.NewLine, lines);
        }


        private static string ArabicYesNo(string value)
        {
            var v = (value ?? String.Empty).Trim();
            return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) ? "نعم" : "لا";
        }

        private static string ArabicBatteryStatus(string value)
        {
            switch ((value ?? String.Empty).Trim().ToLowerInvariant())
            {
                case "1": case "unknown": return "غير معروفة";
                case "2": case "charging": return "جارٍ الشحن";
                case "3": case "discharging": return "يُستهلك (لا يشحن)";
                case "4": case "not charging": return "موصول لكن لا يشحن";
                case "5": case "full": return "ممتلئة";
                default: return value;
            }
        }

        private static string ArabicBatteryHealth(string value)
        {
            switch ((value ?? String.Empty).Trim().ToLowerInvariant())
            {
                case "1": case "unknown": return "غير معروفة";
                case "2": case "good": return "جيدة";
                case "3": case "overheat": return "ساخنة";
                case "4": case "dead": return "تالفة";
                case "5": case "over voltage": return "جهد زائد";
                case "6": case "unspecified failure": return "عطل غير محدد";
                case "7": case "cold": return "باردة";
                default: return value;
            }
        }

        private static string ArabicTemperature(string value)
        {
            double tenths;
            if (Double.TryParse((value ?? String.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out tenths))
                return (tenths / 10d).ToString("0.0", CultureInfo.InvariantCulture) + " درجة مئوية";
            return value;
        }

        // ذاكرة: يقرأ إجمالي/المتاح من dumpsys meminfo ويعرضه بالعربية.
        private static string DescribeMemory(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return "لم تُقرأ بيانات الذاكرة.";
            var lines = new List<string>();
            var total = Regex.Match(text, @"Total RAM:\s*(?<v>[0-9,]+\s*[A-Za-z]*)", RegexOptions.IgnoreCase);
            var free = Regex.Match(text, @"Free RAM:\s*(?<v>[0-9,]+\s*[A-Za-z]*)", RegexOptions.IgnoreCase);
            var used = Regex.Match(text, @"Used RAM:\s*(?<v>[0-9,]+\s*[A-Za-z]*)", RegexOptions.IgnoreCase);
            if (total.Success) lines.Add("• إجمالي الذاكرة: " + total.Groups["v"].Value.Trim());
            if (used.Success) lines.Add("• الذاكرة المستخدمة: " + used.Groups["v"].Value.Trim());
            if (free.Success) lines.Add("• الذاكرة المتاحة: " + free.Groups["v"].Value.Trim());
            var lost = Regex.Match(text, @"Lost RAM:\s*(?<v>[0-9,]+\s*[A-Za-z]*)", RegexOptions.IgnoreCase);
            if (lost.Success) lines.Add("• الذاكرة المفقودة: " + lost.Groups["v"].Value.Trim());
            var apps = Regex.Match(text, @"(?<v>[0-9]+)\s+processes", RegexOptions.IgnoreCase);
            if (apps.Success) lines.Add("• التطبيقات قيد التشغيل: " + apps.Groups["v"].Value.Trim());
            return lines.Count == 0 ? "تعذر استخراج ملخص الذاكرة؛ الجهاز لم يعرض الأرقام المتوقعة." : String.Join(Environment.NewLine, lines);
        }

        // تخزين: يترجم سطر df /data إلى مساحة كلية/مستخدمة/متاحة.
        private static string DescribeStorage(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return "لم تُقرأ بيانات التخزين.";
            var row = Regex.Match(text, @"^(?<fs>\S+)\s+(?<blocks>\d+)\s+(?<used>\d+)\s+(?<avail>\d+)\s+(?<pct>\d+)%\s+(?<mount>\S+)", RegexOptions.Multiline);
            if (!row.Success) return "التخزين /data: " + SafeOutput(new PhoneToolResult { Output = text });
            var blocks = ParseLong(row.Groups["blocks"].Value);
            var used = ParseLong(row.Groups["used"].Value);
            var avail = ParseLong(row.Groups["avail"].Value);
            var pct = row.Groups["pct"].Value;
            return "• المساحة الكلية: " + FormatSize(blocks) + Environment.NewLine +
                   "• المستخدمة: " + FormatSize(used) + " (" + pct + "%)" + Environment.NewLine +
                   "• المتاحة: " + FormatSize(avail);
        }

        private static long ParseLong(string value)
        {
            long parsed;
            return Int64.TryParse((value ?? String.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : 0;
        }

        private static string FormatSize(long kilobytes)
        {
            if (kilobytes <= 0) return "غير معروف";
            var bytes = kilobytes * 1024d;
            if (bytes >= 1024d * 1024d * 1024d) return (bytes / (1024d * 1024d * 1024d)).ToString("0.00", CultureInfo.InvariantCulture) + " جيجابايت";
            if (bytes >= 1024d * 1024d) return (bytes / (1024d * 1024d)).ToString("0.0", CultureInfo.InvariantCulture) + " ميجابايت";
            return (bytes / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " كيلوبايت";
        }

        // يقرأ قيمة getvar من مخرجات fastboot (السطر الذي يحتوي على colon) ويترجمها للعربية.
        private static string DescribeFastbootValue(string output, string expectedKey, string fallback)
        {
            if (String.IsNullOrWhiteSpace(output)) return fallback;
            string value = null;
            foreach (var raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var match = Regex.Match(raw.Trim(), @"^(?:\(bootloader\)\s*)?(?<key>[A-Za-z0-9_]+)\s*:\s*(?<value>.*)$", RegexOptions.IgnoreCase);
                if (!match.Success || !String.Equals(match.Groups["key"].Value, expectedKey, StringComparison.OrdinalIgnoreCase)) continue;
                value = match.Groups["value"].Value.Trim();
                if (value.Length > 0) break;
            }
            if (String.IsNullOrWhiteSpace(value)) return fallback;
            if (expectedKey == "unlocked")
                return value.Equals("yes", StringComparison.OrdinalIgnoreCase) ? "مفتوح (yes)" : value.Equals("no", StringComparison.OrdinalIgnoreCase) ? "مقفل (no)" : value;
            if (expectedKey == "secure")
                return value.Equals("yes", StringComparison.OrdinalIgnoreCase) ? "الحماية مفعّلة (yes)" : value.Equals("no", StringComparison.OrdinalIgnoreCase) ? "الحماية متوقفة (no)" : value;
            return value;
        }

        private static List<string> ParseOperatorNumerics(string output)
        {
            return Regex.Matches(output ?? String.Empty, @"(?<!\d)\d{5,6}(?!\d)")
                .Cast<Match>().Select(match => match.Value)
                .Distinct(StringComparer.Ordinal).ToList();
        }

        private static string ParseOperatorNumeric(string output)
        {
            var values = ParseOperatorNumerics(output);
            return values.Count == 1 ? values[0] : String.Empty;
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
            using (BeginAdbOperation())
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
}

        /// <summary>
        /// «إزالة شاشة السحب (لا يتجاوز PIN)»: يعطّل شاشة القفل غير المحمية (Swipe) فقط عبر
        /// أمر Android الرسمي locksettings set-disabled true، ثم يقرأ الحالة الفعلية بـ
        /// locksettings get-disabled ولا يعلن النجاح إلا إذا أعاد الهاتف true.
        /// قاعدة Android (AOSP): عند وجود قفل آمن (PIN/نمط/كلمة مرور) لا يكون للأمر أثر فوري،
        /// وتبقى get-disabled = false، لذا يعرض البرنامج رفضاً صريحاً ولا يدّعي التجاوز.
        /// إن كان الهاتف يطلب «السماح بتصحيح USB» ينتظر البرنامج موافقة العميل (عدة محاولات).
        /// لا بد من تفعيل USB debugging مسبقاً على الهاتف (إعدادات المطور).
        /// </summary>
        public async Task<PhoneToolResult> DisableSwipeLockscreenAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
            {
            var notes = new StringBuilder();
            notes.AppendLine("=== إزالة شاشة السحب (لا يتجاوز قفل PIN أو النمط أو كلمة المرور) ===");
            var adb = FindTool("PlatformTools", "adb.exe");
            if (adb == null) return PhoneToolResult.Failed("ADB غير مرفق في Tools\\PlatformTools.");
            var ready = await WaitForAdbDeviceAsync(token, output, 45).ConfigureAwait(false);
            if (!ready.Success)
            {
                notes.AppendLine("لم يظهر الهاتف كجهاز ADB مصرّح. تأكد من: تفعيل خيارات المطور ثم تصحيح USB (USB debugging) على الهاتف، ثم اضغط «موافق» على نافذة «السماح بتصحيح USB» التي تظهر على شاشة الهاتف. إن كانت الشاشة مقفلة برمز ولم يسبق السماح لهذا الكمبيوتر فلن يظهر الجهاز؛ في هذه الحالة افتح الشاشة مرة واحدة ووافق ثم أعد المحاولة.");
                return PhoneToolResult.Failed(notes.ToString());
            }
            var wake = await RunAdbAsync("shell input keyevent KEYCODE_WAKEUP", 10000, token, output).ConfigureAwait(false);
            if (!wake.Success) return wake;
            notes.AppendLine("1) إيقاظ الشاشة: تم");
            notes.AppendLine("2) لم تُرسل أوامر لتجاوز شاشة القفل؛ انتقل البرنامج إلى قراءة حالة القفل المسموح بها.");

            var before = await RunAdbAsync("shell locksettings get-disabled", 10000, token, output).ConfigureAwait(false);
            if (before.WasCancelled || before.TimedOut) return before;
            var beforeText = SafeOutput(before);
            if (!before.Success || IsLockSettingsRejected(beforeText))
            {
                notes.AppendLine("3) تعذّر تنفيذ أمر locksettings على هذا الهاتف.");
                notes.AppendLine(DescribeLockSettingsRejection(beforeText));
                notes.AppendLine("الخطوة التالية: إن كان الهاتف محمياً بقفل آمن فقدّم للعميل خيار إعادة ضبط المصنع (Fastboot) مع تنبيه أن كل البيانات ستُمسح.");
                return new PhoneToolResult { Success = false, ExitCode = before.ExitCode, Output = notes.ToString(), ErrorMessage = "أمر locksettings غير متاح على هذا الهاتف." };
            }
            var beforeState = ParseLockScreenDisabled(before);
            if (beforeState == true)
            {
                notes.AppendLine("3) شاشة القفل معطّلة بالفعل على الهاتف (لا يوجد قفل آمن). لم يُرسل أي تغيير.");
                return PhoneToolResult.SuccessResult(notes.ToString());
            }

            var disable = await RunAdbAsync("shell locksettings set-disabled true", 15000, token, output).ConfigureAwait(false);
            if (disable.WasCancelled || disable.TimedOut) return disable;
            var disableText = SafeOutput(disable);
            if (!disable.Success || IsLockSettingsRejected(disableText))
            {
                notes.AppendLine("3) لم يقبل الهاتف أمر إزالة شاشة السحب.");
                notes.AppendLine(DescribeLockSettingsRejection(disableText));
                notes.AppendLine("لجهاز العميل الذي نسي رمزه: الحل الرسمي هو إدخال الرمز الصحيح أو استرداد الحساب الرسمي للشركة المصنّعة، وإلا فإعادة ضبط المصنع (Fastboot) التي تمسح بيانات الهاتف وقد تزيل قفل الشاشة المحلي، لكنها لا تضمن إزالة حماية FRP وقد يطلب Android حساب Google السابق بعد إعادة الضبط.");
                return new PhoneToolResult { Success = false, ExitCode = disable.ExitCode, Output = notes.ToString(), ErrorMessage = "تعذّر تعطيل شاشة السحب على هذا الهاتف." };
            }
            notes.AppendLine("3) إرسال أمر تعطيل شاشة السحب: تم");

            var verify = await RunAdbAsync("shell locksettings get-disabled", 10000, token, output).ConfigureAwait(false);
            if (verify.WasCancelled || verify.TimedOut) return verify;
            var verifyState = ParseLockScreenDisabled(verify);
            if (verifyState == true)
            {
                notes.AppendLine("4) التحقق: الهاتف أعاد get-disabled = true. أفاد Android بأن شاشة القفل معطّلة؛ لم ينفّذ البرنامج أي تجاوز لشاشة القفل.");
                notes.AppendLine("ملاحظة: هذا الإجراء يعمل فقط عندما لا يوجد على الهاتف قفل آمن (PIN أو نمط أو كلمة مرور). أعد شاشة القفل لاحقاً من: الإعدادات ← الأمان ← قفل الشاشة.");
                return PhoneToolResult.SuccessResult(notes.ToString());
            }
            if (verifyState == false)
            {
                notes.AppendLine("4) التحقق: الهاتف أعاد get-disabled = false — شاشة القفل ما زالت مفعّلة.");
                notes.AppendLine("السبب: الهاتف محمي بقفل آمن (PIN أو نمط أو كلمة مرور). أمر Android الرسمي locksettings set-disabled لا يزيل القفل الآمن ولا يتجاوزه؛ هذه قاعدة في نظام أندرويد نفسه وليست نقصاً في البرنامج.");
                notes.AppendLine("الخيارات المتاحة أمام العميل الذي نسي رمزه:");
                notes.AppendLine("• إدخال الرمز الصحيح إن أمكن تذكّره، أو استخدام استرداد الحساب الرسمي للشركة المصنّعة.");
                notes.AppendLine("• إعادة ضبط المصنع من تبويب Fastboot تمسح بيانات الهاتف وقد تزيل قفل الشاشة المحلي، لكنها لا تضمن إزالة حماية FRP وقد يطلب Android حساب Google السابق بعد إعادة الضبط؛ لا تبدأها إلا بموافقة المالك وبعد توضيح فقدان البيانات.");
                notes.AppendLine("• لا توجد طريقة عامة على أجهزة Android الحديثة لإزالة قفل آمن أو استخراج رمزه عبر USB دون Root أو استغلال ثغرة، والبرنامج لا يدّعي غير ذلك.");
                return new PhoneToolResult { Success = false, ExitCode = verify.ExitCode, Output = notes.ToString(), ErrorMessage = "الهاتف محمي بقفل آمن ولا يمكن تعطيله عبر ADB." };
            }
            notes.AppendLine("4) تعذّر قراءة حالة شاشة القفل من مخرجات الهاتف: " + SafeOutput(verify));
            notes.AppendLine("لم يتم التحقق من نجاح العملية؛ راجع الهاتف يدوياً أو أعد المحاولة.");
            return new PhoneToolResult { Success = false, ExitCode = verify.ExitCode, Output = notes.ToString(), ErrorMessage = "تعذّر التحقق من حالة شاشة القفل." };
                    }
}

        // يقرأ مخرجات locksettings get-disabled: يعيد true/false عند قراءة قيمة واضحة، أو null عند غير ذلك.
        private static bool? ParseLockScreenDisabled(PhoneToolResult result)
        {
            if (result == null || !result.Success) return null;
            var match = Regex.Match(SafeOutput(result), @"(?im)^\s*(?<value>true|false)\s*$");
            if (!match.Success) return null;
            return String.Equals(match.Groups["value"].Value, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLockSettingsRejected(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return false;
            var lower = text.ToLowerInvariant();
            return lower.Contains("permission denial") || lower.Contains("securityexception") ||
                   lower.Contains("unknown command") || lower.Contains("error while executing") ||
                   lower.Contains("old credential") || lower.Contains("lock credential") ||
                   (lower.Contains("not found") && lower.Contains("locksettings")) ||
                   (lower.Contains("does not exist") && lower.Contains("locksettings")) ||
                   (lower.Contains("no such file") && lower.Contains("locksettings"));
        }

        private static string DescribeLockSettingsRejection(string text)
        {
            var lower = (text ?? String.Empty).ToLowerInvariant();
            if (lower.Contains("old credential") || lower.Contains("lock credential") || lower.Contains("didn't match"))
                return "السبب: الهاتف محمي بقفل آمن (PIN أو نمط أو كلمة مرور)، وأمر Android الرسمي لا يزيل القفل الآمن ولا يتجاوزه.";
            if (lower.Contains("permission denial") || lower.Contains("securityexception"))
                return "السبب: الهاتف رفض الأمر بسبب الصلاحيات؛ قفل الشاشة لا يمكن تغييره من ADB العادي على هذا الجهاز.";
            if (lower.Contains("not found") || lower.Contains("unknown command") || lower.Contains("does not exist"))
                return "السبب: إصدار أندرويد على هذا الهاتف لا يدعم أمر locksettings (يتوفر عادة من Android 7).";
            return "مخرجات الهاتف: " + text;
        }

        // ينتظر ظهور جهاز ADB بحالة device حتى يضغط العميل «موافق» على نافذة التصريح في الهاتف.
        private async Task<PhoneToolResult> WaitForAdbDeviceAsync(CancellationToken token, Action<string> output, int seconds)
        {
            var adb = FindTool("PlatformTools", "adb.exe");
            if (adb == null) return PhoneToolResult.Failed("ADB غير مرفق.");
            var budgetMs = Math.Max(1000L, (long)Math.Max(1, seconds) * 1000L);
            var watch = Stopwatch.StartNew();
            var context = _adbOperation.Value;
            while (watch.ElapsedMilliseconds < budgetMs)
            {
                if (token.IsCancellationRequested) return PhoneToolResult.Cancelled("أُلغيت مهلة انتظار تصريح ADB.");
                var remaining = Math.Max(1000L, budgetMs - watch.ElapsedMilliseconds);
                var timeout = (int)Math.Min(5000L, remaining);
                var devices = await RunProcessAsync(adb, "devices", timeout, token, output).ConfigureAwait(false);
                if (devices.WasCancelled) return devices;
                var rows = SafeOutput(devices).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(line => !line.TrimStart().StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
                    .Select(line => line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                    .Where(parts => parts.Length >= 2).ToList();
                var readyRows = rows.Where(parts => String.Equals(parts[1], "device", StringComparison.OrdinalIgnoreCase)).ToList();
                var pinned = context == null ? null : context.Serial;
                if (!String.IsNullOrWhiteSpace(pinned))
                {
                    if (readyRows.Any(parts => String.Equals(parts[0], pinned, StringComparison.OrdinalIgnoreCase)))
                        return PhoneToolResult.SuccessResult("الجهاز المحدد جاهز عبر ADB: " + pinned);
                    if (rows.Any(parts => String.Equals(parts[0], pinned, StringComparison.OrdinalIgnoreCase) &&
                        (String.Equals(parts[1], "recovery", StringComparison.OrdinalIgnoreCase) || String.Equals(parts[1], "sideload", StringComparison.OrdinalIgnoreCase))))
                        return PhoneToolResult.Failed("الجهاز المحدد في وضع recovery/sideload وليس وضع ADB device المطلوب لهذه العملية.");
                }
                else
                {
                    string preferred;
                    lock (_adbDeviceSync) preferred = _selectedAdbSerial;
                    var preferredRow = String.IsNullOrWhiteSpace(preferred) ? null : readyRows.FirstOrDefault(parts =>
                        String.Equals(parts[0], preferred, StringComparison.OrdinalIgnoreCase));
                    if (preferredRow != null)
                    {
                        if (context != null) context.Serial = preferredRow[0];
                        return PhoneToolResult.SuccessResult("تم تثبيت الجهاز المختار لهذه العملية عبر ADB: " + preferredRow[0]);
                    }
                    if (readyRows.Count == 1)
                    {
                        if (context != null) context.Serial = readyRows[0][0];
                        return PhoneToolResult.SuccessResult("تم تثبيت الجهاز لهذه العملية عبر ADB: " + readyRows[0][0]);
                    }
                    if (readyRows.Count > 1)
                        return PhoneToolResult.Failed("يوجد أكثر من هاتف ADB مصرح؛ اختر الرقم التسلسلي للجهاز المقصود قبل المتابعة.");
                }
                if (rows.Any(parts => String.Equals(parts[1], "unauthorized", StringComparison.OrdinalIgnoreCase)))
                    output?.Invoke("الهاتف متصل لكنه بانتظار تصريح: اضغط «موافق» على نافذة «السماح بتصحيح USB» على شاشة الهاتف...");
                else if (rows.Any(parts => String.Equals(parts[1], "recovery", StringComparison.OrdinalIgnoreCase) || String.Equals(parts[1], "sideload", StringComparison.OrdinalIgnoreCase)))
                    return PhoneToolResult.Failed("الجهاز متصل في وضع recovery/sideload؛ هذه العملية تتطلب حالة ADB device.");
                var delay = (int)Math.Min(1000L, Math.Max(0L, budgetMs - watch.ElapsedMilliseconds));
                if (delay > 0) await Task.Delay(delay, token).ConfigureAwait(false);
            }
            return PhoneToolResult.Failed("لم يظهر الهاتف كجهاز ADB بحالة device خلال " + seconds.ToString(CultureInfo.InvariantCulture) + " ثانية.");
        }

        public Task<PhoneToolResult> RebootRecoveryAsync(CancellationToken token) { return RunAdbOperationAsync(() => RunAdbAsync("reboot recovery", 15000, token, null)); }
        public Task<PhoneToolResult> RebootBootloaderAsync(CancellationToken token) { return RunAdbOperationAsync(() => RunAdbAsync("reboot bootloader", 15000, token, null)); }

        private async Task<PhoneToolResult> RunAdbOperationAsync(Func<Task<PhoneToolResult>> operation)
        {
            using (BeginAdbOperation()) return await operation().ConfigureAwait(false);
        }

        public async Task<PhoneToolResult> FormatFastbootAsync(string approvedSerial, CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
            {
            var fastboot = FindTool("PlatformTools", "fastboot.exe");
            if (fastboot == null) return PhoneToolResult.Failed("Fastboot غير مرفق.");
            var devices = await RunProcessAsync(fastboot, "devices", 15000, token, output).ConfigureAwait(false);
            if (!devices.Success) return devices;
            var rows = SafeOutput(devices).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries)).Where(parts => parts.Length >= 2 && String.Equals(parts[1], "fastboot", StringComparison.OrdinalIgnoreCase)).ToList();
            if (rows.Count != 1 || !String.Equals(rows[0][0], approvedSerial, StringComparison.OrdinalIgnoreCase))
                return PhoneToolResult.Failed("تغير جهاز Fastboot بعد التأكيد. ألغيت العملية دون مسح.");
            var product = await RunProcessAsync(fastboot, "-s " + Quote(approvedSerial) + " getvar product", 15000, token, output).ConfigureAwait(false);
            if (!product.Success || !HasFastbootProduct(product.Output)) return PhoneToolResult.Failed("تعذر التحقق من المنتج؛ لم ينفّذ المسح.");
            var wipe = await RunProcessAsync(fastboot, "-s " + Quote(approvedSerial) + " -w", 180000, token, output).ConfigureAwait(false);
            if (!wipe.Success) return new PhoneToolResult { Success = false, WasCancelled = wipe.WasCancelled, TimedOut = wipe.TimedOut, Output = wipe.Output, ErrorMessage = wipe.ErrorMessage };
            var reboot = await RunProcessAsync(fastboot, "-s " + Quote(approvedSerial) + " reboot", 30000, token, output).ConfigureAwait(false);
            return new PhoneToolResult { Success = reboot.Success, WasCancelled = reboot.WasCancelled, TimedOut = reboot.TimedOut,
                Output = "مخرجات المسح:" + Environment.NewLine + SafeOutput(wipe) + Environment.NewLine + "مخرجات إعادة التشغيل:" + Environment.NewLine + SafeOutput(reboot),
                ErrorMessage = reboot.Success ? String.Empty : "نجح المسح لكن فشلت إعادة التشغيل." };
                    }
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
                    using (var launched = Process.Start(new ProcessStartInfo { FileName = "notepad.exe", Arguments = Quote(LastDiagnosticReportPath), UseShellExecute = false, CreateNoWindow = false, WindowStyle = ProcessWindowStyle.Normal }))
                    {
                        if (launched == null) return PhoneToolResult.Failed("تعذر بدء المفكرة.");
                    }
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
                    using (var launched = Process.Start(start))
                    {
                        if (launched == null) return PhoneToolResult.Failed("تعذر بدء scrcpy.");
                    }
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
                    using (var launched = Process.Start(new ProcessStartInfo { FileName = exe, WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = true, WindowStyle = ProcessWindowStyle.Normal }))
                    {
                        if (launched == null) return PhoneToolResult.Failed("تعذر بدء Heimdall.");
                    }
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
            var safeCustomer = SafeDirectorySegment(customerName, "عميل_عام");
            var safeCategory = SafeDirectorySegment(category, "Files");
            var root = Path.GetFullPath(CustomerRoot);
            var path = Path.GetFullPath(Path.Combine(root, safeCustomer, safeCategory));
            var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("مسار مجلد العميل غير صالح.");
            Directory.CreateDirectory(path);
            return path;
        }

        private static string SafeDirectorySegment(string value, string fallback)
        {
            var safe = Regex.Replace((value ?? String.Empty).Trim(), @"[<>:""/\\|?*\x00-\x1F]", "_");
            safe = Regex.Replace(safe, @"[. ]+$", String.Empty).Trim(' ', '.', '_');
            if (safe.Length == 0 || safe == "." || safe == "..") safe = fallback;
            var stem = Path.GetFileNameWithoutExtension(safe);
            var reserved = new HashSet<string>(new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }, StringComparer.OrdinalIgnoreCase);
            if (reserved.Contains(stem)) safe = "_" + safe;
            if (safe.Length > 60) safe = safe.Substring(0, 60).TrimEnd(' ', '.');
            return String.IsNullOrWhiteSpace(safe) ? fallback : safe;
        }

        private async Task<PhoneToolResult> RunAdbAsync(string command, int timeout, CancellationToken token, Action<string> output, bool requireSideload = false)
        {
            var adb = FindTool("PlatformTools", "adb.exe");
            if (adb == null) return PhoneToolResult.Failed("ADB غير مرفق في Tools\\PlatformTools.");
            var devices = await RunProcessAsync(adb, "devices", 15000, token, output).ConfigureAwait(false);
            if (!devices.Success) return devices;
            var rows = SafeOutput(devices).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !line.TrimStart().StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
                .Select(line => line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length >= 2 && (requireSideload
                    ? String.Equals(parts[1], "sideload", StringComparison.OrdinalIgnoreCase)
                    : String.Equals(parts[1], "device", StringComparison.OrdinalIgnoreCase))).ToList();
            var context = _adbOperation.Value;
            string serial = context == null ? null : context.Serial;
            if (String.IsNullOrWhiteSpace(serial))
            {
                string preferred;
                lock (_adbDeviceSync) preferred = _selectedAdbSerial;
                var preferredRow = String.IsNullOrWhiteSpace(preferred) ? null : rows.FirstOrDefault(parts => String.Equals(parts[0], preferred, StringComparison.OrdinalIgnoreCase));
                if (preferredRow != null) serial = preferredRow[0];
                else if (rows.Count == 1) serial = rows[0][0];
                else return PhoneToolResult.Failed(rows.Count == 0
                    ? (requireSideload ? "لم يظهر أي جهاز في حالة sideload؛ أدخل الهاتف إلى وضع ADB sideload أولاً." : "لم يتم العثور على جهاز ADB مصرح. فعّل USB debugging ووافق على رسالة الكمبيوتر في الهاتف.")
                    : "يوجد أكثر من جهاز مناسب متصل؛ اختر الرقم التسلسلي للجهاز المقصود قبل بدء العملية.");
                if (context != null) context.Serial = serial; // Auto-discovery is pinned only to this operation; never mutates user selection.
            }
            var pinnedDevicePresent = rows.Any(parts => String.Equals(parts[0], serial, StringComparison.OrdinalIgnoreCase));
            if (!pinnedDevicePresent)
                return PhoneToolResult.Failed("انقطع الهاتف المحدد أو تغيّر اتصاله. أُوقفت العملية؛ لم يتم تحويل الأوامر تلقائياً إلى هاتف آخر. الرقم التسلسلي المثبّت: " + serial);
            var adbCommand = command ?? String.Empty;
            if (adbCommand.StartsWith("shell ", StringComparison.OrdinalIgnoreCase))
                adbCommand = "shell " + Quote(adbCommand.Substring(6));
            return await RunProcessAsync(adb, "-s " + Quote(serial) + " " + adbCommand, timeout, token, output).ConfigureAwait(false);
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
                        var stdoutClosed = new TaskCompletionSource<bool>();
                        var stderrClosed = new TaskCompletionSource<bool>();
                        {
                        DataReceivedEventHandler stdoutHandler = delegate(object sender, DataReceivedEventArgs args)
                        {
                            if (args.Data == null) { stdoutClosed.TrySetResult(true); return; }
                            lock (sync) collected.AppendLine(args.Data);
                            if (output != null) { try { output(args.Data); } catch (Exception callbackError) { System.Diagnostics.Trace.TraceWarning("Phone output callback failed; pipe draining continues: " + callbackError.Message); } }
                        };
                        DataReceivedEventHandler stderrHandler = delegate(object sender, DataReceivedEventArgs args)
                        {
                            if (args.Data == null) { stderrClosed.TrySetResult(true); return; }
                            lock (sync) collected.AppendLine(args.Data);
                            if (output != null) { try { output(args.Data); } catch (Exception callbackError) { System.Diagnostics.Trace.TraceWarning("Phone output callback failed; pipe draining continues: " + callbackError.Message); } }
                        };
                        process.OutputDataReceived += stdoutHandler;
                        process.ErrorDataReceived += stderrHandler;
                        process.Start();
                        process.BeginOutputReadLine();
                        process.BeginErrorReadLine();
                        var watch = Stopwatch.StartNew();
                        while (!process.WaitForExit(150))
                        {
                            if (token.IsCancellationRequested)
                            {
                                try { process.Kill(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                                try { process.WaitForExit(3000); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                                return PhoneToolResult.Cancelled("ألغى المستخدم العملية وتم إيقاف الأمر الخارجي.");
                            }
                            if (watch.ElapsedMilliseconds >= Math.Max(1000, timeout))
                            {
                                try { process.Kill(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                                try { process.WaitForExit(3000); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                                return PhoneToolResult.TimedOutResult("انتهت مهلة التنفيذ بعد " + timeout.ToString(CultureInfo.InvariantCulture) + " ms.");
                            }
                        }
                        // Process exit may precede the final asynchronous stdout/stderr callbacks.
                        // Drain them for a bounded period only; never block this worker indefinitely.
                        var drainWatch = Stopwatch.StartNew();
                        var drain = Task.WhenAll(stdoutClosed.Task, stderrClosed.Task);
                        var drainRemaining = Math.Max(0, 1500 - (int)drainWatch.ElapsedMilliseconds);
                        if (!drain.IsCompleted && drainRemaining > 0) drain.Wait(drainRemaining);
                        string text; lock (sync) text = collected.ToString();
                        return new PhoneToolResult { Success = process.ExitCode == 0, ExitCode = process.ExitCode, Output = text, ErrorMessage = process.ExitCode == 0 ? String.Empty : "Exit code " + process.ExitCode.ToString(CultureInfo.InvariantCulture) };
                        }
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
            var context = _adbOperation.Value;
            var selected = context == null ? null : context.Serial;
            if (String.IsNullOrWhiteSpace(selected))
            {
                string preferred; lock (_adbDeviceSync) preferred = _selectedAdbSerial;
                var match = String.IsNullOrWhiteSpace(preferred) ? null : rows.FirstOrDefault(x => String.Equals(x[0], preferred, StringComparison.OrdinalIgnoreCase));
                if (match != null) selected = match[0];
                else if (rows.Count == 1) selected = rows[0][0];
                else return "غير متاح";
                if (context != null) context.Serial = selected;
            }
            if (!rows.Any(x => String.Equals(x[0], selected, StringComparison.OrdinalIgnoreCase))) return "غير متاح";
            // Query the handset's advertised hardware serial for display only. All command
            // routing remains pinned to context.Serial (the adb transport serial), never this value.
            var serialResult = await RunProcessAsync(adb, "-s " + Quote(selected) + " get-serialno", 10000, token, output).ConfigureAwait(false);
            var returnedSerial = serialResult.Success ? SafeOutput(serialResult).Trim() : String.Empty;
            if (String.IsNullOrWhiteSpace(returnedSerial) || String.Equals(returnedSerial, "unknown", StringComparison.OrdinalIgnoreCase))
                returnedSerial = selected;
            return returnedSerial;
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
            var raw = (text ?? String.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(line => line.IndexOf("operator", StringComparison.OrdinalIgnoreCase) >= 0 || line.IndexOf("networktype", StringComparison.OrdinalIgnoreCase) >= 0 || line.IndexOf("dataNetworkType", StringComparison.OrdinalIgnoreCase) >= 0 || line.IndexOf("voiceNetworkType", StringComparison.OrdinalIgnoreCase) >= 0)
                .Take(40).ToArray();
            if (raw.Length == 0) return "لم تعرض طبقة الاتصالات نوع الشبكة ضمن الصلاحيات المتاحة.";
            var translated = new List<string>();
            foreach (var line in raw)
            {
                var trimmed = line.Trim();
                var parts = trimmed.Split(new[] { '=' }, 2);
                if (parts.Length == 2)
                {
                    var key = parts[0].Trim();
                    var value = CleanNetworkValue(parts[1]);
                    var label = key.IndexOf("dataNetworkType", StringComparison.OrdinalIgnoreCase) >= 0 ? "نوع شبكة البيانات"
                        : key.IndexOf("voiceNetworkType", StringComparison.OrdinalIgnoreCase) >= 0 ? "نوع شبكة المكالمات"
                        : key.IndexOf("networktype", StringComparison.OrdinalIgnoreCase) >= 0 ? "نوع الشبكة"
                        : key.IndexOf("sim.operator", StringComparison.OrdinalIgnoreCase) >= 0 ? "مشغّل الشريحة"
                        : "المشغّل الحالي";
                    translated.Add("• " + label + ": " + value);
                }
                else
                {
                    translated.Add("• " + ArabicNetworkWords(trimmed));
                }
            }
            return translated.Count == 0 ? "لم تعرض طبقة الاتصالات نوع الشبكة ضمن الصلاحيات المتاحة." : String.Join(Environment.NewLine, translated.Distinct());
        }

        private static string CleanNetworkValue(string value)
        {
            var cleaned = (value ?? String.Empty).Trim().Trim('{', '}', '"', '\'', ' ');
            if (cleaned.Length == 0 || cleaned.Equals("null", StringComparison.OrdinalIgnoreCase)) return "غير معروف";
            return ArabicNetworkWords(cleaned);
        }

        private static string ArabicNetworkWords(string value)
        {
            var text = (value ?? String.Empty).Trim();
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "UNKNOWN", "غير معروفة" }, { "LTE", "شبكة LTE (4G)" }, { "LTE_CA", "شبكة LTE متقدمة (4G+)" },
                { "NR", "شبكة 5G" }, { "HSPA", "شبكة HSPA (3G)" }, { "HSPAP", "شبكة HSPA+ (3G)" },
                { "HSDPA", "شبكة HSDPA (3G)" }, { "HSUPA", "شبكة HSUPA (3G)" }, { "UMTS", "شبكة UMTS (3G)" },
                { "EDGE", "شبكة EDGE (2G)" }, { "GPRS", "شبكة GPRS (2G)" }, { "GSM", "شبكة GSM (2G)" },
                { "CDMA", "شبكة CDMA" }, { "EVDO_A", "شبكة EVDO" }, { "IDEN", "شبكة IDEN" }, { "IWLAN", "شبكة Wi-Fi للاتصال" }
            };
            string hit;
            if (map.TryGetValue(text, out hit)) return hit;
            var upper = text.ToUpperInvariant();
            if (map.TryGetValue(upper, out hit)) return hit;
            return text;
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
        public static PhoneToolResult TimedOutResult(string message) { return new PhoneToolResult { Success = false, TimedOut = true, ExitCode = -1, Output = message ?? String.Empty }; }
        public static PhoneToolResult Cancelled(string message) { return new PhoneToolResult { Success = false, WasCancelled = true, ExitCode = -1, Output = message ?? String.Empty }; }
    }
}
