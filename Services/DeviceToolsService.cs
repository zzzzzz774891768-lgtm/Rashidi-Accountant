using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Rashidi.Accountant.Windows.Services
{
    /// <summary>
    /// Runs the optional, bundled Android/PhotoRec utilities without blocking the WPF UI.
    /// External executables are resolved only from the application directory.
    /// </summary>
    public sealed class DeviceToolsService
    {
        private const int DefaultTimeoutMilliseconds = 15000;
        private const string FastbootWipeArgument = "-w";
        private readonly string _baseDirectory;

        public DeviceToolsService()
            : this(AppDomain.CurrentDomain.BaseDirectory)
        {
        }

        internal DeviceToolsService(string baseDirectory)
        {
            _baseDirectory = Path.GetFullPath(baseDirectory ?? AppDomain.CurrentDomain.BaseDirectory);
        }

        public string PlatformToolsDirectory { get { return Path.Combine(_baseDirectory, "Tools", "PlatformTools"); } }
        public string RecoveryDirectory { get { return Path.Combine(_baseDirectory, "Tools", "Recovery"); } }
        public string AdbPath { get { return Path.Combine(PlatformToolsDirectory, "adb.exe"); } }
        public string FastbootPath { get { return Path.Combine(PlatformToolsDirectory, "fastboot.exe"); } }

        public bool IsAdbAvailable { get { return File.Exists(AdbPath); } }
        public bool IsFastbootAvailable { get { return File.Exists(FastbootPath); } }

        public async Task<AndroidDeviceInfo> ReadConnectedDeviceInfoAsync()
        {
            EnsureTool(AdbPath, "لم يتم العثور على adb.exe ضمن Tools\\PlatformTools.");
            var devices = await RunProcessAsync(AdbPath, "devices", DefaultTimeoutMilliseconds).ConfigureAwait(false);
            if (!devices.Success)
                throw new InvalidOperationException(DescribeFailure("تعذر فحص أجهزة ADB", devices));

            var deviceLines = (devices.StandardOutput ?? String.Empty)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !line.TrimStart().StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .ToList();

            var unauthorized = deviceLines.FirstOrDefault(line => line.EndsWith("unauthorized", StringComparison.OrdinalIgnoreCase));
            if (unauthorized != null)
                throw new InvalidOperationException("الهاتف ظاهر عبر USB لكنه غير مصرّح. افتح شاشة الهاتف ووافق على رسالة USB debugging ثم أعد الفحص.");

            var connected = deviceLines
                .Select(line => line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length >= 2 && String.Equals(parts[1], "device", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (connected.Count == 0)
            {
                var offline = deviceLines.Any(line => line.EndsWith("offline", StringComparison.OrdinalIgnoreCase));
                throw new InvalidOperationException(offline
                    ? "الهاتف متصل لكنه في حالة offline. افصل كابل USB وأعد توصيله ثم وافق على USB debugging."
                    : "لم يتم العثور على هاتف مصرح عبر ADB. فعّل خيارات المطور وتصحيح USB، وتأكد من تعريف USB والكابل.");
            }
            if (connected.Count > 1)
                throw new InvalidOperationException("تم العثور على أكثر من جهاز ADB. افصل الأجهزة الإضافية واترك هاتفاً واحداً فقط.");

            // Keep the transport serial returned by `adb devices`; get-serialno can return
            // a different logical value and must never redirect subsequent commands.
            var transportSerial = connected[0][0];
            var serialQuery = await RunProcessAsync(AdbPath, "-s " + QuoteArgument(transportSerial) + " get-serialno", 10000).ConfigureAwait(false);
            var returnedSerial = serialQuery.Success ? (serialQuery.StandardOutput ?? String.Empty).Trim() : String.Empty;
            var hasDeviceSerial = !String.IsNullOrWhiteSpace(returnedSerial) &&
                !String.Equals(returnedSerial, "unknown", StringComparison.OrdinalIgnoreCase);
            if (!hasDeviceSerial) returnedSerial = transportSerial;
            // A valid device serial is display metadata. Follow-up adb commands always use transportSerial.
            var serial = returnedSerial;
            var propertiesResult = await RunProcessAsync(AdbPath, "-s " + QuoteArgument(transportSerial) + " shell getprop", DefaultTimeoutMilliseconds).ConfigureAwait(false);
            if (!propertiesResult.Success)
                throw new InvalidOperationException(DescribeFailure("تعذر قراءة خصائص الهاتف", propertiesResult));

            var batteryResult = await RunProcessAsync(AdbPath, "-s " + QuoteArgument(transportSerial) + " shell dumpsys battery", 12000).ConfigureAwait(false);
            var props = ParseProperties(propertiesResult.StandardOutput);
            var board = GetProperty(props, "ro.board.platform");
            var hardware = GetProperty(props, "ro.hardware");
            var info = new AndroidDeviceInfo
            {
                SerialNumber = serial,
                Model = GetProperty(props, "ro.product.model"),
                Manufacturer = GetProperty(props, "ro.product.manufacturer"),
                DeviceName = GetProperty(props, "ro.product.device"),
                BoardPlatform = board,
                Hardware = hardware,
                ProcessorFamily = DetectProcessor(board, hardware),
                AndroidVersion = GetProperty(props, "ro.build.version.release"),
                BatterySummary = batteryResult.Success ? SummarizeBattery(batteryResult.StandardOutput) : "تعذر قراءة حالة البطارية"
            };
            return info;
        }

        public async Task<DeviceCommandResult> RebootToRecoveryAsync()
        {
            return await RunAdbDeviceCommandAsync("reboot recovery", 12000).ConfigureAwait(false);
        }

        public async Task<DeviceCommandResult> RebootToBootloaderAsync()
        {
            return await RunAdbDeviceCommandAsync("reboot bootloader", 12000).ConfigureAwait(false);
        }

        public async Task<DeviceCommandResult> OpenApnSettingsAsync()
        {
            return await RunAdbDeviceCommandAsync("shell am start -a android.settings.APN_SETTINGS", 15000).ConfigureAwait(false);
        }

        public async Task<DeviceCommandResult> OpenMobileNetworkSettingsAsync()
        {
            var attempts = new[]
            {
                "shell am start -n com.android.settings/.RadioInfo",
                "shell am start -n com.android.phone/.settings.MobileNetworkSettings"
            };
            DeviceCommandResult last = null;
            foreach (var args in attempts)
            {
                last = await RunAdbDeviceCommandAsync(args, 15000).ConfigureAwait(false);
                if (last.Success && !ContainsActivityError(last.Output)) return last;
            }
            if (last == null) return DeviceCommandResult.Failed("لم يتم تنفيذ أمر فتح إعدادات الشبكة.");
            return DeviceCommandResult.Failed("لم يسمح الهاتف بفتح شاشة معلومات الشبكة مباشرة. افتح إعدادات الشبكة يدوياً من الهاتف. " + last.Output);
        }

        public async Task<DeviceCommandResult> GetFastbootProductAsync()
        {
            EnsureTool(FastbootPath, "لم يتم العثور على fastboot.exe ضمن Tools\\PlatformTools.");
            var serial = await GetSingleFastbootSerialAsync().ConfigureAwait(false);
            if (!serial.Success) return serial;
            var result = await RunProcessAsync(FastbootPath, "-s " + QuoteArgument(serial.DeviceSerial) + " getvar product", DefaultTimeoutMilliseconds).ConfigureAwait(false);
            if (!result.Success) return result;
            if (!HasFastbootProduct(result.Output))
                return DeviceCommandResult.Failed("اتصل Fastboot بالجهاز لكنه لم يُرجع اسم المنتج. لم يتم تنفيذ أي مسح. " + result.Output);
            result.DeviceSerial = serial.DeviceSerial;
            return result;
        }

        /// <summary>
        /// Performs the official fastboot -w erase only after caller-side double confirmation.
        /// The exact serial shown during confirmation is re-checked and explicitly targeted.
        /// </summary>
        public async Task<DeviceCommandResult> FormatFastbootAsync(string expectedDeviceSerial)
        {
            EnsureTool(FastbootPath, "لم يتم العثور على fastboot.exe ضمن Tools\\PlatformTools.");
            if (String.IsNullOrWhiteSpace(expectedDeviceSerial))
                return DeviceCommandResult.Failed("تعذر تحديد الرقم التسلسلي لجهاز Fastboot الموافق عليه. لم يتم تنفيذ أي مسح.");

            var serialCheck = await GetSingleFastbootSerialAsync().ConfigureAwait(false);
            if (!serialCheck.Success) return serialCheck;
            if (!String.Equals(serialCheck.DeviceSerial, expectedDeviceSerial, StringComparison.OrdinalIgnoreCase))
                return DeviceCommandResult.Failed("تغيّر جهاز Fastboot بعد شاشة التأكيد. أُلغيت عملية المسح حمايةً من مسح جهاز آخر.");

            var product = await RunProcessAsync(FastbootPath, "-s " + QuoteArgument(expectedDeviceSerial) + " getvar product", DefaultTimeoutMilliseconds).ConfigureAwait(false);
            if (!product.Success || !HasFastbootProduct(product.Output))
                return DeviceCommandResult.Failed("تعذر إعادة التحقق من product قبل المسح. لم يتم تنفيذ أي مسح. " + product.Output, product.ExitCode, product.TimedOut);

            var wipe = await RunProcessAsync(FastbootPath, "-s " + QuoteArgument(expectedDeviceSerial) + " " + FastbootWipeArgument, 180000).ConfigureAwait(false);
            if (!wipe.Success)
                return DeviceCommandResult.Failed("فشل أمر المسح fastboot -w. لم يتم إرسال أمر إعادة التشغيل تلقائياً. " + wipe.Output, wipe.ExitCode, wipe.TimedOut);

            var reboot = await RunProcessAsync(FastbootPath, "-s " + QuoteArgument(expectedDeviceSerial) + " reboot", 45000).ConfigureAwait(false);
            if (!reboot.Success)
                return DeviceCommandResult.Failed("اكتمل أمر المسح، لكن تعذر تنفيذ fastboot reboot. أعد تشغيل الهاتف يدوياً. " + wipe.Output + Environment.NewLine + reboot.Output, reboot.ExitCode, reboot.TimedOut);
            return DeviceCommandResult.Completed("اكتمل fastboot -w ثم fastboot reboot على الجهاز " + expectedDeviceSerial + ".", wipe.Output + Environment.NewLine + reboot.Output);
        }

        private async Task<DeviceCommandResult> GetSingleFastbootSerialAsync()
        {
            var devices = await RunProcessAsync(FastbootPath, "devices", DefaultTimeoutMilliseconds).ConfigureAwait(false);
            if (!devices.Success) return devices;
            var serials = (devices.StandardOutput ?? String.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length >= 2 && String.Equals(parts[1], "fastboot", StringComparison.OrdinalIgnoreCase))
                .Select(parts => parts[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (serials.Count == 0)
                return DeviceCommandResult.Failed("لم يتم العثور على جهاز في وضع Fastboot. أعد تشغيل الهاتف إلى bootloader وتحقق من تعريف USB.");
            if (serials.Count > 1)
                return DeviceCommandResult.Failed("يوجد أكثر من جهاز Fastboot متصل. اترك جهازاً واحداً فقط قبل تنفيذ الأوامر الحساسة.");
            return new DeviceCommandResult { Success = true, ExitCode = 0, DeviceSerial = serials[0], Output = "Fastboot device: " + serials[0], StandardOutput = devices.StandardOutput ?? String.Empty, StandardError = devices.StandardError ?? String.Empty };
        }

        public RecoveryLaunchResult LaunchRecoveryTool()
        {
            if (!Directory.Exists(RecoveryDirectory))
                return RecoveryLaunchResult.Failed("مجلد أدوات الاستعادة غير موجود: Tools\\Recovery.");

            string executable = null;
            var preferred = Path.Combine(RecoveryDirectory, "qphotorec_win.exe");
            var fallback = Path.Combine(RecoveryDirectory, "photorec_win.exe");
            if (File.Exists(preferred)) executable = preferred;
            else if (File.Exists(fallback)) executable = fallback;
            else
            {
                try
                {
                    executable = Directory.GetFiles(RecoveryDirectory, "qphotorec_win.exe", SearchOption.AllDirectories).FirstOrDefault()
                        ?? Directory.GetFiles(RecoveryDirectory, "photorec_win.exe", SearchOption.AllDirectories).FirstOrDefault();
                }
                catch (IOException scanError) { System.Diagnostics.Trace.TraceWarning("Optional recovery-tool directory scan failed: " + scanError.Message); }
            }

            if (String.IsNullOrEmpty(executable) || !File.Exists(executable))
                return RecoveryLaunchResult.Failed("أداة PhotoRec غير مدمجة في هذه النسخة. تحقق من تنزيل Tools\\Recovery أثناء بناء GitHub Actions.");

            try
            {
                var start = new ProcessStartInfo
                {
                    FileName = executable,
                    WorkingDirectory = Path.GetDirectoryName(executable),
                    UseShellExecute = true,
                    Verb = IsCurrentUserAdministrator() ? String.Empty : "runas",
                    WindowStyle = ProcessWindowStyle.Normal
                };
                using (var launched = Process.Start(start))
                {
                    if (launched == null) return RecoveryLaunchResult.Failed("تعذر بدء أداة الاستعادة.");
                }
                return RecoveryLaunchResult.Started(executable, "تم فتح أداة استعادة الملفات. اختر قرص الذاكرة/الفلاش الصحيح واحفظ الملفات المستعادة على قرص آخر.");
            }
            catch (Exception ex)
            {
                return RecoveryLaunchResult.Failed("تعذر تشغيل أداة الاستعادة: " + ex.Message);
            }
        }

        private async Task<DeviceCommandResult> RunAdbDeviceCommandAsync(string commandArguments, int timeoutMilliseconds)
        {
            EnsureTool(AdbPath, "لم يتم العثور على adb.exe ضمن Tools\\PlatformTools.");
            var devices = await RunProcessAsync(AdbPath, "devices", DefaultTimeoutMilliseconds).ConfigureAwait(false);
            if (!devices.Success) return devices;
            var connected = (devices.StandardOutput ?? String.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length >= 2 && String.Equals(parts[1], "device", StringComparison.OrdinalIgnoreCase)).ToList();
            if (connected.Count != 1)
                return DeviceCommandResult.Failed(connected.Count == 0
                    ? "لم يتم العثور على جهاز ADB مصرح. تأكد من تفعيل USB debugging والموافقة على رسالة الهاتف."
                    : "يوجد أكثر من جهاز ADB متصل. اترك جهازاً واحداً فقط.");
            var serial = connected[0][0];
            return await RunProcessAsync(AdbPath, "-s " + QuoteArgument(serial) + " " + commandArguments, timeoutMilliseconds).ConfigureAwait(false);
        }

        private static Dictionary<string, string> ParseProperties(string output)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in (output ?? String.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var match = Regex.Match(line.Trim(), @"^\[(?<key>[^\]]+)\]:\s*\[(?<value>.*)\]$");
                if (match.Success) values[match.Groups["key"].Value] = match.Groups["value"].Value;
            }
            return values;
        }

        private static string GetProperty(IDictionary<string, string> values, string key)
        {
            string value;
            return values.TryGetValue(key, out value) ? value : String.Empty;
        }

        private static string DetectProcessor(string platform, string hardware)
        {
            var text = ((platform ?? String.Empty) + " " + (hardware ?? String.Empty)).ToLowerInvariant();
            if (text.Contains("qcom") || text.Contains("qualcomm") || text.Contains("msm") || Regex.IsMatch(text, @"\bsm[0-9]+", RegexOptions.IgnoreCase)) return "Qualcomm";
            if (text.Contains("mediatek") || Regex.IsMatch(text, @"\bmt[0-9]+", RegexOptions.IgnoreCase) || text.Contains("mtk")) return "MediaTek";
            if (text.Contains("exynos") || text.Contains("samsungexynos")) return "Exynos";
            if (text.Trim().Length == 0) return "غير معروف";
            return "غير محدد (" + (String.IsNullOrWhiteSpace(platform) ? hardware : platform) + ")";
        }

        private static string SummarizeBattery(string output)
        {
            var lines = (output ?? String.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var selected = lines.Where(line =>
                line.IndexOf("level:", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("status:", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("health:", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("temperature:", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("voltage:", StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(line => line.Trim()).ToList();
            return selected.Count == 0 ? "لم تتوفر تفاصيل البطارية" : String.Join(" • ", selected);
        }

        private static bool HasFastbootProduct(string output)
        {
            return PhoneProgrammingService.HasFastbootProduct(output);
        }

        private static bool ContainsActivityError(string output)
        {
            var text = output ?? String.Empty;
            return text.IndexOf("Error:", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("unable to resolve Intent", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("Activity class does not exist", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string DescribeFailure(string prefix, DeviceCommandResult result)
        {
            if (result.TimedOut) return prefix + ": انتهت المهلة المحددة دون استجابة.";
            return prefix + ": " + (String.IsNullOrWhiteSpace(result.Output) ? result.ErrorMessage : result.Output);
        }

        private static string QuoteArgument(string value)
        {
            value = value ?? String.Empty;
            var builder = new StringBuilder();
            builder.Append('"');
            var backslashes = 0;
            foreach (var character in value)
            {
                if (character == '\\') backslashes++;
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

        private static void EnsureTool(string path, string message)
        {
            if (!File.Exists(path)) throw new FileNotFoundException(message, path);
        }

        private static bool IsCurrentUserAdministrator()
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        private static Task<DeviceCommandResult> RunProcessAsync(string executable, string arguments, int timeoutMilliseconds)
        {
            return Task.Run(() =>
            {
                if (!File.Exists(executable)) return DeviceCommandResult.Failed("الملف التنفيذي غير موجود: " + executable);
                try
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = executable,
                        Arguments = arguments ?? String.Empty,
                        WorkingDirectory = Path.GetDirectoryName(executable),
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };
                    using (var process = new Process { StartInfo = startInfo })
                    {
                        process.Start();
                        var stdoutTask = process.StandardOutput.ReadToEndAsync();
                        var stderrTask = process.StandardError.ReadToEndAsync();
                        if (!process.WaitForExit(Math.Max(1000, timeoutMilliseconds)))
                        {
                            try { process.Kill(); } catch (InvalidOperationException processError) { System.Diagnostics.Trace.TraceInformation("Process state changed during cleanup: " + processError.Message); }
                            try { process.WaitForExit(3000); } catch (InvalidOperationException processError) { System.Diagnostics.Trace.TraceInformation("Process state changed during cleanup: " + processError.Message); }
                            return DeviceCommandResult.TimedOutResult("انتهت المهلة بعد " + timeoutMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms.");
                        }
                        process.WaitForExit();
                        var outputTasks = Task.WhenAll(stdoutTask, stderrTask);
                        if (!outputTasks.Wait(1500))
                        {
                            // A child process may have inherited the redirected pipe handles. Do not
                            // block indefinitely on Result after the original process has exited.
                            try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException processError) { System.Diagnostics.Trace.TraceInformation("Process state changed during cleanup: " + processError.Message); }
                            try { process.WaitForExit(3000); } catch (InvalidOperationException processError) { System.Diagnostics.Trace.TraceInformation("Process state changed during cleanup: " + processError.Message); }
                            try { process.StandardOutput.Close(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                            try { process.StandardError.Close(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                            var partialOut = stdoutTask.Status == TaskStatus.RanToCompletion ? stdoutTask.Result : String.Empty;
                            var partialErr = stderrTask.Status == TaskStatus.RanToCompletion ? stderrTask.Result : String.Empty;
                            var partial = String.Join(Environment.NewLine, new[] { partialOut, partialErr }.Where(value => !String.IsNullOrWhiteSpace(value)));
                            return DeviceCommandResult.Failed("انتهت العملية لكن بقيت قناة إخراج مفتوحة من عملية فرعية؛ أوقفنا الانتظار لحماية استجابة البرنامج. " + partial);
                        }
                        var stdout = stdoutTask.Result;
                        var stderr = stderrTask.Result;
                        var combined = String.Join(Environment.NewLine, new[] { stdout, stderr }.Where(value => !String.IsNullOrWhiteSpace(value)));
                        return new DeviceCommandResult
                        {
                            Success = process.ExitCode == 0,
                            ExitCode = process.ExitCode,
                            StandardOutput = stdout ?? String.Empty,
                            StandardError = stderr ?? String.Empty,
                            Output = combined,
                            ErrorMessage = process.ExitCode == 0 ? String.Empty : "Exit code " + process.ExitCode.ToString(CultureInfo.InvariantCulture)
                        };
                    }
                }
                catch (Exception ex)
                {
                    return DeviceCommandResult.Failed(ex.Message);
                }
            });
        }
    }

    public sealed class AndroidDeviceInfo
    {
        public string Model { get; set; }
        public string Manufacturer { get; set; }
        public string DeviceName { get; set; }
        public string BoardPlatform { get; set; }
        public string Hardware { get; set; }
        public string ProcessorFamily { get; set; }
        public string AndroidVersion { get; set; }
        public string SerialNumber { get; set; }
        public string BatterySummary { get; set; }

        public string ToDisplayText()
        {
            return "الموديل: " + Show(Model) + "   |   الشركة: " + Show(Manufacturer) + Environment.NewLine +
                   "اسم الجهاز: " + Show(DeviceName) + "   |   المعالج: " + Show(ProcessorFamily) + Environment.NewLine +
                   "إصدار Android: " + Show(AndroidVersion) + "   |   الرقم التسلسلي: " + Show(SerialNumber) + Environment.NewLine +
                   "المنصة: " + Show(BoardPlatform) + "   |   Hardware: " + Show(Hardware) + Environment.NewLine +
                   "البطارية: " + Show(BatterySummary);
        }

        private static string Show(string value) { return String.IsNullOrWhiteSpace(value) ? "غير متاح" : value.Trim(); }
    }

    public sealed class DeviceCommandResult
    {
        public bool Success { get; set; }
        public bool TimedOut { get; set; }
        public int ExitCode { get; set; }
        public string StandardOutput { get; set; }
        public string StandardError { get; set; }
        public string Output { get; set; }
        public string ErrorMessage { get; set; }
        public string DeviceSerial { get; set; }

        public static DeviceCommandResult Completed(string message, string output)
        {
            return new DeviceCommandResult { Success = true, ExitCode = 0, ErrorMessage = message, Output = output ?? String.Empty, StandardOutput = output ?? String.Empty, StandardError = String.Empty };
        }
        public static DeviceCommandResult Failed(string message, int exitCode = -1, bool timedOut = false)
        {
            return new DeviceCommandResult { Success = false, ExitCode = exitCode, TimedOut = timedOut, ErrorMessage = message ?? String.Empty, Output = message ?? String.Empty, StandardOutput = String.Empty, StandardError = String.Empty };
        }
        public static DeviceCommandResult TimedOutResult(string message)
        {
            return Failed(message, -1, true);
        }
    }

    public sealed class RecoveryLaunchResult
    {
        public bool Success { get; private set; }
        public string ExecutablePath { get; private set; }
        public string Message { get; private set; }
        private RecoveryLaunchResult(bool success, string executablePath, string message)
        {
            Success = success;
            ExecutablePath = executablePath ?? String.Empty;
            Message = message ?? String.Empty;
        }
        public static RecoveryLaunchResult Started(string path, string message) { return new RecoveryLaunchResult(true, path, message); }
        public static RecoveryLaunchResult Failed(string message) { return new RecoveryLaunchResult(false, String.Empty, message); }
    }
}
