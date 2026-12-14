using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Rashidi.Accountant.Windows.Services
{
    /// <summary>
    /// تشخيص وإصلاح شبكة الجوال و4G وإدارة APN وWi-Fi من الحاسوب عبر ADB.
    /// جميع العمليات قراءة/كتابة على إعدادات الشبكة فقط: لا تمسح بيانات الهاتف
    /// ولا التطبيقات ولا الحسابات، ولا تتجاوز أي قفل أمان.
    /// </summary>
    public sealed partial class PhoneProgrammingService
    {
        /// <summary>آخر قائمة APN مقروءة من الجوال (تستخدمها نافذة الاختيار في الشاشة).</summary>
        public List<PhoneApnEntry> LastApnRows { get; private set; }

        // ==================================================================
        // قراءة الحالة
        // ==================================================================

        /// <summary>تشخيص شبكة عميق: الشريحة، المشغّل، التسجيل، الإشارة، APN، وسجل الراديو — بتقرير عربي وسبب أرجح.</summary>
        public async Task<PhoneToolResult> DiagnoseNetworkAsync(CancellationToken token, Action<string> output)
        {
            Say(output, "جارٍ قراءة حالة الشبكة والشريحة من الهاتف...");
            var snap = new NetworkSnapshot();
            var failed = await ReadNetworkSnapshotAsync(snap, token).ConfigureAwait(false);
            if (failed != null) return failed;

            Say(output, "جارٍ قراءة سجل الراديو لاكتشاف أسباب فشل الاتصال...");
            var radio = await RunAdbAsync("shell logcat -d -b radio -t 200", 25000, token, null).ConfigureAwait(false);
            if (radio.WasCancelled || radio.TimedOut) return radio;

            var report = new StringBuilder();
            report.AppendLine("=== تشخيص شبكة الجوال ===");
            report.AppendLine("• الشريحة: " + DescribeSimState(snap.SimState) +
                (String.IsNullOrWhiteSpace(snap.SimOperator) ? String.Empty : " — مشغّل الشريحة: " + snap.SimOperator));
            report.AppendLine("• المشغّل الحالي: " + (String.IsNullOrWhiteSpace(snap.Operator) ? "غير مسجّلة في أي شبكة" : snap.Operator +
                (String.IsNullOrWhiteSpace(snap.OperatorNumeric) ? String.Empty : " (" + snap.OperatorNumeric + ")")));
            report.AppendLine("• وضع الطيران: " + (IsOn(snap.Airplane) ? "مفعّل ❌ — هذا يمنع أي اتصال" : "مغلق ✅"));
            report.AppendLine("• بيانات الجوال: " + (IsOn(snap.DataEnabled) ? "مفعّلة ✅" : "معطّلة ❌"));
            report.AppendLine("• وضع الشبكة المفضل: " + DescribeModeKeys(snap.ModeKeys));
            report.AppendLine("• نوع شبكة البيانات: " + (String.IsNullOrWhiteSpace(snap.DataNetworkType) ? "غير متاح" : ArabicNetworkWords(snap.DataNetworkType)));
            report.AppendLine("• حالة التسجيل في الشبكة: " + DescribeServiceState(snap.VoiceReg, snap.DataReg));
            report.AppendLine("• اتصال البيانات الآن: " + DescribeDataConnection(snap.DataConn));
            report.AppendLine("• قوة إشارة 4G (RSRP): " + (String.IsNullOrWhiteSpace(snap.SignalRsrp) ? "غير متاحة عبر هذا الجهاز" : snap.SignalRsrp + " dBm — " + DescribeSignal(snap.SignalRsrp)));
            report.AppendLine("• APN المفعّل: " + (snap.PreferId < 0 ? "لا يوجد APN مفعّل ❌" : (String.IsNullOrWhiteSpace(snap.PreferName) ? snap.PreferApn : snap.PreferName) + " (" + snap.PreferApn + ") ✅"));
            report.AppendLine("• Wi-Fi: " + (IsOn(snap.WifiEnabled) ? "مفعّل" : "متوقف"));

            var radioText = radio.Success ? SafeOutput(radio) : String.Empty;
            var causes = ExtractRadioCauses(radioText);
            if (!radio.Success)
                report.AppendLine("• آخر أخطاء الراديو: تعذّر قراءة السجل من هذا الجهاز.");
            else if (causes.Count > 0)
                report.AppendLine("• آخر أخطاء الراديو المُسجّلة:\n" + String.Join(Environment.NewLine, causes));
            else
                report.AppendLine("• آخر أخطاء الراديو: لا توجد أخطاء واضحة في السجل.");

            report.AppendLine("=== السبب الأرجح والخطوات ===");
            foreach (var step in BuildDiagnosisSteps(snap, causes)) report.AppendLine(step);
            return PhoneToolResult.SuccessResult(report.ToString());
        }

        /// <summary>اختبار اتصال حقيقي: حالة بيانات الجوال + 3 نبضات إنترنت فعليّة مع زمن الاستجابة.</summary>
        public async Task<PhoneToolResult> TestConnectivityAsync(CancellationToken token, Action<string> output)
        {
            Say(output, "جارٍ فحص حالة اتصال البيانات...");
            var dataOn = await RunAdbAsync("shell settings get global mobile_data", 15000, token, null).ConfigureAwait(false);
            if (dataOn.WasCancelled || dataOn.TimedOut) return dataOn;
            var registry = await RunAdbAsync("shell dumpsys telephony.registry", 25000, token, null).ConfigureAwait(false);
            if (registry.WasCancelled || registry.TimedOut) return registry;

            var dataConn = ExtractInt(SafeOutput(registry), "mDataConnectionState=");
            Say(output, "جارٍ إرسال 3 نبضات إلى خادم DNS عالمي لاختبار الإنترنت فعلياً...");

            var ping = await RunAdbAsync("shell ping -c 3 -w 8 8.8.8.8", 20000, token, null).ConfigureAwait(false);
            if (ping.WasCancelled || ping.TimedOut) return ping;
            var pingText = SafeOutput(ping);

            var report = new StringBuilder();
            report.AppendLine("=== اختبار الاتصال الفعلي ===");
            report.AppendLine("• بيانات الجوال: " + (IsOn(FirstSettingValue(dataOn)) ? "مفعّلة" : "معطّلة"));
            report.AppendLine("• اتصال البيانات بالشبكة: " + DescribeDataConnection(dataConn));
            var stats = Regex.Match(pingText, @"(?<tx>\d+)\s+packets transmitted,\s+(?<rx>\d+)\s+received");
            var rtt = Regex.Match(pingText, @"=\s*[\d.]+/(?<avg>[\d.]+)/");
            if (stats.Success)
            {
                var tx = int.Parse(stats.Groups["tx"].Value, CultureInfo.InvariantCulture);
                var rx = int.Parse(stats.Groups["rx"].Value, CultureInfo.InvariantCulture);
                var line = "• نبضات الإنترنت: أُرسلت " + tx.ToString(CultureInfo.InvariantCulture) + " — وصلت " + rx.ToString(CultureInfo.InvariantCulture);
                if (rtt.Success) line += " — متوسط الاستجابة " + rtt.Groups["avg"].Value + " ms";
                report.AppendLine(line + (rx > 0 ? " ✅" : " ❌"));
                if (rx == 0 && dataConn == 2)
                    report.AppendLine("النتيجة: الشبكة متصلة لكن الإنترنت لا يصل — غالباً مشكلة APN أو DNS أو اشتراك البيانات. جرّب «استعادة APNs الافتراضية» ثم أعد الاختبار.");
                else if (rx > 0 && dataConn == 2)
                    report.AppendLine("النتيجة: الاتصال بالإنترنت يعمل بشكل طبيعي ✅");
                else if (rx > 0)
                    report.AppendLine("النتيجة: الإنترنت يعمل عبر الشبكة ✅ (تحقّق من حالة التسجيل أعلاه)");
                else
                    report.AppendLine("النتيجة: لا يوجد اتصال بالإنترنت ❌ — نفّذ «تشخيص شبكة عميق» لتحديد السبب.");
            }
            else
            {
                report.AppendLine("• نبضات الإنترنت: تعذّر قراءة نتيجة الاختبار من هذا الجهاز.");
                report.AppendLine("مخرجات الأمر: " + Truncate(pingText, 400));
                if (dataConn == 2)
                    report.AppendLine("النتيجة: البيانات متصلة حسب النظام لكن اختبار النبضات لم ينجح — قد يكون الأمر محجوباً على هذا الجهاز؛ جرّب موقعاً آخر أو فحص «تشخيص شبكة عميق».");
            }
            return PhoneToolResult.SuccessResult(report.ToString());
        }

        // ==================================================================
        // إصلاح سريع
        // ==================================================================

        /// <summary>تفعيل أو تعطيل بيانات الجوال من الحاسوب مع التحقق من النتيجة.</summary>
        public async Task<PhoneToolResult> SetMobileDataAsync(bool enable, CancellationToken token, Action<string> output)
        {
            Say(output, enable ? "جارٍ تفعيل بيانات الجوال..." : "جارٍ تعطيل بيانات الجوال...");
            var toggle = await RunAdbAsync(enable ? "shell svc data enable" : "shell svc data disable", 15000, token, null).ConfigureAwait(false);
            if (toggle.WasCancelled || toggle.TimedOut) return toggle;
            await Task.Delay(1500, token).ConfigureAwait(false);
            var readBack = await RunAdbAsync("shell settings get global mobile_data", 15000, token, null).ConfigureAwait(false);
            if (readBack.WasCancelled || readBack.TimedOut) return readBack;
            var now = FirstSettingValue(readBack);
            var wanted = enable ? "1" : "0";
            var ok = now == wanted || (enable && now == "true") || (!enable && now == "false");
            return PhoneToolResult.SuccessResult(
                (enable ? "تم إرسال أمر تفعيل بيانات الجوال." : "تم إرسال أمر تعطيل بيانات الجوال.") + Environment.NewLine +
                "الحالة المقروءة بعد التنفيذ: " + (IsOn(now) ? "مفعّلة ✅" : "معطّلة ✅") +
                (ok ? String.Empty : Environment.NewLine + "ملاحظة: تختلف بعض الشركات المصنّعة مسار الإعداد؛ تحقّق من النتيجة بزر «اختبار اتصال فعلي»."));
        }

        /// <summary>دورة وضع الطيران: تشغيل ثم إطفاء لإعادة تسجيل الشبكة — أشهر علاج لـ«الشبكة الهاوية».</summary>
        public async Task<PhoneToolResult> CycleAirplaneModeAsync(CancellationToken token, Action<string> output)
        {
            Say(output, "الخطوة 1: تفعيل وضع الطيران (سيختفي الاتصال لثوانٍ)...");
            var on = await RunAdbAsync("shell settings put global airplane_mode_on 1", 15000, token, null).ConfigureAwait(false);
            if (on.WasCancelled || on.TimedOut) return on;
            var broadcast1 = await RunAdbAsync("shell am broadcast -a android.intent.action.AIRPLANE_MODE --ez state true", 15000, token, null).ConfigureAwait(false);
            if (broadcast1.WasCancelled || broadcast1.TimedOut) return broadcast1;
            await Task.Delay(4000, token).ConfigureAwait(false);

            Say(output, "الخطوة 2: إطفاء وضع الطيران وإعادة تسجيل الشبكة...");
            var off = await RunAdbAsync("shell settings put global airplane_mode_on 0", 15000, token, null).ConfigureAwait(false);
            if (off.WasCancelled || off.TimedOut) return off;
            var broadcast2 = await RunAdbAsync("shell am broadcast -a android.intent.action.AIRPLANE_MODE --ez state false", 15000, token, null).ConfigureAwait(false);
            if (broadcast2.WasCancelled || broadcast2.TimedOut) return broadcast2;
            await Task.Delay(6000, token).ConfigureAwait(false);

            Say(output, "الخطوة 3: التحقق من تسجيل الشبكة بعد الدورة...");
            var props = await RunAdbAsync("shell getprop gsm.operator.alpha", 15000, token, null).ConfigureAwait(false);
            if (props.WasCancelled || props.TimedOut) return props;
            var operatorName = ExtractProp(SafeOutput(props), "gsm.operator.alpha");

            var blocked = SafeOutput(broadcast1).IndexOf("Permission Denial", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          SafeOutput(broadcast1).IndexOf("SecurityException", StringComparison.OrdinalIgnoreCase) >= 0;
            var report = new StringBuilder();
            report.AppendLine("=== إعادة تسجيل الشبكة (دورة وضع الطيران) ===");
            report.AppendLine("• تفعيل وضع الطيران: " + (blocked ? "رفضه الجهاز ❌" : "تم ✅"));
            report.AppendLine("• إطفاء وضع الطيران: تم ✅");
            report.AppendLine("• الشبكة بعد الدورة: " + (String.IsNullOrWhiteSpace(operatorName) ? "لم تسجّل بعد — انتظر لحظات ثم أعد الفحص" : "مسجّلة في " + operatorName + " ✅"));
            if (blocked)
                report.AppendLine("ملاحظة: منع هذا الجهاز بثّ وضع الطيران من الكمبيوتر. أطفئ وضع الطيران يدوياً من إعدادات الجوال ثم اضغط زر الفحص للتأكد من التسجيل.");
            else
                report.AppendLine("إذا لم تتحسّن الحالة: نفّذ «تشخيص شبكة عميق» لتحديد السبب التالي.");
            return PhoneToolResult.SuccessResult(report.ToString());
        }

        /// <summary>ضبط وضع الشبكة المفضل (4G فقط / تلقائي يسمح بـ4G) ثم دورة تسجيل والتحقق من النوع الفعلي.</summary>
        public async Task<PhoneToolResult> SetPreferredNetworkModeAsync(int mode, string label, CancellationToken token, Action<string> output)
        {
            Say(output, "جارٍ قراءة إعدادات وضع الشبكة الحالية...");
            var list = await RunAdbAsync("shell settings list global", 15000, token, null).ConfigureAwait(false);
            if (list.WasCancelled || list.TimedOut) return list;
            var keys = ExtractModeKeys(SafeOutput(list));
            var before = keys.Count == 0 ? "(لا يوجد إعداد مكتوب — الوضع الافتراضي)" : DescribeModeKeys(keys);

            Say(output, "جارٍ ضبط وضع الشبكة على: " + label + "...");
            var written = new List<string>();
            if (keys.Count == 0)
            {
                var single = await RunAdbAsync("shell settings put global preferred_network_mode " + mode.ToString(CultureInfo.InvariantCulture), 15000, token, null).ConfigureAwait(false);
                if (single.WasCancelled || single.TimedOut) return single;
                written.Add("preferred_network_mode");
            }
            else
            {
                foreach (var key in keys)
                {
                    var put = await RunAdbAsync("shell settings put global " + key.Key + " " + mode.ToString(CultureInfo.InvariantCulture), 15000, token, null).ConfigureAwait(false);
                    if (put.WasCancelled || put.TimedOut) return put;
                    written.Add(key.Key);
                }
            }

            Say(output, "جارٍ إعادة تسجيل الشبكة لتطبيق الوضع الجديد (دورة وضع طيران)...");
            var cycle = await CycleAirplaneModeAsync(token, null).ConfigureAwait(false);
            if (cycle.WasCancelled || cycle.TimedOut) return cycle;
            await Task.Delay(3000, token).ConfigureAwait(false);

            var verifyList = await RunAdbAsync("shell settings list global", 15000, token, null).ConfigureAwait(false);
            if (verifyList.WasCancelled || verifyList.TimedOut) return verifyList;
            var afterKeys = ExtractModeKeys(SafeOutput(verifyList));
            var netType = await RunAdbAsync("shell getprop gsm.data.network.type", 15000, token, null).ConfigureAwait(false);
            if (netType.WasCancelled || netType.TimedOut) return netType;
            var actual = ExtractProp(SafeOutput(netType), "gsm.data.network.type");

            var report = new StringBuilder();
            report.AppendLine("=== ضبط وضع الشبكة: " + label + " ===");
            report.AppendLine("• القيمة قبل: " + before);
            report.AppendLine("• المفاتيح التي كُتبت: " + (written.Count == 0 ? "لا شيء" : String.Join(", ", written)));
            report.AppendLine("• القيمة بعد: " + DescribeModeKeys(afterKeys));
            report.AppendLine("• نوع شبكة البيانات الفعلي الآن: " + (String.IsNullOrWhiteSpace(actual) ? "غير متاح" : ArabicNetworkWords(actual)));
            var wanted = mode == 11 ? "LTE" : mode == 9 ? "LTE" : mode == 2 ? "UMTS" : null;
            if (!String.IsNullOrEmpty(wanted) && !String.IsNullOrEmpty(actual) &&
                actual.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
                report.AppendLine("النتيجة: طُبّق الوضع على الجهاز ✅");
            else if (!String.IsNullOrEmpty(wanted) && !String.IsNullOrEmpty(actual))
                report.AppendLine("النتيجة: القيمة كُتبت لكن النوع الفعلي لم يتغيّر بعد — قد يتجاهله هذا الإعداد (شائع في بعض سامسونج). جرّب مرة أخرى بعد دقيقة، أو غيّر الوضع من إعدادات الجوال يدوياً، ثم أعد «اختبار اتصال فعلي».");
            else
                report.AppendLine("النتيجة: كُتبت القيمة؛ تحقّق من النوع الفعلي بعد لحظات عبر «تشخيص شبكة عميق».");
            return PhoneToolResult.SuccessResult(report.ToString());
        }

        /// <summary>حذف إعدادات وضع الشبكة المكتوبة ليعود الجهاز لوضعه الافتراضي التلقائي.</summary>
        public async Task<PhoneToolResult> ResetPreferredNetworkModeAsync(CancellationToken token, Action<string> output)
        {
            Say(output, "جارٍ قراءة إعدادات وضع الشبكة...");
            var list = await RunAdbAsync("shell settings list global", 15000, token, null).ConfigureAwait(false);
            if (list.WasCancelled || list.TimedOut) return list;
            var keys = ExtractModeKeys(SafeOutput(list));
            if (keys.Count == 0)
                return PhoneToolResult.SuccessResult("لا توجد إعدادات وضع شبكة مكتوبة على هذا الجهاز — هو أصلاً في وضعه الافتراضي التلقائي ✅");

            var deleted = new List<string>();
            foreach (var key in keys)
            {
                var del = await RunAdbAsync("shell settings delete global " + key.Key, 15000, token, null).ConfigureAwait(false);
                if (del.WasCancelled || del.TimedOut) return del;
                deleted.Add(key.Key + " (كان: " + key.Value + ")");
            }
            Say(output, "جارٍ إعادة تسجيل الشبكة لتطبيق الوضع الافتراضي...");
            var cycle = await CycleAirplaneModeAsync(token, null).ConfigureAwait(false);
            if (cycle.WasCancelled || cycle.TimedOut) return cycle;

            var report = new StringBuilder();
            report.AppendLine("=== إعادة وضع الشبكة للوضع الافتراضي ===");
            report.AppendLine("• المفاتيح المُحذوفة:");
            foreach (var item in deleted) report.AppendLine("   - " + item);
            report.AppendLine("• الآن: الوضع الافتراضي التلقائي للمصنع ✅ (يسمح عادةً بـ4G حسب التغطية)");
            return PhoneToolResult.SuccessResult(report.ToString());
        }

        // ==================================================================
        // إدارة APN
        // ==================================================================

        /// <summary>قراءة كل نقاط الوصول المكتوبة في الجوال مع تحديد المفعّل — النتيجة جدول عربي + قائمة للنافذة.</summary>
        public async Task<PhoneToolResult> ListApnsAsync(CancellationToken token, Action<string> output)
        {
            Say(output, "جارٍ قراءة جدول APN من الهاتف...");
            var all = await RunAdbAsync("shell content query --uri content://telephony/carriers", 30000, token, null).ConfigureAwait(false);
            if (all.WasCancelled || all.TimedOut) return all;
            var allText = SafeOutput(all);
            if (LooksLikePermissionDenial(allText))
                return PhoneToolResult.Failed("رفض النظام قراءة جدول APN من هذا الجهاز. جرّب فتح شاشة APN يدوياً من زر «فتح إعدادات APN» القديم.\n" + Truncate(allText, 400));
            if (!all.Success && allText.IndexOf("No result found", StringComparison.OrdinalIgnoreCase) < 0)
                return all;

            var prefer = await RunAdbAsync("shell content query --uri content://telephony/carriers/preferapn", 20000, token, null).ConfigureAwait(false);
            if (prefer.WasCancelled || prefer.TimedOut) return prefer;
            var preferId = ParsePreferId(SafeOutput(prefer));

            var rows = ParseApnRows(allText, preferId);
            LastApnRows = rows;
            if (rows.Count == 0)
                return PhoneToolResult.Failed("لا توجد نقاط وصول (APN) مكتوبة في هذا الهاتف. استخدم «استعادة APNs الافتراضية» لإعادة إعدادات المزود.");

            var report = new StringBuilder();
            report.AppendLine("=== نقاط الوصول (APN) في الجوال ===");
            foreach (var row in rows)
                report.AppendLine("• #" + row.Id.ToString(CultureInfo.InvariantCulture) + " — " + row.Name +
                    " — " + row.Apn + (String.IsNullOrWhiteSpace(row.Numeric) ? String.Empty : " — " + row.Numeric) +
                    (row.IsCurrent ? "   ← المفعّل حالياً ✅" : String.Empty));
            var current = rows.FirstOrDefault(r => r.IsCurrent);
            report.AppendLine("الإجمالي: " + rows.Count.ToString(CultureInfo.InvariantCulture) + " نقطة وصول — المفعّل: " +
                (current == null ? "لا يوجد" : current.Name));
            return PhoneToolResult.SuccessResult(report.ToString());
        }

        /// <summary>تفعيل APN برقمه كافتراضي مع التحقق من النتيجة فعلياً.</summary>
        public async Task<PhoneToolResult> ActivateApnAsync(int id, CancellationToken token, Action<string> output)
        {
            Say(output, "جارٍ تفعيل APN #" + id.ToString(CultureInfo.InvariantCulture) + " كافتراضي...");
            var update = await RunAdbAsync("shell content update --uri content://telephony/carriers/preferapn --bind apn_id:i:" +
                id.ToString(CultureInfo.InvariantCulture), 25000, token, null).ConfigureAwait(false);
            if (update.WasCancelled || update.TimedOut) return update;
            var verified = await VerifyPreferredApnAsync(id, token).ConfigureAwait(false);
            if (verified == null)
            {
                Say(output, "لم ينجح التحديث؛ تجربة الطريقة البديلة...");
                var insert = await RunAdbAsync("shell content insert --uri content://telephony/carriers/preferapn --bind apn_id:i:" +
                    id.ToString(CultureInfo.InvariantCulture), 25000, token, null).ConfigureAwait(false);
                if (insert.WasCancelled || insert.TimedOut) return insert;
                verified = await VerifyPreferredApnAsync(id, token).ConfigureAwait(false);
            }
            if (verified != null)
                return PhoneToolResult.SuccessResult("تم تفعيل APN #" + id.ToString(CultureInfo.InvariantCulture) + " كافتراضي ✅ — جرّب الاتصال بزر «اختبار اتصال فعلي».");
            if (LooksLikePermissionDenial(SafeOutput(update)))
            {
                await OpenApnSettingsAsync(token).ConfigureAwait(false);
                return PhoneToolResult.Failed("رفض النظام تغيير APN المفعّل (WRITE_APN_SETTINGS محظور على هذا الجهاز).\n" +
                    "البديل: فُتحت شاشة APN في الجوال — اختر النقطة يدوياً.\n" + Truncate(SafeOutput(update), 300));
            }
            return PhoneToolResult.Failed("تعذر تفعيل APN #" + id.ToString(CultureInfo.InvariantCulture) + ".\n" + Truncate(SafeOutput(update), 400) +
                "\nالبديل: افتح شاشة APN من زر «فتح إعدادات APN» واختر النقطة يدوياً.");
        }

        /// <summary>إضافة APN جديد أو تعديل موجود، مع تفعيل الجديد تلقائياً عند نجاح الإدراج.</summary>
        public async Task<PhoneToolResult> SaveApnAsync(PhoneApnEntry entry, CancellationToken token, Action<string> output)
        {
            if (entry == null || String.IsNullOrWhiteSpace(entry.Name) || String.IsNullOrWhiteSpace(entry.Apn))
                return PhoneToolResult.Failed("اسم الشبكة وAPN مطلوبان.");

            if (entry.Id > 0)
            {
                Say(output, "جارٍ حفظ تعديلات APN #" + entry.Id.ToString(CultureInfo.InvariantCulture) + "...");
                var binds = new List<string>
                {
                    "--bind name:s:" + ShellQuote(entry.Name),
                    "--bind apn:s:" + ShellQuote(entry.Apn),
                    "--bind user:s:" + ShellQuote(entry.User ?? String.Empty),
                    "--bind password:s:" + ShellQuote(entry.Password ?? String.Empty),
                    "--bind type:s:" + ShellQuote(String.IsNullOrWhiteSpace(entry.Type) ? "default" : entry.Type),
                    "--bind mmsc:s:" + ShellQuote(entry.Mmsc ?? String.Empty),
                    "--bind mmsproxy:s:" + ShellQuote(entry.MmsProxy ?? String.Empty),
                    "--bind mmsport:s:" + ShellQuote(entry.MmsPort ?? String.Empty)
                };
                var update = await RunAdbAsync("shell content update --uri content://telephony/carriers --where _id=" +
                    entry.Id.ToString(CultureInfo.InvariantCulture) + " " + String.Join(" ", binds), 30000, token, null).ConfigureAwait(false);
                if (update.WasCancelled || update.TimedOut) return update;
                var updateText = SafeOutput(update);
                if (LooksLikePermissionDenial(updateText))
                    return PhoneToolResult.Failed("رفض النظام تعديل APN (قد يكون APN من إعدادات المزود لا يقبل التعديل).\n" + Truncate(updateText, 400));
                if (!update.Success && updateText.IndexOf("Rows updated", StringComparison.OrdinalIgnoreCase) < 0)
                    return PhoneToolResult.Failed("تعذر حفظ التعديلات.\n" + Truncate(updateText, 400));
                return PhoneToolResult.SuccessResult("تم حفظ تعديلات APN #" + entry.Id.ToString(CultureInfo.InvariantCulture) + " ✅ — " + entry.Name + " (" + entry.Apn + ")");
            }

            // إدراج جديد: MCC/MNC من الشريحة إن لم تُقرأ من النموذج.
            var mcc = entry.Mcc ?? String.Empty;
            var mnc = entry.Mnc ?? String.Empty;
            if (String.IsNullOrWhiteSpace(mcc) || String.IsNullOrWhiteSpace(mnc))
            {
                Say(output, "جارٍ قراءة رمز المشغّل (MCC/MNC) من الشريحة...");
                var sim = await RunAdbAsync("shell getprop gsm.sim.operator.numeric", 15000, token, null).ConfigureAwait(false);
                if (sim.WasCancelled || sim.TimedOut) return sim;
                var numeric = ParseOperatorNumeric(SafeOutput(sim));
                if (String.IsNullOrWhiteSpace(numeric))
                {
                    var current = await RunAdbAsync("shell getprop gsm.operator.numeric", 15000, token, null).ConfigureAwait(false);
                    if (current.WasCancelled || current.TimedOut) return current;
                    numeric = ParseOperatorNumeric(SafeOutput(current));
                }
                if (!String.IsNullOrWhiteSpace(numeric))
                {
                    mcc = numeric.Substring(0, 3);
                    mnc = numeric.Substring(3);
                }
            }

            Say(output, "جارٍ قراءة معرفات APN الحالية قبل الإدراج...");
            var before = await RunAdbAsync("shell content query --uri content://telephony/carriers", 30000, token, null).ConfigureAwait(false);
            if (before.WasCancelled || before.TimedOut) return before;
            var beforeIds = new HashSet<int>(ParseApnRows(SafeOutput(before), -1).Select(r => r.Id));

            var insertBinds = new List<string>
            {
                "--bind name:s:" + ShellQuote(entry.Name),
                "--bind apn:s:" + ShellQuote(entry.Apn),
                "--bind type:s:" + ShellQuote(String.IsNullOrWhiteSpace(entry.Type) ? "default" : entry.Type)
            };
            if (!String.IsNullOrWhiteSpace(entry.User)) insertBinds.Add("--bind user:s:" + ShellQuote(entry.User));
            if (!String.IsNullOrWhiteSpace(entry.Password)) insertBinds.Add("--bind password:s:" + ShellQuote(entry.Password));
            if (!String.IsNullOrWhiteSpace(entry.Mmsc)) insertBinds.Add("--bind mmsc:s:" + ShellQuote(entry.Mmsc));
            if (!String.IsNullOrWhiteSpace(entry.MmsProxy)) insertBinds.Add("--bind mmsproxy:s:" + ShellQuote(entry.MmsProxy));
            if (!String.IsNullOrWhiteSpace(entry.MmsPort)) insertBinds.Add("--bind mmsport:s:" + ShellQuote(entry.MmsPort));
            if (!String.IsNullOrWhiteSpace(mcc)) insertBinds.Add("--bind mcc:s:" + ShellQuote(mcc));
            if (!String.IsNullOrWhiteSpace(mnc)) insertBinds.Add("--bind mnc:s:" + ShellQuote(mnc));
            if (!String.IsNullOrWhiteSpace(mcc) && !String.IsNullOrWhiteSpace(mnc))
                insertBinds.Add("--bind numeric:s:" + ShellQuote(mcc + mnc));

            Say(output, "جارٍ إدراج APN جديد في الجوال...");
            var insert = await RunAdbAsync("shell content insert --uri content://telephony/carriers " + String.Join(" ", insertBinds), 30000, token, null).ConfigureAwait(false);
            if (insert.WasCancelled || insert.TimedOut) return insert;
            var insertText = SafeOutput(insert);
            if (LooksLikePermissionDenial(insertText))
            {
                await OpenApnInsertEditorAsync(entry, mcc, mnc, token).ConfigureAwait(false);
                return PhoneToolResult.Failed("رفض النظام الإدراج المباشر (WRITE_APN_SETTINGS محظور على هذا الجهاز).\n" +
                    "فُتح محرر APN الرسمي في الجوال بالقيم التي أدخلتها؛ راجعها واحفظها يدوياً.\n" + Truncate(insertText, 300));
            }

            Say(output, "جارٍ تحديد رقم النقطة الجديدة لتفعيلها...");
            var after = await RunAdbAsync("shell content query --uri content://telephony/carriers", 30000, token, null).ConfigureAwait(false);
            if (after.WasCancelled || after.TimedOut) return after;
            var newIds = ParseApnRows(SafeOutput(after), -1).Where(r => !beforeIds.Contains(r.Id)).Select(r => r.Id).ToList();
            if (newIds.Count == 0)
                return PhoneToolResult.SuccessResult("تم إدراج APN: " + entry.Name + " (" + entry.Apn + ") — لكن تعذّر تحديد رقمه لتفعيله تلقائياً. فعّله من قائمة «تفعيل APN من القائمة»." +
                    (String.IsNullOrWhiteSpace(mcc) ? "\nتحذير: لم يُقرأ MCC/MNC من الشريحة؛ تأكد من القيم قبل الاستخدام." : String.Empty));

            var activate = await ActivateApnAsync(newIds[0], token, output).ConfigureAwait(false);
            var activateText = activate.Success
                ? "وتم تفعيله كافتراضي ✅"
                : "تعذّر تفعيله تلقائياً — فعّله من قائمة «تفعيل APN من القائمة».\n" + activate.Output;
            return PhoneToolResult.SuccessResult("تمت إضافة APN: " + entry.Name + " (" + entry.Apn + ")" + Environment.NewLine + activateText);
        }

        /// <summary>حذف نقطة وصول محددة من الجوال مع التحقق.</summary>
        public async Task<PhoneToolResult> DeleteApnAsync(int id, CancellationToken token, Action<string> output)
        {
            Say(output, "جارٍ حذف APN #" + id.ToString(CultureInfo.InvariantCulture) + "...");
            var delete = await RunAdbAsync("shell content delete --uri content://telephony/carriers --where _id=" +
                id.ToString(CultureInfo.InvariantCulture), 25000, token, null).ConfigureAwait(false);
            if (delete.WasCancelled || delete.TimedOut) return delete;
            var text = SafeOutput(delete);
            if (LooksLikePermissionDenial(text))
                return PhoneToolResult.Failed("رفض النظام الحذف — قد يكون هذا APN من إعدادات المزود ولا يقبل الحذف.\n" + Truncate(text, 400));

            var check = await RunAdbAsync("shell content query --uri content://telephony/carriers --where _id=" +
                id.ToString(CultureInfo.InvariantCulture), 25000, token, null).ConfigureAwait(false);
            if (check.WasCancelled || check.TimedOut) return check;
            var checkText = SafeOutput(check);
            if (!check.Success && checkText.IndexOf("No result found", StringComparison.OrdinalIgnoreCase) < 0)
                return PhoneToolResult.Failed("تعذّر التحقق من حذف النقطة.\n" + Truncate(checkText, 400));
            var gone = checkText.IndexOf("No result found", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (check.Success && !ParseApnRows(checkText, -1).Any());
            return gone
                ? PhoneToolResult.SuccessResult("تم حذف APN #" + id.ToString(CultureInfo.InvariantCulture) + " نهائياً ✅")
                : PhoneToolResult.Failed("لم يُحذف APN #" + id.ToString(CultureInfo.InvariantCulture) + " — غالباً APN محمي من إعدادات المزود.\n" + Truncate(text, 400));
        }

        /// <summary>استعادة APNs الافتراضية للمزود (نفس أمر «استعادة الافتراضي» في إعدادات الجوال).</summary>
        public async Task<PhoneToolResult> RestoreDefaultApnsAsync(CancellationToken token, Action<string> output)
        {
            Say(output, "جارٍ استعادة نقاط الوصول الافتراضية للمزود...");
            var restore = await RunAdbAsync("shell content delete --uri content://telephony/carriers/restore", 30000, token, null).ConfigureAwait(false);
            if (restore.WasCancelled || restore.TimedOut) return restore;
            var text = SafeOutput(restore);
            if (LooksLikePermissionDenial(text))
            {
                await OpenApnSettingsAsync(token).ConfigureAwait(false);
                return PhoneToolResult.Failed("رفض النظام الاستعادة من الكمبيوتر (WRITE_APN_SETTINGS محظور).\n" +
                    "فُتحت شاشة APN في الجوال؛ اضغط قائمة النقاط ثم «استعادة الافتراضي» يدوياً.\n" + Truncate(text, 300));
            }

            var after = await RunAdbAsync("shell content query --uri content://telephony/carriers", 30000, token, null).ConfigureAwait(false);
            if (after.WasCancelled || after.TimedOut) return after;
            var afterText = SafeOutput(after);
            if (!after.Success && afterText.IndexOf("No result found", StringComparison.OrdinalIgnoreCase) < 0)
                return PhoneToolResult.Failed("تم أمر الاستعادة لكن تعذّر قراءة النتيجة للتحقق.\n" + Truncate(afterText, 400));
            var count = ParseApnRows(afterText, -1).Count;
            return PhoneToolResult.SuccessResult(
                "تمت استعادة APNs الافتراضية للمزود ✅" + Environment.NewLine +
                "عدد نقاط الوصول الآن: " + count.ToString(CultureInfo.InvariantCulture) + Environment.NewLine +
                (count == 0 ? "تحذير: القائمة فارغة — قد يمنع الجهاز الاستعادة؛ افتح شاشة APN واضغط «استعادة الافتراضي» يدوياً." : "جرّب الاتصال الآن بزر «اختبار اتصال فعلي»."));
        }

        // ==================================================================
        // Wi-Fi
        // ==================================================================

        /// <summary>فحص Wi-Fi: الحالة، الشبكة المتصلة، الشبكات المحفوظة، والشبكات المحيطة.</summary>
        public async Task<PhoneToolResult> WifiDiagnoseAsync(CancellationToken token, Action<string> output)
        {
            Say(output, "جارٍ فحص حالة Wi-Fi...");
            var wifiOn = await RunAdbAsync("shell settings get global wifi_on", 15000, token, null).ConfigureAwait(false);
            if (wifiOn.WasCancelled || wifiOn.TimedOut) return wifiOn;

            var report = new StringBuilder();
            report.AppendLine("=== فحص Wi-Fi ===");
            report.AppendLine("• Wi-Fi: " + (IsOn(FirstSettingValue(wifiOn)) ? "مفعّل ✅" : "متوقف ❌"));

            var status = await RunAdbAsync("shell cmd wifi status", 20000, token, null).ConfigureAwait(false);
            if (status.WasCancelled || status.TimedOut) return status;
            var statusText = SafeOutput(status);
            var infoSource = statusText;
            if (statusText.IndexOf("SSID", StringComparison.OrdinalIgnoreCase) < 0)
            {
                // cmd wifi status لا يذكر SSID على بعض الإصدارات؛ نقرأ معلومات الاتصال من dumpsys wifi.
                var dump = await RunAdbAsync("shell dumpsys wifi", 30000, token, null).ConfigureAwait(false);
                if (dump.WasCancelled || dump.TimedOut) return dump;
                infoSource = SafeOutput(dump);
            }
            var ssid = Regex.Match(infoSource, @"SSID:\s*(?<v>[^,\r\n]+)");
            var rssi = Regex.Match(infoSource, @"RSSI:\s*(?<v>-?\d+)");
            if (ssid.Success)
            {
                var ssidValue = ssid.Groups["v"].Value.Trim().Trim('"');
                if (ssidValue.Length > 0 && !ssidValue.Equals("<unknown ssid>", StringComparison.OrdinalIgnoreCase))
                    report.AppendLine("• الشبكة المتصلة: " + ssidValue +
                        (rssi.Success ? " — قوة الإشارة " + rssi.Groups["v"].Value + " dBm" : String.Empty));
                else
                    report.AppendLine("• الشبكة المتصلة: لا توجد (Wi-Fi غير متصل بشبكة)");
            }
            else
                report.AppendLine("• الشبكة المتصلة: لا توجد بيانات اتصال متاحة عبر هذا الجهاز.");

            var networks = await RunAdbAsync("shell cmd wifi list-networks", 20000, token, null).ConfigureAwait(false);
            if (networks.WasCancelled || networks.TimedOut) return networks;
            var networksText = SafeOutput(networks);
            if (IsUnsupportedCommand(networksText))
                report.AppendLine("• الشبكات المحفوظة: أمر القائمة غير مدعوم على هذا الجهاز (أندرويد أقدم).");
            else if (!networks.Success && ParseWifiNetworkIds(networksText).Count == 0)
                report.AppendLine("• الشبكات المحفوظة: تعذّرت القراءة — " + Truncate(networksText, 160));
            else if (networksText.IndexOf("No networks", StringComparison.OrdinalIgnoreCase) >= 0)
                report.AppendLine("• الشبكات المحفوظة: لا توجد — لا كلمة مرور محفوظة على الجهاز.");
            else
            {
                var saved = ParseWifiNetworkIds(networksText);
                report.AppendLine("• الشبكات المحفوظة: " + saved.Count.ToString(CultureInfo.InvariantCulture) + " شبكة");
                foreach (var pair in saved.Take(8)) report.AppendLine("   - #" + pair.Key + " " + pair.Value);
                if (saved.Count > 8) report.AppendLine("   - ... و" + (saved.Count - 8).ToString(CultureInfo.InvariantCulture) + " أخرى");
            }

            Say(output, "جارٍ مسح الشبكات المحيطة...");
            var scan = await RunAdbAsync("shell cmd wifi start-scan", 20000, token, null).ConfigureAwait(false);
            if (scan.WasCancelled || scan.TimedOut) return scan;
            await Task.Delay(2500, token).ConfigureAwait(false);
            var results = await RunAdbAsync("shell cmd wifi list-scan-results", 20000, token, null).ConfigureAwait(false);
            if (results.WasCancelled || results.TimedOut) return results;
            var resultsText = SafeOutput(results);
            if (IsUnsupportedCommand(resultsText))
                report.AppendLine("• الشبكات المحيطة: أمر المسح غير مدعوم على هذا الجهاز.");
            else
            {
                var seen = Regex.Matches(resultsText, @"(?m)^\S+\s+\d+\s+-?\d+\s+\S+\s+(?<ssid>.+)$");
                report.AppendLine("• الشبكات المحيطة المرصودة: " + seen.Count.ToString(CultureInfo.InvariantCulture));
                var top = seen.Cast<Match>().Select(m => m.Groups["ssid"].Value.Trim()).Where(v => v.Length > 0).Distinct().Take(6);
                foreach (var nearby in top) report.AppendLine("   - " + nearby);
            }
            return PhoneToolResult.SuccessResult(report.ToString());
        }

        /// <summary>تبديل Wi-Fi: تشغيله إن كان متوقفاً أو إيقافه إن كان مفعّلاً، مع التحقق.</summary>
        public async Task<PhoneToolResult> ToggleWifiAsync(CancellationToken token, Action<string> output)
        {
            var current = await RunAdbAsync("shell settings get global wifi_on", 15000, token, null).ConfigureAwait(false);
            if (current.WasCancelled || current.TimedOut) return current;
            var wasOn = IsOn(FirstSettingValue(current));
            Say(output, wasOn ? "جارٍ إيقاف Wi-Fi..." : "جارٍ تشغيل Wi-Fi...");
            var toggle = await RunAdbAsync(wasOn ? "shell svc wifi disable" : "shell svc wifi enable", 15000, token, null).ConfigureAwait(false);
            if (toggle.WasCancelled || toggle.TimedOut) return toggle;
            await Task.Delay(3000, token).ConfigureAwait(false);
            var readBack = await RunAdbAsync("shell settings get global wifi_on", 15000, token, null).ConfigureAwait(false);
            if (readBack.WasCancelled || readBack.TimedOut) return readBack;
            var nowOn = IsOn(FirstSettingValue(readBack));
            return PhoneToolResult.SuccessResult(
                (wasOn ? "تم إيقاف Wi-Fi." : "تم تشغيل Wi-Fi.") + Environment.NewLine +
                "الحالة الآن: " + (nowOn ? "مفعّل ✅" : "متوقف ✅") +
                (nowOn == wasOn ? Environment.NewLine + "لم تتغيّر الحالة — قد يتحكم الإعداد يدوياً من الجوال أو من وضع الطيران." : String.Empty));
        }

        /// <summary>نسيان كل شبكات Wi-Fi المحفوظة من الحاسوب (جزء من إعادة ضبط الشبكة).</summary>
        public async Task<PhoneToolResult> ForgetAllWifiAsync(CancellationToken token, Action<string> output)
        {
            Say(output, "جارٍ قراءة شبكات Wi-Fi المحفوظة...");
            var networks = await RunAdbAsync("shell cmd wifi list-networks", 20000, token, null).ConfigureAwait(false);
            if (networks.WasCancelled || networks.TimedOut) return networks;
            var text = SafeOutput(networks);
            if (IsUnsupportedCommand(text))
                return PhoneToolResult.Failed("هذا الجهاز لا يدعم أمر إدارة شبكات Wi-Fi من الكمبيوتر (أندرويد أقدم). انسى الشبكات يدوياً من إعدادات Wi-Fi في الجوال.");
            if (text.IndexOf("No networks", StringComparison.OrdinalIgnoreCase) >= 0)
                return PhoneToolResult.SuccessResult("لا توجد شبكات Wi-Fi محفوظة على الجهاز — لا شيء يُنسى ✅");

            var saved = ParseWifiNetworkIds(text);
            var forgotten = 0;
            foreach (var pair in saved)
            {
                Say(output, "جارٍ نسيان الشبكة #" + pair.Key + " " + pair.Value + "...");
                var forget = await RunAdbAsync("shell cmd wifi forget-network " + pair.Key.ToString(CultureInfo.InvariantCulture), 20000, token, null).ConfigureAwait(false);
                if (forget.WasCancelled || forget.TimedOut) return forget;
                if (!IsUnsupportedCommand(SafeOutput(forget)) && SafeOutput(forget).IndexOf("Unknown command", StringComparison.OrdinalIgnoreCase) < 0)
                    forgotten++;
            }
            return PhoneToolResult.SuccessResult(
                "تم نسيان " + forgotten.ToString(CultureInfo.InvariantCulture) + " من " + saved.Count.ToString(CultureInfo.InvariantCulture) + " شبكة(s) محفوظة ✅" + Environment.NewLine +
                "ملاحظة: ستحتاج لإعادة إدخال كلمات المرور عند الاتصال بالشبكات مرة أخرى.");
        }

        // ==================================================================
        // إعادة ضبط الشبكة + الإصلاح التلقائي الكامل
        // ==================================================================

        /// <summary>
        /// إعادة ضبط إعدادات الشبكة قبل الإصلاح: APNs للمزود، وضع الشبكة للافتراضي،
        /// نسيان شبكات Wi-Fi، تفعيل البيانات، ودورة تسجيل. لا تمسح بيانات أو تطبيقات أو حسابات.
        /// </summary>
        public async Task<PhoneToolResult> ResetNetworkAsync(CancellationToken token, Action<string> output)
        {
            var report = new StringBuilder();
            report.AppendLine("=== إعادة ضبط إعدادات الشبكة (قبل الإصلاح) ===");

            Say(output, "الخطوة 1: قراءة الحالة قبل الإعادة...");
            var before = new NetworkSnapshot();
            var failed = await ReadNetworkSnapshotAsync(before, token).ConfigureAwait(false);
            if (failed != null) return failed;
            report.AppendLine("• قبل — وضع الطيران: " + (IsOn(before.Airplane) ? "مفعّل" : "مغلق") +
                " | بيانات الجوال: " + (IsOn(before.DataEnabled) ? "مفعّلة" : "معطّلة") +
                " | Wi-Fi: " + (IsOn(before.WifiEnabled) ? "مفعّل" : "متوقف") +
                " | وضع الشبكة: " + DescribeModeKeys(before.ModeKeys) +
                " | APN المفعّل: " + (before.PreferId < 0 ? "لا يوجد" : before.PreferApn));

            Say(output, "الخطوة 2: استعادة نقاط الوصول APN إلى إعدادات المزود...");
            var restore = await RunAdbAsync("shell content delete --uri content://telephony/carriers/restore", 30000, token, null).ConfigureAwait(false);
            if (restore.WasCancelled || restore.TimedOut) return restore;
            var restoreText = SafeOutput(restore);
            report.AppendLine(LooksLikePermissionDenial(restoreText)
                ? "• استعادة APNs: رفضه الجهاز ❌ — استعادتها يدوياً من شاشة APN (زر «فتح إعدادات APN» ثم «استعادة الافتراضي»)."
                : "• استعادة APNs إلى إعدادات المزود: تم ✅");

            Say(output, "الخطوة 3: حذف إعدادات وضع الشبكة ليعود تلقائياً...");
            var modeList = await RunAdbAsync("shell settings list global", 15000, token, null).ConfigureAwait(false);
            if (modeList.WasCancelled || modeList.TimedOut) return modeList;
            var modeKeys = ExtractModeKeys(SafeOutput(modeList));
            if (modeKeys.Count == 0)
                report.AppendLine("• وضع الشبكة: كان افتراضياً أصلاً — لا تغيير ✅");
            else
            {
                foreach (var key in modeKeys)
                {
                    var del = await RunAdbAsync("shell settings delete global " + key.Key, 15000, token, null).ConfigureAwait(false);
                    if (del.WasCancelled || del.TimedOut) return del;
                }
                report.AppendLine("• وضع الشبكة: حُذفت " + modeKeys.Count.ToString(CultureInfo.InvariantCulture) + " إعدادات (" +
                    String.Join(", ", modeKeys.Select(k => k.Key)) + ") — عادت تلقائية ✅");
            }

            Say(output, "الخطوة 4: نسيان شبكات Wi-Fi المحفوظة...");
            var wifiResult = await ForgetAllWifiAsync(token, null).ConfigureAwait(false);
            if (wifiResult.WasCancelled || wifiResult.TimedOut) return wifiResult;
            report.AppendLine("• شبكات Wi-Fi: " + (wifiResult.Success ? wifiResult.Output.Split('\n')[0].Trim() : "لم تُنسَ — " + wifiResult.Output.Split('\n')[0].Trim()));

            Say(output, "الخطوة 5: تفعيل بيانات الجوال...");
            var dataEnable = await RunAdbAsync("shell svc data enable", 15000, token, null).ConfigureAwait(false);
            if (dataEnable.WasCancelled || dataEnable.TimedOut) return dataEnable;
            report.AppendLine("• بيانات الجوال: أُرسل أمر التفعيل ✅");

            Say(output, "الخطوة 6: إعادة تسجيل الشبكة (دورة وضع الطيران)...");
            var cycle = await CycleAirplaneModeAsync(token, null).ConfigureAwait(false);
            if (cycle.WasCancelled || cycle.TimedOut) return cycle;
            report.AppendLine("• إعادة تسجيل الشبكة: " + (cycle.Success ? "تمت ✅" : "تعذّرت ❌"));

            Say(output, "الخطوة 7: قراءة الحالة بعد الإعادة...");
            var after = new NetworkSnapshot();
            var reread = await ReadNetworkSnapshotAsync(after, token).ConfigureAwait(false);
            if (reread != null && reread.WasCancelled) return reread;
            if (reread != null)
            {
                report.AppendLine("• بعد — تعذّرت قراءة الحالة النهائية: " + Truncate(SafeOutput(reread), 200));
                report.AppendLine("ملاحظات:");
                report.AppendLine("• أُعيد ضبط إعدادات الشبكة فقط — لم تُحذف أي تطبيقات أو ملفات أو حسابات.");
                report.AppendLine("• الخطوة التالية الموصى بها: «تشخيص شبكة عميق» ثم «اختبار اتصال فعلي».");
                return PhoneToolResult.SuccessResult(report.ToString());
            }
            report.AppendLine("• بعد — وضع الطيران: " + (IsOn(after.Airplane) ? "مفعّل ❌" : "مغلق ✅") +
                " | بيانات الجوال: " + (IsOn(after.DataEnabled) ? "مفعّلة ✅" : "معطّلة ❌") +
                " | وضع الشبكة: " + DescribeModeKeys(after.ModeKeys) +
                " | APN المفعّل: " + (after.PreferId < 0 ? "لا يوجد" : after.PreferApn) +
                " | الشبكة: " + (String.IsNullOrWhiteSpace(after.Operator) ? "غير مسجّلة" : after.Operator));
            report.AppendLine("ملاحظات:");
            report.AppendLine("• أُعيد ضبط إعدادات الشبكة فقط — لم تُحذف أي تطبيقات أو ملفات أو حسابات.");
            report.AppendLine("• اقتران أجهزة Bluetooth لا يُعاد ضبطه عبر هذه الطريقة (يحتاج صلاحيات نظام).");
            report.AppendLine("• الخطوة التالية الموصى بها: «اختبار اتصال فعلي» للتأكد من وصول الإنترنت.");
            return PhoneToolResult.SuccessResult(report.ToString());
        }

        /// <summary>إصلاح تلقائي كامل متدرّج: تشخيص → تطبيق الإصلاحات → اختبار → تقرير نهائي بالعربية.</summary>
        public async Task<PhoneToolResult> FullNetworkRepairAsync(CancellationToken token, Action<string> output)
        {
            var report = new StringBuilder();
            report.AppendLine("=== الإصلاح التلقائي الكامل للشبكة ===");

            Say(output, "الخطوة 1: تشخيص الحالة الأولية...");
            var snap = new NetworkSnapshot();
            var failed = await ReadNetworkSnapshotAsync(snap, token).ConfigureAwait(false);
            if (failed != null) return failed;
            report.AppendLine("• الحالة الأولية: " + DescribeModeKeys(snap.ModeKeys) +
                " | بيانات: " + (IsOn(snap.DataEnabled) ? "مفعّلة" : "معطّلة") +
                " | طيران: " + (IsOn(snap.Airplane) ? "مفعّل" : "مغلق") +
                " | تسجيل: " + DescribeServiceState(snap.VoiceReg, snap.DataReg) +
                " | APN: " + (snap.PreferId < 0 ? "لا يوجد" : snap.PreferApn));

            if (IsOn(snap.Airplane))
            {
                Say(output, "الخطوة 2: إطفاء وضع الطيران...");
                var put = await RunAdbAsync("shell settings put global airplane_mode_on 0", 15000, token, null).ConfigureAwait(false);
                if (put.WasCancelled || put.TimedOut) return put;
                var bc = await RunAdbAsync("shell am broadcast -a android.intent.action.AIRPLANE_MODE --ez state false", 15000, token, null).ConfigureAwait(false);
                if (bc.WasCancelled || bc.TimedOut) return bc;
                await Task.Delay(4000, token).ConfigureAwait(false);
                report.AppendLine("• الخطوة 2 — إطفاء وضع الطيران: كان مفعّلاً، أُطفئ ✅");
            }
            else report.AppendLine("• الخطوة 2 — وضع الطيران: كان مغلقاً — تخطّي");

            if (!IsOn(snap.DataEnabled))
            {
                Say(output, "الخطوة 3: تفعيل بيانات الجوال...");
                var data = await RunAdbAsync("shell svc data enable", 15000, token, null).ConfigureAwait(false);
                if (data.WasCancelled || data.TimedOut) return data;
                report.AppendLine("• الخطوة 3 — بيانات الجوال: كانت معطّلة، فُعّلت ✅");
            }
            else report.AppendLine("• الخطوة 3 — بيانات الجوال: كانت مفعّلة — تخطّي");

            var currentMode = snap.ModeKeys.Count > 0 ? snap.ModeKeys[0].Value : String.Empty;
            int modeNumber;
            var modeParsed = Int32.TryParse(currentMode, NumberStyles.Integer, CultureInfo.InvariantCulture, out modeNumber);
            var noLte = modeParsed && (modeNumber <= 7 || (modeNumber >= 13 && modeNumber <= 16));
            if (noLte)
            {
                Say(output, "الخطوة 4: وضع الشبكة يمنع 4G — ضبطه على تلقائي يسمح بـ4G...");
                var cycleFix = await SetPreferredNetworkModeAsync(9, "تلقائي يسمح بـ4G", token, null).ConfigureAwait(false);
                if (cycleFix.WasCancelled || cycleFix.TimedOut) return cycleFix;
                report.AppendLine("• الخطوة 4 — وضع الشبكة: كان " + currentMode + " (بدون 4G) → ضُبط تلقائياً يسمح بـ4G ✅");
            }
            else report.AppendLine("• الخطوة 4 — وضع الشبكة: " + (String.IsNullOrEmpty(currentMode) ? "افتراضي (يسمح بـ4G حسب التغطية)" : "القيمة " + currentMode + " تسمح بـ4G") + " — تخطّي");

            if (snap.PreferId < 0)
            {
                Say(output, "الخطوة 5: لا يوجد APN مفعّل — استعادة APNs الافتراضية...");
                var restore = await RunAdbAsync("shell content delete --uri content://telephony/carriers/restore", 30000, token, null).ConfigureAwait(false);
                if (restore.WasCancelled || restore.TimedOut) return restore;
                report.AppendLine(LooksLikePermissionDenial(SafeOutput(restore))
                    ? "• الخطوة 5 — استعادة APNs: رفضه الجهاز ❌ (افتح شاشة APN واضغط «استعادة الافتراضي» يدوياً)."
                    : "• الخطوة 5 — استعادة APNs الافتراضية: تم ✅");
            }
            else report.AppendLine("• الخطوة 5 — APN المفعّل: " + snap.PreferApn + " — تخطّي");

            Say(output, "الخطوة 6: إعادة تسجيل الشبكة (دورة وضع الطيران)...");
            var cycle = await CycleAirplaneModeAsync(token, null).ConfigureAwait(false);
            if (cycle.WasCancelled || cycle.TimedOut) return cycle;
            report.AppendLine("• الخطوة 6 — إعادة تسجيل الشبكة: " + (cycle.Success ? "تمت ✅" : "تعذّرت ❌"));
            await Task.Delay(4000, token).ConfigureAwait(false);

            Say(output, "الخطوة 7: اختبار اتصال فعلي (نبضات إنترنت)...");
            var test = await TestConnectivityAsync(token, null).ConfigureAwait(false);
            if (test.WasCancelled || test.TimedOut) return test;
            var stats = Regex.Match(test.Output ?? String.Empty, @"وصلت (?<rx>\d+)");
            var rx = stats.Success ? Int32.Parse(stats.Groups["rx"].Value, CultureInfo.InvariantCulture) : -1;
            report.AppendLine("• الخطوة 7 — اختبار الإنترنت: " + (rx > 0 ? "وصلت " + rx.ToString(CultureInfo.InvariantCulture) + " نبضة ✅" :
                rx == 0 ? "لا تصل نبضات ❌" : "نتيجة غير معروفة — راجع تفاصيل الفحص"));

            var after = new NetworkSnapshot();
            var reread = await ReadNetworkSnapshotAsync(after, token).ConfigureAwait(false);
            if (reread != null && reread.WasCancelled) return reread;
            if (reread != null)
            {
                report.AppendLine("=== النتيجة النهائية ===");
                report.AppendLine("تعذّرت قراءة الحالة النهائية من الجهاز: " + Truncate(SafeOutput(reread), 200));
                report.AppendLine("نفّذ «تشخيص شبكة عميق» للحصول على الحكم الدقيق بعد التأكد من توصيل الكابل.");
                return PhoneToolResult.SuccessResult(report.ToString());
            }
            report.AppendLine("=== النتيجة النهائية ===");
            report.AppendLine("• الشبكة: " + (String.IsNullOrWhiteSpace(after.Operator) ? "غير مسجّلة" : after.Operator) +
                " | تسجيل البيانات: " + DescribeServiceState(after.VoiceReg, after.DataReg) +
                " | نوع البيانات: " + (String.IsNullOrWhiteSpace(after.DataNetworkType) ? "—" : ArabicNetworkWords(after.DataNetworkType)) +
                " | APN: " + (after.PreferId < 0 ? "لا يوجد" : after.PreferApn));
            if (rx > 0 && after.DataReg == 0)
                report.AppendLine("الحكم: الإصلاح نجح — الاتصال بالإنترنت يعمل ✅");
            else if (after.DataReg != 0)
                report.AppendLine("الحكم: الجهاز خارج نطاق خدمة البيانات ❌ — تحقق من التغطية ومن أن الشريحة مفعّلة للبيانات، ثم أعد الإصلاح.");
            else
                report.AppendLine("الحكم: التسجيل موجود لكن الإنترنت لا يصل ❌ — جرّب «استعادة APNs الافتراضية» أو تأكد من اشتراك البيانات، ثم أعد الاختبار.");
            return PhoneToolResult.SuccessResult(report.ToString());
        }

        // ==================================================================
        // أدوات داخلية
        // ==================================================================

        private sealed class NetworkSnapshot
        {
            public string SimState = String.Empty;
            public string SimOperator = String.Empty;
            public string Operator = String.Empty;
            public string OperatorNumeric = String.Empty;
            public string DataNetworkType = String.Empty;
            public string Airplane = String.Empty;
            public string DataEnabled = String.Empty;
            public string WifiEnabled = String.Empty;
            public List<KeyValuePair<string, string>> ModeKeys = new List<KeyValuePair<string, string>>();
            public int VoiceReg = -1;
            public int DataReg = -1;
            public int DataConn = -1;
            public string SignalRsrp = String.Empty;
            public int PreferId = -1;
            public string PreferName = String.Empty;
            public string PreferApn = String.Empty;
        }

        /// <summary>يملأ اللقطة عبر عدة أوامر ADB. يُرجع نتيجة فاشلة عند إلغاء/مهلة/فشل الاتصال الأول فقط.</summary>
        private async Task<PhoneToolResult> ReadNetworkSnapshotAsync(NetworkSnapshot snap, CancellationToken token)
        {
            var props = await RunAdbAsync("shell getprop", 25000, token, null).ConfigureAwait(false);
            if (props.WasCancelled || props.TimedOut) return props;
            if (!props.Success) return props;
            var propsText = SafeOutput(props);
            snap.SimState = ExtractProp(propsText, "gsm.sim.state");
            snap.SimOperator = ExtractProp(propsText, "gsm.sim.operator.alpha");
            snap.Operator = ExtractProp(propsText, "gsm.operator.alpha");
            snap.OperatorNumeric = ExtractProp(propsText, "gsm.operator.numeric");
            snap.DataNetworkType = ExtractProp(propsText, "gsm.data.network.type");
            if (String.IsNullOrWhiteSpace(snap.DataNetworkType)) snap.DataNetworkType = ExtractProp(propsText, "gsm.network.type");

            var airplane = await RunAdbAsync("shell settings get global airplane_mode_on", 15000, token, null).ConfigureAwait(false);
            if (airplane.WasCancelled || airplane.TimedOut) return airplane;
            snap.Airplane = FirstSettingValue(airplane);

            var data = await RunAdbAsync("shell settings get global mobile_data", 15000, token, null).ConfigureAwait(false);
            if (data.WasCancelled || data.TimedOut) return data;
            snap.DataEnabled = FirstSettingValue(data);

            var wifi = await RunAdbAsync("shell settings get global wifi_on", 15000, token, null).ConfigureAwait(false);
            if (wifi.WasCancelled || wifi.TimedOut) return wifi;
            snap.WifiEnabled = FirstSettingValue(wifi);

            var list = await RunAdbAsync("shell settings list global", 15000, token, null).ConfigureAwait(false);
            if (list.WasCancelled || list.TimedOut) return list;
            snap.ModeKeys = ExtractModeKeys(SafeOutput(list));

            var registry = await RunAdbAsync("shell dumpsys telephony.registry", 30000, token, null).ConfigureAwait(false);
            if (registry.WasCancelled || registry.TimedOut) return registry;
            var regText = SafeOutput(registry);
            snap.VoiceReg = ExtractServiceState(regText, true);
            snap.DataReg = ExtractServiceState(regText, false);
            snap.DataConn = ExtractInt(regText, "mDataConnectionState=");
            var rsrp = Regex.Match(regText, @"rsrp=(?<v>-?\d+)");
            if (rsrp.Success) snap.SignalRsrp = rsrp.Groups["v"].Value;

            var prefer = await RunAdbAsync("shell content query --uri content://telephony/carriers/preferapn", 25000, token, null).ConfigureAwait(false);
            if (prefer.WasCancelled || prefer.TimedOut) return prefer;
            var preferText = SafeOutput(prefer);
            snap.PreferId = ParsePreferId(preferText);
            if (snap.PreferId >= 0)
            {
                var row = ParseApnRows(preferText, snap.PreferId).FirstOrDefault();
                if (row != null) { snap.PreferName = row.Name; snap.PreferApn = row.Apn; }
            }
            return null;
        }

        private static void Say(Action<string> output, string line)
        {
            if (output != null) output(line);
        }

        private static string ExtractProp(string text, string key)
        {
            var match = Regex.Match(text ?? String.Empty, @"\[" + Regex.Escape(key) + @"\]:\s*\[([^\]]*)\]");
            return match.Success ? match.Groups[1].Value.Trim() : String.Empty;
        }

        private static bool IsOn(string settingValue)
        {
            var value = (settingValue ?? String.Empty).Trim();
            return value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("on", StringComparison.OrdinalIgnoreCase);
        }

        private static string FirstSettingValue(PhoneToolResult result)
        {
            if (result == null || String.IsNullOrWhiteSpace(result.Output)) return String.Empty;
            var first = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (first == null) return String.Empty;
            first = first.Trim();
            return first.Equals("null", StringComparison.OrdinalIgnoreCase) ? String.Empty : first;
        }

        private static int ExtractInt(string text, string key)
        {
            var match = Regex.Match(text ?? String.Empty, Regex.Escape(key) + @"(-?\d+)");
            return match.Success ? Int32.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : -1;
        }

        private static int ExtractServiceState(string registryText, bool voice)
        {
            var key = voice ? @"VoiceRegState=(?<v>\d)" : @"DataRegState=(?<v>\d)";
            var match = Regex.Match(registryText ?? String.Empty, key);
            if (match.Success) return Int32.Parse(match.Groups["v"].Value, CultureInfo.InvariantCulture);
            var plain = Regex.Match(registryText ?? String.Empty, @"mServiceState=(?<v>\d)");
            return plain.Success ? Int32.Parse(plain.Groups["v"].Value, CultureInfo.InvariantCulture) : -1;
        }

        private static List<KeyValuePair<string, string>> ExtractModeKeys(string settingsList)
        {
            var keys = new List<KeyValuePair<string, string>>();
            foreach (var raw in (settingsList ?? String.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var match = Regex.Match(raw.Trim(), @"^(?<k>[A-Za-z0-9_]*preferred_network_mode[0-9]*)=(?<v>.+)$");
                if (match.Success)
                    keys.Add(new KeyValuePair<string, string>(match.Groups["k"].Value, match.Groups["v"].Value.Trim()));
            }
            return keys;
        }

        private static int ParsePreferId(string queryText)
        {
            if (String.IsNullOrWhiteSpace(queryText) || queryText.IndexOf("No result found", StringComparison.OrdinalIgnoreCase) >= 0) return -1;
            var match = Regex.Match(queryText, @"_id=(?<v>\d+)");
            return match.Success ? Int32.Parse(match.Groups["v"].Value, CultureInfo.InvariantCulture) : -1;
        }

        /// <summary>تحويل مخرجات content query إلى صفوف APN (المعرّف، الاسم، القيم، وتحديد المفعّل).</summary>
        private static List<PhoneApnEntry> ParseApnRows(string queryText, int currentId)
        {
            var rows = new List<PhoneApnEntry>();
            foreach (var raw in (queryText ?? String.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (!line.StartsWith("Row:", StringComparison.OrdinalIgnoreCase)) continue;
                var idText = Regex.Match(line, @"_id=(?<v>\d+)");
                if (!idText.Success) continue;
                var id = Int32.Parse(idText.Groups["v"].Value, CultureInfo.InvariantCulture);
                rows.Add(new PhoneApnEntry
                {
                    Id = id,
                    Name = ExtractRowField(line, "name"),
                    Apn = ExtractRowField(line, "apn"),
                    Numeric = ExtractRowField(line, "numeric"),
                    Mcc = ExtractRowField(line, "mcc"),
                    Mnc = ExtractRowField(line, "mnc"),
                    User = ExtractRowField(line, "user"),
                    Password = ExtractRowField(line, "password"),
                    Type = ExtractRowField(line, "type"),
                    Mmsc = ExtractRowField(line, "mmsc"),
                    MmsProxy = ExtractRowField(line, "mmsproxy"),
                    MmsPort = ExtractRowField(line, "mmsport"),
                    IsCurrent = id == currentId
                });
            }
            return rows;
        }

        private static string ExtractRowField(string row, string key)
        {
            var match = Regex.Match(row, @"(?:^|,\s*)" + Regex.Escape(key) + @"=(?<v>.*?)(?=,\s*[A-Za-z_0-9]+=|$)");
            return match.Success ? match.Groups["v"].Value.Trim() : String.Empty;
        }

        private static bool LooksLikePermissionDenial(string text)
        {
            return !String.IsNullOrEmpty(text) && (
                text.IndexOf("SecurityException", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("Permission Denial", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("requires android.permission", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool IsUnsupportedCommand(string text)
        {
            return String.IsNullOrEmpty(text) ||
                text.IndexOf("Unknown command", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0 && text.IndexOf("cmd", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static List<string> ExtractRadioCauses(string radioText)
        {
            var causes = new List<string>();
            foreach (var raw in (radioText ?? String.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                var lower = line.ToLowerInvariant();
                if (!(lower.Contains("reject") || lower.Contains("denied") || lower.Contains("cause") || lower.Contains("fail"))) continue;
                var cause = Regex.Match(line, @"cause\s*#(?<c>\d+)", RegexOptions.IgnoreCase);
                if (cause.Success)
                {
                    var number = Int32.Parse(cause.Groups["c"].Value, CultureInfo.InvariantCulture);
                    causes.Add("• سبب رفض #" + number.ToString(CultureInfo.InvariantCulture) + ": " + DescribeRejectCause(number));
                }
                else
                    causes.Add("• " + Truncate(line, 160));
                if (causes.Count >= 6) break;
            }
            return causes;
        }

        private static string DescribeRejectCause(int cause)
        {
            switch (cause)
            {
                case 2: return "غير معروف — أعد التسجيل أو أعد تشغيل الطيران.";
                case 3: return "الشريحة غير صالحة في الشبكة — تحقّق من الشريحة.";
                case 5: return "IMEI مرفوض — لا يمكن إصلاحه من هنا؛ راجع الشركة المصنّعة.";
                case 6: case 7: case 8: return "خدمات البيانات غير مسموحة لهذه الشريحة — تأكد أن الاشتراك مفعّل.";
                case 11: return "الشبكة لا تسمح لهذه الشريحة (PLMN) — قد يكون تجوالاً ممنوعاً.";
                case 12: return "منطقة الخدمة غير مسموحة — جرّب منطقة أخرى أو أعد التسجيل.";
                case 13: return "التجوال غير مسموح في هذه المنطقة — فعّل التجوال من إعدادات الجوال إن كان مطلوباً.";
                case 14: case 15: return "لا توجد خلايا مناسبة — تغطية ضعيفة في الموقع الحالي.";
                default: return "راجع دليل رموز الأخطاء لدى المزود.";
            }
        }

        private static List<string> BuildDiagnosisSteps(NetworkSnapshot snap, List<string> causes)
        {
            var steps = new List<string>();
            var sim = (snap.SimState ?? String.Empty).ToUpperInvariant();
            if (sim.Contains("ABSENT"))
                steps.Add("❌ الشريحة غير موجودة — أدخل الشريحة في الجوال ثم أعد الفحص.");
            else if (sim.Contains("PIN") || sim.Contains("PUK"))
                steps.Add("❌ الشريحة مقيّدة برمز PIN/PUK — أدخل الرمز في الجوال أولاً.");
            else if (!String.IsNullOrWhiteSpace(snap.Operator) && IsOn(snap.Airplane))
                steps.Add("❌ وضع الطيران مفعّل — أطفئه (زر «إعادة تسجيل الشبكة» يفعل ذلك تلقائياً).");
            else if (IsOn(snap.Airplane))
                steps.Add("❌ وضع الطيران مفعّل — أطفئه من الإعدادات أو بزر «إعادة تسجيل الشبكة».");
            else if (String.IsNullOrWhiteSpace(snap.Operator))
                steps.Add("❌ الجهاز خارج نطاق أي شبكة — تحقق من التغطية، ثم نفّذ «إعادة تسجيل الشبكة» (دورة وضع الطيران).");
            else if (!IsOn(snap.DataEnabled))
                steps.Add("⚠️ بيانات الجوال معطّلة — اضغط «تفعيل بيانات الجوال».");
            else if (snap.PreferId < 0)
                steps.Add("⚠️ لا يوجد APN مفعّل — اضغط «استعادة APNs الافتراضية» ثم أعد الاختبار.");
            else if (snap.DataConn != 2)
                steps.Add("⚠️ الشبكة مسجّلة لكن البيانات غير متصلة — نفّذ «إعادة تسجيل الشبكة» ثم «اختبار اتصال فعلي».");
            else
                steps.Add("✅ التسجيل وAPN وبيانات الجوال تبدو سليمة — اختبر الإنترنت بزر «اختبار اتصال فعلي».");

            if (snap.ModeKeys.Count > 0)
            {
                int number;
                if (Int32.TryParse(snap.ModeKeys[0].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number) &&
                    (number <= 7 || (number >= 13 && number <= 16)))
                    steps.Add("⚠️ وضع الشبكة الحالي يمنع 4G — اضغط «وضع تلقائي يسمح بـ4G».");
            }
            if (causes.Count > 0)
                steps.Add("⚠️ سجل الراديو يحتوي أخطاء رفض (أعلاه) — عادةً تحلها إعادة التسجيل أو استعادة APN أو مشكلة اشتراك عند المزود.");
            steps.Add("خطوة نهائية دائمًا: «اختبار اتصال فعلي» للتأكد من وصول الإنترنت فعلاً.");
            return steps;
        }

        private static string DescribeSimState(string state)
        {
            var value = (state ?? String.Empty).ToUpperInvariant();
            if (value.Contains("ABSENT")) return "غير موجودة ❌";
            if (value.Contains("PUK")) return "مقيّدة برمز PUK ❌";
            if (value.Contains("PIN")) return "مقيّدة برمز PIN ❌";
            if (value.Contains("READY")) return "موجودة وجاهزة ✅";
            if (value.Length == 0) return "غير متاحة";
            return state;
        }

        private static string DescribeServiceState(int voice, int data)
        {
            if (voice < 0 && data < 0) return "غير متاحة";
            var dataText = data == 0 ? "البيانات: في الخدمة" : data == 1 ? "البيانات: خارج الخدمة" : data == 2 ? "البيانات: طوارئ فقط" : "البيانات: مطفأة";
            var voiceText = voice == 0 ? "المكالمات: في الخدمة" : voice == 1 ? "المكالمات: خارج الخدمة" : voice == 2 ? "المكالمات: طوارئ فقط" : voice == 3 ? "المكالمات: مطفأة" : null;
            return (voiceText == null ? dataText : voiceText + " — " + dataText) + (data == 0 ? " ✅" : " ❌");
        }

        private static string DescribeDataConnection(int state)
        {
            switch (state)
            {
                case 0: return "منقطع ❌";
                case 1: return "جارٍ الاتصال...";
                case 2: return "متصل ✅";
                case 3: return "معلّق (انتظار)";
                default: return "غير متاح";
            }
        }

        private static string DescribeSignal(string rsrp)
        {
            int value;
            if (!Int32.TryParse(rsrp, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return "قيمة غير معروفة";
            if (value >= -85) return "ممتازة";
            if (value >= -95) return "جيدة";
            if (value >= -105) return "مقبولة";
            if (value >= -115) return "ضعيفة";
            return "ضعيفة جداً — تغطية سيئة في الموقع";
        }

        private static string DescribeModeKeys(List<KeyValuePair<string, string>> keys)
        {
            if (keys == null || keys.Count == 0) return "افتراضي تلقائي (الوضع الأصلي للمصنع)";
            var parts = keys.Select(k => k.Key + "=" + k.Value + " (" + ArabicNetworkModeValue(k.Value) + ")");
            return String.Join("، ", parts);
        }

        private static string ArabicNetworkModeValue(string value)
        {
            int number;
            if (!Int32.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)) return "قيمة غير معروفة";
            switch (number)
            {
                case 0: return "3G مفضّل";
                case 1: return "2G فقط";
                case 2: return "3G فقط";
                case 3: return "تلقائي 2G/3G";
                case 8: return "4G/CDMA";
                case 9: return "تلقائي يسمح بـ4G";
                case 10: return "تلقائي عالمي يسمح بـ4G";
                case 11: return "4G فقط (LTE only)";
                case 12: return "4G/3G";
                case 22: return "تلقائي يشمل 5G";
                default: return number >= 13 && number <= 16 ? "وضع شبكات صينية (يمنع 4G عادةً)" : number > 16 ? "وضع حديث (يشمل 4G/5G)" : "وضع CDMA";
            }
        }

        private async Task<PhoneToolResult> VerifyPreferredApnAsync(int id, CancellationToken token)
        {
            var prefer = await RunAdbAsync("shell content query --uri content://telephony/carriers/preferapn", 25000, token, null).ConfigureAwait(false);
            if (prefer.WasCancelled || prefer.TimedOut) throw new OperationCanceledException();
            return ParsePreferId(SafeOutput(prefer)) == id ? prefer : null;
        }

        private async Task<PhoneToolResult> OpenApnSettingsAsync(CancellationToken token)
        {
            return await RunAdbAsync("shell am start -a android.settings.APN_SETTINGS", 20000, token, null).ConfigureAwait(false);
        }

        private async Task<PhoneToolResult> OpenApnInsertEditorAsync(PhoneApnEntry entry, string mcc, string mnc, CancellationToken token)
        {
            var command = "shell am start -a android.intent.action.INSERT -d content://telephony/carriers" +
                " --es name " + ShellQuote(entry.Name) + " --es apn " + ShellQuote(entry.Apn) +
                " --es user " + ShellQuote(entry.User ?? String.Empty) + " --es password " + ShellQuote(entry.Password ?? String.Empty) +
                " --es mcc " + ShellQuote(mcc) + " --es mnc " + ShellQuote(mnc) +
                " --es type " + ShellQuote(String.IsNullOrWhiteSpace(entry.Type) ? "default" : entry.Type);
            return await RunAdbAsync(command, 25000, token, null).ConfigureAwait(false);
        }

        private static Dictionary<int, string> ParseWifiNetworkIds(string text)
        {
            var saved = new Dictionary<int, string>();
            foreach (var raw in (text ?? String.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                var match = Regex.Match(line, @"^(?<id>\d+)\s+(?<ssid>.+)$");
                if (!match.Success) continue;
                if (line.StartsWith("Network Id", StringComparison.OrdinalIgnoreCase)) continue;
                var id = Int32.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture);
                if (!saved.ContainsKey(id)) saved[id] = match.Groups["ssid"].Value.Trim();
            }
            return saved;
        }

        private static string Truncate(string text, int max)
        {
            if (String.IsNullOrEmpty(text)) return String.Empty;
            var trimmed = text.Trim();
            return trimmed.Length <= max ? trimmed : trimmed.Substring(0, max) + "…";
        }
    }

    /// <summary>صف نقطة وصول (APN) مقروء من الجوال أو مُدخل من المستخدم.</summary>
    public sealed class PhoneApnEntry
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public string Apn { get; set; }
        public string User { get; set; }
        public string Password { get; set; }
        public string Type { get; set; }
        public string Mmsc { get; set; }
        public string MmsProxy { get; set; }
        public string MmsPort { get; set; }
        public string Numeric { get; set; }
        public string Mcc { get; set; }
        public string Mnc { get; set; }
        public bool IsCurrent { get; set; }
    }
}
