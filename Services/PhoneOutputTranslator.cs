using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Rashidi.Accountant.Windows.Services
{
    /// <summary>
    /// ترجمة مخرجات أوامر ADB / Fastboot / iOS إلى نص عربي واضح يفهمه صاحب المحل:
    /// كل سطر إنجليزي تقني يتحول إلى جملة عربية تشرح «ماذا حدث»، مع الإبقاء على
    /// القيم المهمة (الأرقام، الأسماء التقنية) عند الحاجة.
    /// </summary>
    public static class PhoneOutputTranslator
    {
        private static readonly Dictionary<string, string> PropertyLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "ro.product.model", "الموديل" }, { "ro.product.manufacturer", "الشركة المصنّعة" },
            { "ro.product.device", "اسم الجهاز الداخلي" }, { "ro.board.platform", "منصة اللوحة" },
            { "ro.hardware", "نوع العتاد" }, { "ro.build.version.release", "إصدار أندرويد" },
            { "ro.build.version.sdk", "مستوى واجهة البرمجة (API)" }, { "ro.product.brand", "العلامة التجارية" },
            { "ro.product.name", "اسم المنتج" }, { "ro.build.display.id", "رقم إصدار البرنامج" },
            { "ro.build.fingerprint", "بصمة الإصدار" }, { "ro.bootloader", "إصدار الـ Bootloader" },
            { "ro.serialno", "الرقم التسلسلي" }, { "gsm.operator.alpha", "المشغّل الحالي" },
            { "gsm.sim.operator.alpha", "مشغّل الشريحة" }, { "gsm.operator.numeric", "رمز المشغّل الحالي" },
            { "gsm.sim.operator.numeric", "رمز مشغّل الشريحة" }, { "gsm.network.type", "نوع الشبكة" },
            { "gsm.data.network.type", "نوع شبكة البيانات" }, { "gsm.voice.network.type", "نوع شبكة المكالمات" },
            { "gsm.sim.state", "حالة الشريحة" }, { "net.dns1", "خادم DNS الأول" }, { "net.dns2", "خادم DNS الثاني" },
            { "wifi.interface", "واجهة الواي فاي" }, { "persist.sys.locale", "لغة النظام" },
            { "ro.build.version.security_patch", "تاريخ آخر تحديث أمني" }
        };

        private static readonly Dictionary<string, string> NetworkTypeLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "UNKNOWN", "غير معروفة" }, { "LTE", "شبكة LTE (4G)" }, { "LTE_CA", "شبكة LTE متقدمة (4G+)" },
            { "NR", "شبكة 5G" }, { "HSPA", "شبكة HSPA (3G)" }, { "HSPAP", "شبكة HSPA+ (3G)" },
            { "HSDPA", "شبكة HSDPA (3G)" }, { "HSUPA", "شبكة HSUPA (3G)" }, { "UMTS", "شبكة UMTS (3G)" },
            { "EDGE", "شبكة EDGE (2G)" }, { "GPRS", "شبكة GPRS (2G)" }, { "GSM", "شبكة GSM (2G)" },
            { "CDMA", "شبكة CDMA" }, { "IWLAN", "شبكة Wi-Fi للاتصال" }
        };

        private static readonly Dictionary<string, string> IosLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "DeviceName", "اسم الجهاز" }, { "ProductType", "طراز الجهاز" }, { "ProductVersion", "إصدار iOS" },
            { "BuildVersion", "رقم البناء" }, { "SerialNumber", "الرقم التسلسلي" }, { "IMEI", "رقم IMEI" },
            { "PhoneNumber", "رقم الهاتف" }, { "BatteryCurrentCapacity", "نسبة البطارية" },
            { "DeviceColor", "لون الجهاز" }, { "CPUArchitecture", "معمارية المعالج" },
            { "HardwareModel", "نموذج العتاد" }, { "ModelNumber", "رقم الموديل" },
            { "UniqueDeviceID", "المعرّف الفريد للجهاز" }, { "RegionInfo", "منطقة الجهاز" },
            { "WiFiAddress", "عنوان الواي فاي" }, { "BluetoothAddress", "عنوان البلوتوث" },
            { "ActivationState", "حالة التنشيط" }, { "PasswordProtected", "محمي برمز" }
        };

        private static readonly Dictionary<string, string> InstallErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "INSTALL_FAILED_ALREADY_EXISTS", "التطبيق مثبّت على الهاتف بالفعل." },
            { "INSTALL_FAILED_VERSION_DOWNGRADE", "إصدار الملف أقدم من المثبّت حالياً؛ أزل التطبيق أولاً أو استخدم إصداراً أحدث." },
            { "INSTALL_FAILED_INSUFFICIENT_STORAGE", "مساحة التخزين في الهاتف غير كافية لتثبيت الملف." },
            { "INSTALL_FAILED_UPDATE_INCOMPATIBLE", "توقيع الملف لا يطابق التطبيق المثبّت؛ أزل التطبيق القديم ثم أعد التثبيت." },
            { "INSTALL_PARSE_FAILED_NOT_APK", "الملف المختار ليس ملف APK صالحاً." },
            { "INSTALL_PARSE_FAILED_BAD_MANIFEST", "ملف التطبيق تالف أو ناقص." },
            { "INSTALL_PARSE_FAILED_NO_CERTIFICATES", "ملف التطبيق غير موقّع ولا يمكن تثبيته." },
            { "INSTALL_PARSE_FAILED_INCONSISTENT_CERTIFICATES", "توقيع الملف غير متطابق." },
            { "INSTALL_FAILED_OLDER_SDK", "التطبيق يحتاج إصدار أندرويد أحدث من الموجود على الهاتف." },
            { "INSTALL_FAILED_TEST_ONLY", "الملف نسخة اختبارية لا تُثبّت بالطريقة العادية." },
            { "INSTALL_FAILED_USER_RESTRICTED", "الهاتف يمنع التثبيت عبر USB؛ فعّل «تثبيت عبر USB» أو «السماح بالتثبيت» من إعدادات المطور." },
            { "INSTALL_FAILED_ABORTED", "أُلغي التثبيت من الهاتف (رُفضت نافذة الموافقة على الشاشة)." },
            { "INSTALL_FAILED_MISSING_SHARED_LIBRARY", "التطبيق يحتاج مكتبة نظام غير موجودة على الهاتف." },
            { "INSTALL_FAILED_DUPLICATE_PERMISSION", "تعارض في صلاحيات التطبيق مع تطبيق مثبّت آخر." }
        };

        private static readonly Dictionary<string, string> UninstallErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "DELETE_FAILED_DEVICE_POLICY_MANAGER", "التطبيق يديره مدير الجهاز في الهاتف ولا يمكن إزالته." },
            { "DELETE_FAILED_OWNER_BLOCKED", "التطبيق محمي بواسطة مالك الجهاز." },
            { "DELETE_FAILED_USER_RESTRICTED", "الهاتف يمنع إزالة هذا التطبيق." },
            { "DELETE_FAILED_INTERNAL_ERROR", "حدث خطأ داخلي في الهاتف أثناء الإزالة." },
            { "DELETE_FAILED_ABORTED", "أُلغيت الإزالة من الهاتف (رُفضت نافذة الموافقة على الشاشة)." },
            { "DELETE_FAILED_DEVICE_POLICY_MANAGER_ERROR", "سياسة إدارة الجهاز في الهاتف منعت الإزالة." }
        };

        /// <summary>يرجع نصاً عربياً واضحاً لكل سطر تقني؛ السطور الفارغة أو المكررة تُطوى.</summary>
        public static string TranslateBlock(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return String.Empty;
            if (!ContainsLatin(text)) return text.Trim();
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var result = new List<string>();
            foreach (var line in lines)
            {
                var translated = TranslateLine(line);
                if (translated == null) continue; // سطر تقني بحت لا قيمة له للمستخدم
                if (translated.Length == 0) { if (result.Count > 0 && result[result.Count - 1].Length > 0) result.Add(String.Empty); continue; }
                if (result.Count > 0 && result[result.Count - 1] == translated) continue;
                result.Add(translated);
            }
            while (result.Count > 0 && result[result.Count - 1].Length == 0) result.RemoveAt(result.Count - 1);
            return String.Join(Environment.NewLine, result).Trim();
        }

        /// <summary>يرجع سطراً واحداً مترجماً، أو String.Empty لتخطيه، أو null لحذفه.</summary>
        public static string TranslateLine(string raw)
        {
            if (raw == null) return null;
            var line = raw.Trim();
            if (line.Length == 0) return String.Empty;
            if (!ContainsLatin(line)) return line;
            if (line.StartsWith("===") || line.StartsWith("---")) return line;

            // ثنائيات النمط «[key]: [value]» من getprop
            var prop = Regex.Match(line, @"^\[(?<k>[^\]]+)\]:\s*\[(?<v>[^\]]*)\]$");
            if (prop.Success)
            {
                string label;
                if (!PropertyLabels.TryGetValue(prop.Groups["k"].Value.Trim(), out label))
                    return line; // Unknown getprop keys may carry model-specific diagnostics; never silently drop them.
                var value = prop.Groups["v"].Value.Trim();
                if (label.IndexOf("شبكة", StringComparison.Ordinal) >= 0 || label.IndexOf("المشغّل", StringComparison.Ordinal) >= 0 || label.IndexOf("الشريحة", StringComparison.Ordinal) >= 0)
                    value = NetworkValue(value);
                return "• " + label + ": " + (value.Length == 0 ? "غير متاح" : value);
            }

            var lower = line.ToLowerInvariant();
            if (lower.StartsWith("list of devices attached")) return "قائمة الأجهزة المتصلة:";
            if (lower.StartsWith("adb server") || lower.StartsWith("* daemon"))
                return "جارٍ تشغيل خدمة ADB للاتصال بالهاتف...";
            if (lower.StartsWith("performing streamed install")) return "جارٍ تثبيت التطبيق على الهاتف...";
            if (lower.StartsWith("performing push install")) return "جارٍ دفع ملف التطبيق إلى الهاتف ثم تثبيته...";
            if (lower.StartsWith("adb: ") || line.StartsWith("error:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("fastboot: error:", StringComparison.OrdinalIgnoreCase) || line.StartsWith("adb.exe: ", StringComparison.OrdinalIgnoreCase))
                return "خطأ: " + TranslateError(line);
            if (lower.StartsWith("failure [") || lower.StartsWith("failed [") || lower.StartsWith("failed ("))
                return TranslateFailure(line);
            if (lower == "success" || lower == "okay" || lower == "ok" || lower.StartsWith("finished.") || lower.StartsWith("finished total"))
                return "تم بنجاح.";
            if (lower.StartsWith("okay [")) return "تم.";
            if (lower.StartsWith("failed (remote:") || lower.StartsWith("failed ("))
                return TranslateFailure(line);
            if (lower.StartsWith("sending '") || lower.StartsWith("writing '"))
                return "جارٍ الكتابة إلى الهاتف...";
            if (lower.StartsWith("erasing '") || lower.StartsWith("erasing "))
                return "جارٍ مسح القسم المحدد من الهاتف...";
            if (lower.StartsWith("rebooting") || lower.StartsWith("reboot:"))
                return "جارٍ إعادة تشغيل الهاتف...";

            // مخرجات dumpsys battery
            var batteryLine = TranslateBatteryLine(line);
            if (batteryLine != null) return batteryLine;

            // مخرجات dumpsys meminfo المهمة فقط
            var mem = Regex.Match(line, @"^(Total RAM|Free RAM|Used RAM|Lost RAM):\s*(?<v>.+)$", RegexOptions.IgnoreCase);
            if (mem.Success)
            {
                var label = mem.Groups[1].Value.StartsWith("Total", StringComparison.OrdinalIgnoreCase) ? "إجمالي الذاكرة"
                    : mem.Groups[1].Value.StartsWith("Free", StringComparison.OrdinalIgnoreCase) ? "الذاكرة المتاحة"
                    : mem.Groups[1].Value.StartsWith("Used", StringComparison.OrdinalIgnoreCase) ? "الذاكرة المستخدمة" : "ذاكرة غير مستردة";
                return "• " + label + ": " + mem.Groups["v"].Value.Trim();
            }
            if (Regex.IsMatch(line, @"^\d+\s+processes|^\s*$|^-----", RegexOptions.IgnoreCase)) return null;
            if (lower.StartsWith("applications memory usage") || lower.StartsWith("meminfo")) return null;

            // مخرجات df
            var dfHead = Regex.Match(line, @"^Filesystem\s+1K-blocks", RegexOptions.IgnoreCase);
            if (dfHead.Success) return "بيانات مساحة التخزين:";
            var dfRow = Regex.Match(line, @"^(?<fs>\S+)\s+(?<blocks>\d+)\s+(?<used>\d+)\s+(?<avail>\d+)\s+(?<pct>\d+)%\s+(?<mount>\S+)", RegexOptions.Multiline);
            if (dfRow.Success)
            {
                var blocks = ParseLong(dfRow.Groups["blocks"].Value);
                var used = ParseLong(dfRow.Groups["used"].Value);
                var avail = ParseLong(dfRow.Groups["avail"].Value);
                return "• المساحة الكلية: " + FormatSize(blocks) + " — المستخدمة: " + FormatSize(used) +
                       " (" + dfRow.Groups["pct"].Value + "%) — المتاحة: " + FormatSize(avail);
            }

            // سطر جهاز ADB: "serial\tdevice" أو unauthorized/offline
            var deviceRow = Regex.Match(line, @"^(?<serial>[^\s]+)\s+(?<state>device|unauthorized|offline|recovery|sideload|bootloader|no permissions.*)$", RegexOptions.IgnoreCase);
            if (deviceRow.Success)
            {
                var serial = deviceRow.Groups["serial"].Value;
                var state = deviceRow.Groups["state"].Value.ToLowerInvariant();
                if (state == "device" || state == "recovery" || state == "sideload")
                    return "• الهاتف " + serial + ": متصل وجاهز للعمل.";
                if (state == "unauthorized")
                    return "• الهاتف " + serial + ": متصل لكنه ينتظر موافقتك — اضغط «موافق» على نافذة «السماح بتصحيح USB» في شاشة الهاتف.";
                if (state == "offline") return "• الهاتف " + serial + ": غير مستجيب، افصل الكابل وأعد توصيله.";
                return "• الهاتف " + serial + ": وضع " + state + ".";
            }

            // مخرجات قائمة الحزم
            if (lower.StartsWith("package:")) return "• " + line.Substring(8).Trim();

            // مخرجات iOS "Key: Value"
            var ios = Regex.Match(line, @"^(?<k>[A-Za-z][A-Za-z0-9_]+):\s*(?<v>.+)$");
            if (ios.Success)
            {
                string iosLabel;
                if (IosLabels.TryGetValue(ios.Groups["k"].Value, out iosLabel))
                    return "• " + iosLabel + ": " + ios.Groups["v"].Value.Trim();
                return "• " + line;
            }

            // مخرجات PM / Shell عربية أصلاً أو تقنية غير معروفة: نعرضها كما هي لتجنّب فقدان معلومة.
            return line;
        }

        private static string TranslateError(string line)
        {
            var text = line;
            var colon = text.IndexOf(':');
            if (colon >= 0) text = text.Substring(colon + 1).Trim();
            var lower = text.ToLowerInvariant();
            if (lower.Contains("no devices") || lower.Contains("not found") && lower.Contains("device"))
                return "لا يوجد هاتف متصل بجهاز الكمبيوتر أو أن الهاتف لم يصرّح لهذا الكمبيوتر. فعّل «تصحيح USB» من إعدادات المطور في الهاتف ووافق على نافذة السماح.";
            if (lower.Contains("more than one device"))
                return "يوجد أكثر من هاتف متصل؛ اترك هاتفاً واحداً فقط ثم أعد المحاولة.";
            if (lower.Contains("unauthorized"))
                return "الهاتف متصل لكنه لم يصرّح لهذا الكمبيوتر. اضغط «موافق» على نافذة «السماح بتصحيح USB» التي تظهر على شاشة الهاتف.";
            if (lower.Contains("device offline"))
                return "الهاتف غير مستجيب (offline). افصل الكابل وأعد توصيله ثم أعد المحاولة.";
            if (lower.Contains("closed") || lower.Contains("protocol fault"))
                return "انقطع الاتصال بالهاتف أثناء العملية. أعد توصيل الكابل ثم أعد المحاولة.";
            if (lower.Contains("insufficient permissions") || lower.Contains("permission denial") || lower.Contains("securityexception"))
                return "الهاتف رفض الأمر بسبب الصلاحيات. هذه العملية تحتاج صلاحيات أعلى من المتاحة عبر USB.";
            if (lower.Contains("no such file") || lower.Contains("does not exist"))
                return "الملف أو الأمر غير موجود على الهاتف.";
            if (lower.Contains("invalid") || lower.Contains("unsupported"))
                return "القيمة أو الأمر غير مدعوم على هذا الهاتف.";
            return text.Length == 0 ? line : text;
        }

        private static string TranslateFailure(string line)
        {
            var code = Regex.Match(line, @"\[(?<c>[A-Z0-9_]+)\]");
            var remote = Regex.Match(line, @"remote:\s*'?(?<r>[^']*)'?");
            if (code.Success)
            {
                var raw = code.Groups["c"].Value;
                string explain;
                if (InstallErrors.TryGetValue(raw, out explain)) return "فشل التثبيت: " + explain;
                if (UninstallErrors.TryGetValue(raw, out explain)) return "فشلت الإزالة: " + explain;
                return "فشلت العملية على الهاتف: " + raw;
            }
            if (remote.Success)
                return "فشلت العملية في وضع Fastboot: " + remote.Groups["r"].Value.Trim();
            return "فشلت العملية: " + line;
        }

        private static string TranslateBatteryLine(string line)
        {
            var match = Regex.Match(line, @"^(?<k>AC powered|USB powered|Wireless powered|status|health|present|level|voltage|temperature|technology):\s*(?<v>.+)$", RegexOptions.IgnoreCase);
            if (!match.Success) return null;
            var key = match.Groups["k"].Value.ToLowerInvariant();
            var value = match.Groups["v"].Value.Trim();
            switch (key)
            {
                case "ac powered": return "• موصول بالكهرباء: " + YesNo(value);
                case "usb powered": return "• موصول بمنفذ USB: " + YesNo(value);
                case "wireless powered": return "• شحن لاسلكي: " + YesNo(value);
                case "status": return "• حالة الشحن: " + BatteryStatus(value);
                case "health": return "• حالة البطارية: " + BatteryHealth(value);
                case "present": return "• البطارية موجودة: " + YesNo(value);
                case "level": return "• نسبة الشحن: " + value + "%";
                case "voltage": return "• الجهد: " + value + " ملي فولت";
                case "temperature":
                    double tenths;
                    return Double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out tenths)
                        ? "• الحرارة: " + (tenths / 10d).ToString("0.0", CultureInfo.InvariantCulture) + " درجة مئوية"
                        : "• الحرارة: " + value;
                case "technology": return "• نوع البطارية: " + value;
                default: return null;
            }
        }

        private static string YesNo(string value)
        {
            var v = (value ?? String.Empty).Trim();
            return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) ? "نعم" : "لا";
        }

        private static string BatteryStatus(string value)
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

        private static string BatteryHealth(string value)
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

        private static string NetworkValue(string value)
        {
            var cleaned = (value ?? String.Empty).Trim().Trim('{', '}', '"', ' ');
            if (cleaned.Length == 0 || cleaned.Equals("null", StringComparison.OrdinalIgnoreCase)) return "غير معروف";
            string hit;
            if (NetworkTypeLabels.TryGetValue(cleaned, out hit)) return hit;
            return cleaned;
        }

        private static bool ContainsLatin(string text)
        {
            foreach (var ch in text) if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z')) return true;
            return false;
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
    }
}
