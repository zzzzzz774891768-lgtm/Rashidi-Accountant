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
            using (BeginAdbOperation())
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
}

        /// <summary>اختبار اتصال حقيقي: حالة بيانات الجوال + 3 نبضات إنترنت فعليّة مع زمن الاستجابة.</summary>
        public async Task<PhoneToolResult> TestConnectivityAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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
}

        // ==================================================================
        // إصلاح سريع
        // ==================================================================

        /// <summary>تفعيل أو تعطيل بيانات الجوال من الحاسوب مع التحقق من النتيجة.</summary>
        public async Task<PhoneToolResult> SetMobileDataAsync(bool enable, CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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
            var report = (enable ? "تفعيل بيانات الجوال" : "تعطيل بيانات الجوال") + Environment.NewLine +
                "الحالة المقروءة بعد التنفيذ: " + (IsOn(now) ? "مفعّلة" : "معطّلة") + Environment.NewLine +
                "رمز الأمر: " + (toggle.Success ? "نجح" : "فشل") + " | القيمة المطلوبة: " + wanted + " | القيمة المقروءة: " + (String.IsNullOrWhiteSpace(now) ? "غير متاحة" : now);
            if (!toggle.Success || !readBack.Success || !ok)
                return PhoneToolResult.Failed(report + Environment.NewLine + "لم يتم تأكيد الحالة المطلوبة؛ لم يُعلن نجاح زائف. راجع صلاحيات الجهاز أو نفّذ التغيير يدوياً.");
            return PhoneToolResult.SuccessResult(report + Environment.NewLine + "تم التحقق من الحالة المطلوبة فعلياً ✅");
                    }
}

        /// <summary>دورة وضع الطيران: تشغيل ثم إطفاء لإعادة تسجيل الشبكة — أشهر علاج لـ«الشبكة الهاوية».</summary>
        public async Task<PhoneToolResult> CycleAirplaneModeAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
            {
                PhoneToolResult result = null;
                var mayBeOn = false;
                try
                {
                    Say(output, "الخطوة 1: تفعيل وضع الطيران مؤقتاً...");
                    mayBeOn = true;
                    var on = await RunAdbAsync("shell settings put global airplane_mode_on 1", 15000, token, null).ConfigureAwait(false);
                    if (on.WasCancelled || on.TimedOut) { result = on; return result; }
                    if (!on.Success) { result = PhoneToolResult.Failed("فشل كتابة تفعيل وضع الطيران. " + SafeOutput(on)); return result; }
                    var verifyOn = await RunAdbAsync("shell settings get global airplane_mode_on", 10000, token, null).ConfigureAwait(false);
                    if (verifyOn.WasCancelled || verifyOn.TimedOut) { result = verifyOn; return result; }
                    if (!verifyOn.Success || FirstSettingValue(verifyOn) != "1")
                    { result = PhoneToolResult.Failed("لم يتم التحقق من تفعيل وضع الطيران؛ ستجري محاولة إطفائه. " + SafeOutput(verifyOn)); return result; }
                    var broadcastOn = await RunAdbAsync("shell am broadcast -a android.intent.action.AIRPLANE_MODE --ez state true", 12000, token, null).ConfigureAwait(false);
                    if (broadcastOn.WasCancelled || broadcastOn.TimedOut) { result = broadcastOn; return result; }
                    if (!IsAirplaneBroadcastAccepted(broadcastOn))
                    { result = PhoneToolResult.Failed("رفض أندرويد بث تفعيل وضع الطيران. " + SafeOutput(broadcastOn)); return result; }
                    await Task.Delay(4000, token).ConfigureAwait(false);
                    Say(output, "الخطوة 2: إطفاء وضع الطيران وإعادة تسجيل الشبكة...");
                    var off = await RunAdbAsync("shell settings put global airplane_mode_on 0", 15000, token, null).ConfigureAwait(false);
                    if (off.WasCancelled || off.TimedOut) { result = off; return result; }
                    if (!off.Success) { result = PhoneToolResult.Failed("فشل كتابة إطفاء وضع الطيران. " + SafeOutput(off)); return result; }
                    var broadcastOff = await RunAdbAsync("shell am broadcast -a android.intent.action.AIRPLANE_MODE --ez state false", 15000, token, null).ConfigureAwait(false);
                    if (broadcastOff.WasCancelled || broadcastOff.TimedOut) { result = broadcastOff; return result; }
                    if (!IsAirplaneBroadcastAccepted(broadcastOff))
                    { result = PhoneToolResult.Failed("رفض أندرويد بث إطفاء وضع الطيران. " + SafeOutput(broadcastOff)); return result; }
                    await Task.Delay(5000, token).ConfigureAwait(false);
                    var verifyOff = await RunAdbAsync("shell settings get global airplane_mode_on", 10000, token, null).ConfigureAwait(false);
                    if (verifyOff.WasCancelled || verifyOff.TimedOut) { result = verifyOff; return result; }
                    if (!verifyOff.Success || FirstSettingValue(verifyOff) != "0")
                    { result = PhoneToolResult.Failed("لم يؤكد الهاتف إيقاف وضع الطيران بعد الأمر. " + SafeOutput(verifyOff)); return result; }
                    var props = await RunAdbAsync("shell getprop gsm.operator.alpha", 15000, token, null).ConfigureAwait(false);
                    if (props.WasCancelled || props.TimedOut) { result = props; return result; }
                    if (!props.Success) { result = PhoneToolResult.Failed("تعذرت قراءة المشغل بعد إطفاء وضع الطيران. " + SafeOutput(props)); return result; }
                    var operatorName = ExtractProp(SafeOutput(props), "gsm.operator.alpha");
                    result = PhoneToolResult.SuccessResult("=== إعادة تسجيل الشبكة ===" + Environment.NewLine +
                        "• تشغيل وضع الطيران والتحقق منه: تم ✅" + Environment.NewLine +
                        "• إطفاء وضع الطيران والتحقق منه: تم ✅" + Environment.NewLine +
                        "• الشبكة: " + (String.IsNullOrWhiteSpace(operatorName) ? "لم تسجّل بعد" : operatorName));
                    mayBeOn = false;
                }
                catch (OperationCanceledException)
                {
                    result = PhoneToolResult.Cancelled("أُلغيت العملية؛ يجري التأكد من إطفاء وضع الطيران.");
                }
                finally
                {
                    if (mayBeOn)
                    {
                        // Cleanup is bounded, independent from the cancelled user token, and verifies the final state.
                        using (var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
                        {
                            try
                            {
                                var putOff = await RunAdbAsync("shell settings put global airplane_mode_on 0", 7000, cleanup.Token, null).ConfigureAwait(false);
                                var broadcast = await RunAdbAsync("shell am broadcast -a android.intent.action.AIRPLANE_MODE --ez state false", 7000, cleanup.Token, null).ConfigureAwait(false);
                                var check = await RunAdbAsync("shell settings get global airplane_mode_on", 7000, cleanup.Token, null).ConfigureAwait(false);
                                var restored = putOff.Success && IsAirplaneBroadcastAccepted(broadcast) && check.Success && FirstSettingValue(check) == "0";
                                if (!restored)
                                    result = PhoneToolResult.Failed("تعذّر تأكيد إطفاء وضع الطيران أثناء التنظيف النهائي. أطفئه يدوياً من الهاتف فوراً. " + SafeOutput(putOff) + " " + SafeOutput(broadcast) + " " + SafeOutput(check));
                                else if (result != null)
                                    result.Output += Environment.NewLine + "تم إطفاء وضع الطيران والتحقق منه في التنظيف النهائي ✅";
                            }
                            catch (Exception ex)
                            { result = PhoneToolResult.Failed("فشل التنظيف النهائي لوضع الطيران؛ أطفئه يدوياً من الهاتف فوراً. " + ex.Message); }
                        }
                    }
                }
                return result ?? PhoneToolResult.Failed("لم تكتمل دورة وضع الطيران.");
            }
        }

        /// <summary>ضبط وضع الشبكة المفضل (4G فقط / تلقائي يسمح بـ4G) ثم دورة تسجيل والتحقق من النوع الفعلي.</summary>
        public async Task<PhoneToolResult> SetPreferredNetworkModeAsync(int mode, string label, CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
            {
            Say(output, "جارٍ قراءة إعدادات وضع الشبكة الحالية...");
            var list = await RunAdbAsync("shell settings list global", 15000, token, null).ConfigureAwait(false);
            if (list.WasCancelled || list.TimedOut) return list;
            if (!list.Success) return PhoneToolResult.Failed("تعذرت قراءة إعدادات وضع الشبكة؛ لم يتم إجراء أي تغيير. " + SafeOutput(list));
            var keys = ExtractModeKeys(SafeOutput(list));
            var before = keys.Count == 0 ? "(لا يوجد إعداد مكتوب — الوضع الافتراضي)" : DescribeModeKeys(keys);

            Say(output, "جارٍ ضبط وضع الشبكة على: " + label + "...");
            var written = new List<string>();
            if (keys.Count == 0)
            {
                var single = await RunAdbAsync("shell settings put global preferred_network_mode " + mode.ToString(CultureInfo.InvariantCulture), 15000, token, null).ConfigureAwait(false);
                if (single.WasCancelled || single.TimedOut) return single;
                if (!single.Success) return PhoneToolResult.Failed("فشل كتابة وضع الشبكة الافتراضي. " + SafeOutput(single));
                written.Add("preferred_network_mode");
            }
            else
            {
                foreach (var key in keys)
                {
                    var put = await RunAdbAsync("shell settings put global " + key.Key + " " + mode.ToString(CultureInfo.InvariantCulture), 15000, token, null).ConfigureAwait(false);
                    if (put.WasCancelled || put.TimedOut) return put;
                    if (!put.Success) return PhoneToolResult.Failed("فشل كتابة وضع الشبكة للمفتاح " + key.Key + ". " + SafeOutput(put));
                    written.Add(key.Key);
                }
            }

            Say(output, "جارٍ إعادة تسجيل الشبكة لتطبيق الوضع الجديد (دورة وضع طيران)...");
            var cycle = await CycleAirplaneModeAsync(token, null).ConfigureAwait(false);
            if (cycle.WasCancelled || cycle.TimedOut) return cycle;
            if (!cycle.Success) return PhoneToolResult.Failed("فشلت دورة إعادة تسجيل الشبكة؛ لم يتم إعلان نجاح العملية. " + cycle.Output);
            await Task.Delay(3000, token).ConfigureAwait(false);

            var verifyList = await RunAdbAsync("shell settings list global", 15000, token, null).ConfigureAwait(false);
            if (verifyList.WasCancelled || verifyList.TimedOut) return verifyList;
            if (!verifyList.Success) return PhoneToolResult.Failed("تعذرت قراءة إعدادات الشبكة بعد الكتابة؛ لم يتم تأكيد نجاح التغيير. " + SafeOutput(verifyList));
            var afterKeys = ExtractModeKeys(SafeOutput(verifyList));
            var expectedKeys = written.ToDictionary(k => k, k => mode, StringComparer.Ordinal);
            var valuesVerified = expectedKeys.All(expected => afterKeys.Any(actualKey =>
                String.Equals(actualKey.Key, expected.Key, StringComparison.Ordinal) && String.Equals(actualKey.Value, expected.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)));
            var netType = await RunAdbAsync("shell getprop gsm.data.network.type", 15000, token, null).ConfigureAwait(false);
            if (netType.WasCancelled || netType.TimedOut) return netType;
            if (!netType.Success) return PhoneToolResult.Failed("تعذرت قراءة نوع الشبكة الفعلي بعد التغيير؛ لا يمكن إعلان نجاح العملية. " + SafeOutput(netType));
            var actual = ExtractProp(SafeOutput(netType), "gsm.data.network.type");

            var report = new StringBuilder();
            report.AppendLine("=== ضبط وضع الشبكة: " + label + " ===");
            report.AppendLine("• القيمة قبل: " + before);
            report.AppendLine("• المفاتيح التي كُتبت: " + (written.Count == 0 ? "لا شيء" : String.Join(", ", written)));
            report.AppendLine("• القيمة بعد: " + DescribeModeKeys(afterKeys));
            report.AppendLine("• نوع شبكة البيانات الفعلي الآن: " + (String.IsNullOrWhiteSpace(actual) ? "غير متاح" : ArabicNetworkWords(actual)));
            var wanted = mode == 11 ? "LTE" : mode == 9 ? "LTE" : mode == 2 ? "UMTS" : null;
            report.AppendLine("• التحقق من قيم جميع شرائح SIM المكتشفة: " + (valuesVerified ? "مطابق ✅" : "غير مطابق ❌"));
            if (!valuesVerified)
                return PhoneToolResult.Failed(report.ToString() + "\nلم تُحفظ كل قيم المفاتيح المطلوبة كما طُلب؛ لم يتم إعلان النجاح.");
            if (String.IsNullOrWhiteSpace(actual))
                return PhoneToolResult.Failed(report.ToString() + "\nلم يوفر الجهاز نوع شبكة فعلياً للتحقق؛ القيم المكتوبة وحدها لا تكفي لإعلان النجاح.");
            if (!String.IsNullOrEmpty(wanted) && actual.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) < 0 && mode != 9)
                return PhoneToolResult.Failed(report.ToString() + "\nنوع الشبكة الفعلي لا يطابق الوضع المطلوب؛ قد يتجاهل الجهاز الإعداد أو يرفضه.");
            if (mode == 9)
                report.AppendLine("النتيجة: تم التحقق من حفظ وضع تلقائي يسمح بـ4G ومن قراءة نوع الشبكة الحالي؛ لا يعني ذلك أن 4G متاح في موقع الهاتف.");
            else
                report.AppendLine("النتيجة: تم التحقق من قيم الإعداد ونوع الشبكة الفعلي ✅");
            return PhoneToolResult.SuccessResult(report.ToString());
                    }
}

        /// <summary>حذف إعدادات وضع الشبكة المكتوبة ليعود الجهاز لوضعه الافتراضي التلقائي.</summary>
        public async Task<PhoneToolResult> ResetPreferredNetworkModeAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
            {
            Say(output, "جارٍ قراءة إعدادات وضع الشبكة...");
            var list = await RunAdbAsync("shell settings list global", 15000, token, null).ConfigureAwait(false);
            if (list.WasCancelled || list.TimedOut) return list;
            if (!list.Success) return PhoneToolResult.Failed("تعذرت قراءة الإعدادات؛ لم يتم حذف أي مفتاح. " + SafeOutput(list));
            var keys = ExtractModeKeys(SafeOutput(list));
            if (keys.Count == 0)
                return PhoneToolResult.SuccessResult("لا توجد إعدادات وضع شبكة مكتوبة على هذا الجهاز — هو أصلاً في وضعه الافتراضي التلقائي ✅");

            var deleted = new List<string>();
            foreach (var key in keys)
            {
                var del = await RunAdbAsync("shell settings delete global " + key.Key, 15000, token, null).ConfigureAwait(false);
                if (del.WasCancelled || del.TimedOut) return del;
                if (!del.Success) return PhoneToolResult.Failed("فشل حذف إعداد الشبكة " + key.Key + ". " + SafeOutput(del));
                deleted.Add(key.Key + " (كان: " + key.Value + ")");
            }
            var verifyReset = await RunAdbAsync("shell settings list global", 15000, token, null).ConfigureAwait(false);
            if (verifyReset.WasCancelled || verifyReset.TimedOut) return verifyReset;
            if (!verifyReset.Success) return PhoneToolResult.Failed("تعذرت قراءة الإعدادات بعد الحذف؛ لم يتم تأكيد إعادة الضبط. " + SafeOutput(verifyReset));
            var remainingKeys = ExtractModeKeys(SafeOutput(verifyReset));
            if (remainingKeys.Count > 0)
                return PhoneToolResult.Failed("بقيت مفاتيح وضع الشبكة التالية بعد الحذف: " + DescribeModeKeys(remainingKeys));
            Say(output, "جارٍ إعادة تسجيل الشبكة لتطبيق الوضع الافتراضي...");
            var cycle = await CycleAirplaneModeAsync(token, null).ConfigureAwait(false);
            if (cycle.WasCancelled || cycle.TimedOut) return cycle;
            if (!cycle.Success) return PhoneToolResult.Failed("فشلت دورة إعادة تسجيل الشبكة؛ لم يتم إعلان نجاح العملية. " + cycle.Output);

            var report = new StringBuilder();
            report.AppendLine("=== إعادة وضع الشبكة للوضع الافتراضي ===");
            report.AppendLine("• المفاتيح المُحذوفة:");
            foreach (var item in deleted) report.AppendLine("   - " + item);
            report.AppendLine("• الآن: الوضع الافتراضي التلقائي للمصنع ✅ (يسمح عادةً بـ4G حسب التغطية)");
            return PhoneToolResult.SuccessResult(report.ToString());
                    }
}

        // ==================================================================
        // إدارة APN
        // ==================================================================

        /// <summary>قراءة كل نقاط الوصول المكتوبة في الجوال مع تحديد المفعّل — النتيجة جدول عربي + قائمة للنافذة.</summary>
        public async Task<PhoneToolResult> ListApnsAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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
}

        /// <summary>تفعيل APN برقمه كافتراضي مع التحقق من النتيجة فعلياً.</summary>
        public async Task<PhoneToolResult> ActivateApnAsync(int id, CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
            {
            Say(output, "جارٍ تفعيل APN #" + id.ToString(CultureInfo.InvariantCulture) + " كافتراضي...");
            var update = await RunAdbAsync("shell content update --uri content://telephony/carriers/preferapn --bind apn_id:i:" +
                id.ToString(CultureInfo.InvariantCulture), 25000, token, null).ConfigureAwait(false);
            if (update.WasCancelled || update.TimedOut) return update;
            var activationWrite = update;
            var verified = await VerifyPreferredApnAsync(id, token).ConfigureAwait(false);
            if (verified != null && (verified.WasCancelled || verified.TimedOut)) return verified;
            if (!update.Success || LooksLikeCommandFailure(SafeOutput(update)) || verified == null || !verified.Success)
            {
                Say(output, "لم يثبت أمر update؛ تجربة إدراج سجل preferred APN بالطريقة البديلة...");
                var insert = await RunAdbAsync("shell content insert --uri content://telephony/carriers/preferapn --bind apn_id:i:" +
                    id.ToString(CultureInfo.InvariantCulture), 25000, token, null).ConfigureAwait(false);
                if (insert.WasCancelled || insert.TimedOut) return insert;
                activationWrite = insert;
                verified = await VerifyPreferredApnAsync(id, token).ConfigureAwait(false);
                if (verified != null && (verified.WasCancelled || verified.TimedOut)) return verified;
            }
            if (verified != null && verified.Success && activationWrite.Success && !LooksLikeCommandFailure(SafeOutput(activationWrite)))
            {
                var allApns = await RunAdbAsync("shell content query --uri content://telephony/carriers", 25000, token, null).ConfigureAwait(false);
                if (allApns.WasCancelled || allApns.TimedOut) return allApns;
                if (allApns.Success)
                {
                    var selected = ParseApnRows(SafeOutput(allApns), id).FirstOrDefault(r => r.Id == id && r.IsCurrent);
                    if (selected != null && !String.IsNullOrWhiteSpace(selected.Name) && !String.IsNullOrWhiteSpace(selected.Apn))
                        return PhoneToolResult.SuccessResult("تم تفعيل APN #" + id.ToString(CultureInfo.InvariantCulture) + " والتحقق من الاسم وAPN والمحدد الافتراضي ✅ — " + selected.Name + " (" + selected.Apn + ").");
                }
            }
            var verificationOutput = verified == null ? String.Empty : SafeOutput(verified);
            if (LooksLikePermissionDenial(SafeOutput(update)) || LooksLikePermissionDenial(SafeOutput(activationWrite)))
            {
                await OpenApnSettingsAsync(token).ConfigureAwait(false);
                return PhoneToolResult.Failed("رفض النظام تغيير APN المفعّل (WRITE_APN_SETTINGS محظور على هذا الجهاز).\n" +
                    "البديل: فُتحت شاشة APN في الجوال — اختر النقطة يدوياً.\n" + Truncate(SafeOutput(update), 300));
            }
            return PhoneToolResult.Failed("تعذر تفعيل APN #" + id.ToString(CultureInfo.InvariantCulture) + ".\n" + Truncate(SafeOutput(activationWrite), 400) +
                (String.IsNullOrWhiteSpace(verificationOutput) ? String.Empty : "\nنتيجة التحقق: " + Truncate(verificationOutput, 350)) +
                "\nالبديل: افتح شاشة APN من زر «فتح إعدادات APN» واختر النقطة يدوياً.");
                    }
}

        /// <summary>إضافة APN جديد أو تعديل موجود، مع تفعيل الجديد تلقائياً عند نجاح الإدراج.</summary>
        public async Task<PhoneToolResult> SaveApnAsync(PhoneApnEntry entry, CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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
                if (!update.Success || LooksLikeCommandFailure(updateText))
                    return PhoneToolResult.Failed("تعذر حفظ التعديلات.\n" + Truncate(updateText, 400));
                var verifyApn = await RunAdbAsync("shell content query --uri content://telephony/carriers --where _id=" + entry.Id.ToString(CultureInfo.InvariantCulture), 30000, token, null).ConfigureAwait(false);
                if (verifyApn.WasCancelled || verifyApn.TimedOut) return verifyApn;
                if (!verifyApn.Success)
                    return PhoneToolResult.Failed("تم إرسال التعديل لكن تعذرت قراءة APN للتحقق منه؛ لا يمكن إعلان النجاح. " + SafeOutput(verifyApn));
                var verified = ParseApnRows(SafeOutput(verifyApn), -1).FirstOrDefault(r => r.Id == entry.Id);
                if (verified == null || !String.Equals(verified.Name, entry.Name, StringComparison.Ordinal) ||
                    !String.Equals(verified.Apn, entry.Apn, StringComparison.Ordinal) ||
                    !String.Equals(verified.Type, String.IsNullOrWhiteSpace(entry.Type) ? "default" : entry.Type, StringComparison.Ordinal) ||
                    !String.Equals(verified.User, entry.User ?? String.Empty, StringComparison.Ordinal) ||
                    !String.Equals(verified.Password, entry.Password ?? String.Empty, StringComparison.Ordinal) ||
                    !String.Equals(verified.Mmsc, entry.Mmsc ?? String.Empty, StringComparison.Ordinal) ||
                    !String.Equals(verified.MmsProxy, entry.MmsProxy ?? String.Empty, StringComparison.Ordinal) ||
                    !String.Equals(verified.MmsPort, entry.MmsPort ?? String.Empty, StringComparison.Ordinal))
                    return PhoneToolResult.Failed("لم تطابق قيم APN المقروءة القيم المطلوبة بعد الحفظ؛ راجع صلاحيات ومحرر نقاط الوصول. " + SafeOutput(verifyApn));
                return PhoneToolResult.SuccessResult("تم حفظ تعديلات APN والتحقق من الاسم وAPN والنوع #" + entry.Id.ToString(CultureInfo.InvariantCulture) + " ✅ — " + entry.Name + " (" + entry.Apn + ")");
            }

            // إدراج جديد: MCC/MNC من الشريحة إن لم تُقرأ من النموذج.
            var mcc = entry.Mcc ?? String.Empty;
            var mnc = entry.Mnc ?? String.Empty;
            if (String.IsNullOrWhiteSpace(mcc) || String.IsNullOrWhiteSpace(mnc))
            {
                Say(output, "جارٍ قراءة رمز المشغّل (MCC/MNC) من الشريحة...");
                var sim = await RunAdbAsync("shell getprop gsm.sim.operator.numeric", 15000, token, null).ConfigureAwait(false);
                if (sim.WasCancelled || sim.TimedOut) return sim;
                var numerics = ParseOperatorNumerics(SafeOutput(sim));
                if (numerics.Count == 0)
                {
                    var current = await RunAdbAsync("shell getprop gsm.operator.numeric", 15000, token, null).ConfigureAwait(false);
                    if (current.WasCancelled || current.TimedOut) return current;
                    numerics = ParseOperatorNumerics(SafeOutput(current));
                }
                if (numerics.Count > 1)
                    return PhoneToolResult.Failed("اكتُشفت شريحتان برمزي مشغّل مختلفين (" + String.Join("، ", numerics) + "). لم تتم إضافة APN تلقائياً حتى لا يُربط بالشريحة الخطأ. أدخل MCC/MNC للشريحة المقصودة صراحةً ثم أعد المحاولة.");
                if (numerics.Count == 1)
                {
                    mcc = numerics[0].Substring(0, 3);
                    mnc = numerics[0].Substring(3);
                }
            }

            if ((!String.IsNullOrWhiteSpace(mcc) && !Regex.IsMatch(mcc, @"^\d{3}$")) ||
                (!String.IsNullOrWhiteSpace(mnc) && !Regex.IsMatch(mnc, @"^\d{2,3}$")) ||
                (String.IsNullOrWhiteSpace(mcc) != String.IsNullOrWhiteSpace(mnc)))
                return PhoneToolResult.Failed("رمز MCC يجب أن يتكون من 3 أرقام وMNC من رقمين أو ثلاثة، ويجب إدخالهما معاً.");

            Say(output, "جارٍ قراءة معرفات APN الحالية قبل الإدراج...");
            var before = await RunAdbAsync("shell content query --uri content://telephony/carriers", 30000, token, null).ConfigureAwait(false);
            if (before.WasCancelled || before.TimedOut) return before;
            if (!before.Success) return PhoneToolResult.Failed("تعذرت قراءة نقاط الوصول قبل الإدراج؛ لن تتم محاولة الإضافة دون لقطة تحقق. " + SafeOutput(before));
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
            if (!insert.Success || LooksLikeCommandFailure(insertText))
                return PhoneToolResult.Failed("تعذّر إدراج نقطة الوصول (APN) عبر ADB.\n" + Truncate(insertText, 300));

            Say(output, "جارٍ تحديد رقم النقطة الجديدة لتفعيلها...");
            var after = await RunAdbAsync("shell content query --uri content://telephony/carriers", 30000, token, null).ConfigureAwait(false);
            if (after.WasCancelled || after.TimedOut) return after;
            if (!after.Success) return PhoneToolResult.Failed("أُرسل أمر الإدراج لكن فشلت قراءة APN بعده؛ لم يتم تأكيد الإضافة أو تفعيلها. " + SafeOutput(after));
            var expectedType = String.IsNullOrWhiteSpace(entry.Type) ? "default" : entry.Type.Trim();
            var newRows = ParseApnRows(SafeOutput(after), -1).Where(r => !beforeIds.Contains(r.Id) &&
                ApnFieldsMatch(r, entry, expectedType, mcc, mnc)).ToList();
            var newIds = newRows.Select(r => r.Id).ToList();
            if (newIds.Count == 0)
                return PhoneToolResult.Failed("أُدرج APN لكن تعذّر تحديد رقمه والتحقق من تفعيله؛ لم تُعلن العملية نجاحاً. فعّله يدوياً من قائمة «تفعيل APN من القائمة»." +
                    (String.IsNullOrWhiteSpace(mcc) ? "\nتحذير: لم يُقرأ MCC/MNC من الشريحة؛ تأكد من القيم قبل الاستخدام." : String.Empty));

            var activate = await ActivateApnAsync(newIds[0], token, output).ConfigureAwait(false);
            if (activate.WasCancelled || activate.TimedOut) return activate;
            var activateText = activate.Success
                ? "وتم تفعيله كافتراضي ✅"
                : "تعذّر تفعيله تلقائياً — فعّله من قائمة «تفعيل APN من القائمة».\n" + activate.Output;
            if (!activate.Success)
                return PhoneToolResult.Failed("أُضيف APN لكن فشل التحقق من تفعيله كافتراضي. " + entry.Name + " (" + entry.Apn + ")" + Environment.NewLine + activateText);
            return PhoneToolResult.SuccessResult("تمت إضافة APN والتحقق من تفعيله كافتراضي: " + entry.Name + " (" + entry.Apn + ")" + Environment.NewLine + activateText);
                    }
}

        /// <summary>حذف نقطة وصول محددة من الجوال مع التحقق.</summary>
        public async Task<PhoneToolResult> DeleteApnAsync(int id, CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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
}

        /// <summary>استعادة APNs الافتراضية للمزود (نفس أمر «استعادة الافتراضي» في إعدادات الجوال).</summary>
        public async Task<PhoneToolResult> RestoreDefaultApnsAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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
            if (!restore.Success || !after.Success || count == 0)
                return PhoneToolResult.Failed("لم يتم تأكيد استعادة قائمة APN. العدد المقروء بعد العملية: " + count.ToString(CultureInfo.InvariantCulture) + Environment.NewLine +
                    "لا يُعلن النجاح عند فشل الأمر أو القراءة أو بقاء القائمة فارغة. " + Truncate(text + " " + afterText, 400));
            return PhoneToolResult.SuccessResult("تمت استعادة APNs الافتراضية للمزود والتحقق من وجود " + count.ToString(CultureInfo.InvariantCulture) + " نقطة وصول ✅");
                    }
}

        // ==================================================================
        // Wi-Fi
        // ==================================================================

        /// <summary>فحص Wi-Fi: الحالة، الشبكة المتصلة، الشبكات المحفوظة، والشبكات المحيطة.</summary>
        public async Task<PhoneToolResult> WifiDiagnoseAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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
}

        /// <summary>تبديل Wi-Fi: تشغيله إن كان متوقفاً أو إيقافه إن كان مفعّلاً، مع التحقق.</summary>
        public async Task<PhoneToolResult> ToggleWifiAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
            {
            var current = await RunAdbAsync("shell settings get global wifi_on", 15000, token, null).ConfigureAwait(false);
            if (current.WasCancelled || current.TimedOut) return current;
            var wasOn = IsOn(FirstSettingValue(current));
            Say(output, wasOn ? "جارٍ إيقاف Wi-Fi..." : "جارٍ تشغيل Wi-Fi...");
            var toggle = await RunAdbAsync(wasOn ? "shell svc wifi disable" : "shell svc wifi enable", 15000, token, null).ConfigureAwait(false);
            if (toggle.WasCancelled || toggle.TimedOut) return toggle;
            if (!toggle.Success || LooksLikeCommandFailure(SafeOutput(toggle)))
                return PhoneToolResult.Failed("فشل تبديل حالة Wi-Fi: " + Truncate(SafeOutput(toggle), 250));
            await Task.Delay(3000, token).ConfigureAwait(false);
            var readBack = await RunAdbAsync("shell settings get global wifi_on", 15000, token, null).ConfigureAwait(false);
            if (readBack.WasCancelled || readBack.TimedOut) return readBack;
            if (!readBack.Success || LooksLikeCommandFailure(SafeOutput(readBack)))
                return PhoneToolResult.Failed("تعذر التحقق من حالة Wi-Fi بعد التبديل.");
            var nowOn = IsOn(FirstSettingValue(readBack));
            if (nowOn == wasOn)
                return PhoneToolResult.Failed("لم تتغيّر حالة Wi-Fi — قد يتحكم الإعداد يدوياً من الجوال أو من وضع الطيران.");
            return PhoneToolResult.SuccessResult(
                (wasOn ? "تم إيقاف Wi-Fi." : "تم تشغيل Wi-Fi.") + Environment.NewLine +
                "الحالة الآن: " + (nowOn ? "مفعّل ✅" : "متوقف ✅"));
                    }
}

        /// <summary>نسيان كل شبكات Wi-Fi المحفوظة من الحاسوب (جزء من إعادة ضبط الشبكة).</summary>
        public async Task<PhoneToolResult> ForgetAllWifiAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
            {
            Say(output, "جارٍ قراءة شبكات Wi-Fi المحفوظة...");
            var networks = await RunAdbAsync("shell cmd wifi list-networks", 20000, token, null).ConfigureAwait(false);
            if (networks.WasCancelled || networks.TimedOut) return networks;
            var text = SafeOutput(networks);
            if (IsUnsupportedCommand(text))
                return PhoneToolResult.Failed("هذا الجهاز لا يدعم أمر إدارة شبكات Wi-Fi من الكمبيوتر (أندرويد أقدم). انسى الشبكات يدوياً من إعدادات Wi-Fi في الجوال.");
            if (!networks.Success || LooksLikeCommandFailure(text))
                return PhoneToolResult.Failed("تعذرت قراءة شبكات Wi-Fi المحفوظة: " + Truncate(text, 250));
            if (text.IndexOf("No networks", StringComparison.OrdinalIgnoreCase) >= 0)
                return PhoneToolResult.SuccessResult("لا توجد شبكات Wi-Fi محفوظة على الجهاز — لا شيء يُنسى ✅");

            var saved = ParseWifiNetworkIds(text);
            if (saved.Count == 0)
                return PhoneToolResult.Failed("لم يتمكن البرنامج من تحليل قائمة شبكات Wi-Fi المحفوظة: " + Truncate(text, 250));
            var forgotten = 0;
            foreach (var pair in saved)
            {
                Say(output, "جارٍ نسيان الشبكة #" + pair.Key + " " + pair.Value + "...");
                var forget = await RunAdbAsync("shell cmd wifi forget-network " + pair.Key.ToString(CultureInfo.InvariantCulture), 20000, token, null).ConfigureAwait(false);
                if (forget.WasCancelled || forget.TimedOut) return forget;
                var forgetText = SafeOutput(forget);
                if (forget.Success && !IsUnsupportedCommand(forgetText) && !LooksLikeCommandFailure(forgetText))
                    forgotten++;
            }
            if (forgotten < saved.Count)
                return PhoneToolResult.Failed("تم نسيان " + forgotten.ToString(CultureInfo.InvariantCulture) + " من " + saved.Count.ToString(CultureInfo.InvariantCulture) + " شبكة فقط — تعذر حذف بعض الشبكات.");
            var verify = await RunAdbAsync("shell cmd wifi list-networks", 20000, token, null).ConfigureAwait(false);
            if (verify.WasCancelled || verify.TimedOut) return verify;
            if (!verify.Success || LooksLikeCommandFailure(SafeOutput(verify)))
                return PhoneToolResult.Failed("تعذر التحقق من حذف شبكات Wi-Fi المحفوظة.");
            if (SafeOutput(verify).IndexOf("No networks", StringComparison.OrdinalIgnoreCase) < 0 && ParseWifiNetworkIds(SafeOutput(verify)).Count > 0)
                return PhoneToolResult.Failed("لا تزال هناك شبكات Wi-Fi محفوظة بعد أمر الحذف.");
            return PhoneToolResult.SuccessResult(
                "تم نسيان " + forgotten.ToString(CultureInfo.InvariantCulture) + " من " + saved.Count.ToString(CultureInfo.InvariantCulture) + " شبكة محفوظة ✅" + Environment.NewLine +
                "ملاحظة: ستحتاج لإعادة إدخال كلمات المرور عند الاتصال بالشبكات مرة أخرى.");
                    }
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
            using (BeginAdbOperation())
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
            if (!restore.Success || LooksLikeCommandFailure(restoreText))
                return PhoneToolResult.Failed("فشلت استعادة APNs؛ لم يتم إعلان نجاح إعادة ضبط الشبكة. " + Truncate(restoreText, 350));
            var restoredApns = await RunAdbAsync("shell content query --uri content://telephony/carriers", 30000, token, null).ConfigureAwait(false);
            if (restoredApns.WasCancelled || restoredApns.TimedOut) return restoredApns;
            var restoredApnRows = ParseApnRows(SafeOutput(restoredApns), -1);
            if (!restoredApns.Success || restoredApnRows.Count == 0)
                return PhoneToolResult.Failed("أُرسل أمر استعادة APNs لكن لم يتم تأكيد وجود نقاط وصول بعده. " + Truncate(SafeOutput(restoredApns), 350));
            report.AppendLine("• استعادة APNs إلى إعدادات المزود: تم التحقق من وجود " +
                restoredApnRows.Count.ToString(CultureInfo.InvariantCulture) + " نقطة وصول.");

            Say(output, "الخطوة 3: حذف إعدادات وضع الشبكة ليعود تلقائياً...");
            var modeList = await RunAdbAsync("shell settings list global", 15000, token, null).ConfigureAwait(false);
            if (modeList.WasCancelled || modeList.TimedOut) return modeList;
            if (!modeList.Success || LooksLikeCommandFailure(SafeOutput(modeList)))
                return PhoneToolResult.Failed("تعذرت قراءة إعدادات وضع الشبكة: " + Truncate(SafeOutput(modeList), 250));
            var modeKeys = ExtractModeKeys(SafeOutput(modeList));
            if (modeKeys.Count == 0)
                report.AppendLine("• وضع الشبكة: كان افتراضياً أصلاً — لا تغيير ✅");
            else
            {
                int deletedModes = 0;
                foreach (var key in modeKeys)
                {
                    var del = await RunAdbAsync("shell settings delete global " + key.Key, 15000, token, null).ConfigureAwait(false);
                    if (del.WasCancelled || del.TimedOut) return del;
                    if (del.Success && !LooksLikeCommandFailure(SafeOutput(del))) deletedModes++;
                }
                if (deletedModes < modeKeys.Count)
                    return PhoneToolResult.Failed("تعذر حذف بعض إعدادات وضع الشبكة (" + deletedModes.ToString(CultureInfo.InvariantCulture) + " من " + modeKeys.Count.ToString(CultureInfo.InvariantCulture) + ").");
                report.AppendLine("• وضع الشبكة: حُذفت " + deletedModes.ToString(CultureInfo.InvariantCulture) + " من " + modeKeys.Count.ToString(CultureInfo.InvariantCulture) + " إعدادات (" +
                    String.Join(", ", modeKeys.Select(k => k.Key)) + ").");
            }

            Say(output, "الخطوة 4: نسيان شبكات Wi-Fi المحفوظة...");
            var wifiResult = await ForgetAllWifiAsync(token, null).ConfigureAwait(false);
            if (wifiResult.WasCancelled || wifiResult.TimedOut) return wifiResult;
            if (!wifiResult.Success)
                return PhoneToolResult.Failed("تعذر إتمام خطوة نسيان شبكات Wi-Fi: " + wifiResult.Output.Split('\n')[0].Trim());
            report.AppendLine("• شبكات Wi-Fi: " + wifiResult.Output.Split('\n')[0].Trim());

            Say(output, "الخطوة 5: تفعيل بيانات الجوال...");
            var dataEnable = await RunAdbAsync("shell svc data enable", 15000, token, null).ConfigureAwait(false);
            if (dataEnable.WasCancelled || dataEnable.TimedOut) return dataEnable;
            if (!dataEnable.Success || LooksLikeCommandFailure(SafeOutput(dataEnable)))
                return PhoneToolResult.Failed("فشل تفعيل بيانات الجوال؛ لم يتم إعلان نجاح العملية. " + SafeOutput(dataEnable));
            var dataReadback = await RunAdbAsync("shell settings get global mobile_data", 10000, token, null).ConfigureAwait(false);
            if (dataReadback.WasCancelled || dataReadback.TimedOut) return dataReadback;
            var dataValue = FirstSettingValue(dataReadback);
            if (!dataReadback.Success || !(dataValue == "1" || String.Equals(dataValue, "true", StringComparison.OrdinalIgnoreCase)))
                return PhoneToolResult.Failed("لم يثبت تفعيل بيانات الجوال بعد الأمر. " + SafeOutput(dataReadback));
            report.AppendLine("• بيانات الجوال: تم التفعيل والتحقق الفعلي ✅");

            Say(output, "الخطوة 6: إعادة تسجيل الشبكة (دورة وضع الطيران)...");
            var cycle = await CycleAirplaneModeAsync(token, null).ConfigureAwait(false);
            if (cycle.WasCancelled || cycle.TimedOut) return cycle;
            if (!cycle.Success) return PhoneToolResult.Failed("فشلت دورة إعادة تسجيل الشبكة؛ لم يتم إعلان نجاح العملية. " + cycle.Output);
            report.AppendLine("• إعادة تسجيل الشبكة: " + (cycle.Success ? "تمت ✅" : "تعذّرت ❌"));

            Say(output, "الخطوة 7: قراءة الحالة بعد الإعادة...");
            var after = new NetworkSnapshot();
            var reread = await ReadNetworkSnapshotAsync(after, token).ConfigureAwait(false);
            if (reread != null && (reread.WasCancelled || reread.TimedOut)) return reread;
            if (reread != null)
                return PhoneToolResult.Failed("تعذرت قراءة الحالة النهائية؛ لا يمكن إعلان نجاح إعادة ضبط الشبكة. " + Truncate(SafeOutput(reread), 250));
            report.AppendLine("• بعد — وضع الطيران: " + (IsOn(after.Airplane) ? "مفعّل ❌" : "مغلق ✅") +
                " | بيانات الجوال: " + (IsOn(after.DataEnabled) ? "مفعّلة ✅" : "معطّلة ❌") +
                " | وضع الشبكة: " + DescribeModeKeys(after.ModeKeys) +
                " | APN المفعّل: " + (after.PreferId < 0 ? "لا يوجد" : after.PreferApn) +
                " | الشبكة: " + (String.IsNullOrWhiteSpace(after.Operator) ? "غير مسجّلة" : after.Operator));
            if (IsOn(after.Airplane) || !IsOn(after.DataEnabled))
                return PhoneToolResult.Failed("انتهت العملية لكن الحالة النهائية غير سليمة (وضع الطيران مفعّل أو البيانات معطّلة)." + Environment.NewLine + report.ToString());
            report.AppendLine("ملاحظات:");
            report.AppendLine("• أُعيد ضبط إعدادات الشبكة فقط — لم تُحذف أي تطبيقات أو ملفات أو حسابات.");
            report.AppendLine("• اقتران أجهزة Bluetooth لا يُعاد ضبطه عبر هذه الطريقة (يحتاج صلاحيات نظام).");
            report.AppendLine("• الخطوة التالية الموصى بها: «اختبار اتصال فعلي» للتأكد من وصول الإنترنت.");
            return PhoneToolResult.SuccessResult(report.ToString());
                    }
}

        /// <summary>إصلاح تلقائي كامل متدرّج: تشخيص → تطبيق الإصلاحات → اختبار → تقرير نهائي بالعربية.</summary>
        public async Task<PhoneToolResult> FullNetworkRepairAsync(CancellationToken token, Action<string> output)
        {
            using (BeginAdbOperation())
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

                // Step 2: turn airplane mode off, broadcast, then verify the setting.
                if (IsOn(snap.Airplane))
                {
                    Say(output, "الخطوة 2: إطفاء وضع الطيران...");
                    var put = await RunAdbAsync("shell settings put global airplane_mode_on 0", 15000, token, null).ConfigureAwait(false);
                    if (put.WasCancelled || put.TimedOut) return put;
                    if (!put.Success) return PhoneToolResult.Failed("فشلت الخطوة 2: كتابة إطفاء وضع الطيران. " + SafeOutput(put));
                    var bc = await RunAdbAsync("shell am broadcast -a android.intent.action.AIRPLANE_MODE --ez state false", 15000, token, null).ConfigureAwait(false);
                    if (bc.WasCancelled || bc.TimedOut) return bc;
                    if (!IsAirplaneBroadcastAccepted(bc)) return PhoneToolResult.Failed("فشلت الخطوة 2: لم يقبل أندرويد بث إطفاء وضع الطيران. " + SafeOutput(bc));
                    await Task.Delay(1500, token).ConfigureAwait(false);
                    var verify = await RunAdbAsync("shell settings get global airplane_mode_on", 10000, token, null).ConfigureAwait(false);
                    if (verify.WasCancelled || verify.TimedOut) return verify;
                    if (!verify.Success || FirstSettingValue(verify) != "0") return PhoneToolResult.Failed("فشلت الخطوة 2: لم يثبت أن وضع الطيران أصبح مغلقاً. " + SafeOutput(verify));
                    report.AppendLine("• الخطوة 2 — إطفاء وضع الطيران: تحقق منه فعلياً ✅");
                }
                else report.AppendLine("• الخطوة 2 — وضع الطيران: كان مغلقاً — تخطّي");

                // Step 3: enable mobile data and verify the actual setting.
                if (!IsOn(snap.DataEnabled))
                {
                    Say(output, "الخطوة 3: تفعيل بيانات الجوال...");
                    var data = await RunAdbAsync("shell svc data enable", 15000, token, null).ConfigureAwait(false);
                    if (data.WasCancelled || data.TimedOut) return data;
                    if (!data.Success) return PhoneToolResult.Failed("فشلت الخطوة 3: رفض الهاتف تفعيل بيانات الجوال. " + SafeOutput(data));
                    await Task.Delay(1200, token).ConfigureAwait(false);
                    var dataRead = await RunAdbAsync("shell settings get global mobile_data", 10000, token, null).ConfigureAwait(false);
                    if (dataRead.WasCancelled || dataRead.TimedOut) return dataRead;
                    var actualData = FirstSettingValue(dataRead);
                    if (!dataRead.Success || !(actualData == "1" || String.Equals(actualData, "true", StringComparison.OrdinalIgnoreCase)))
                        return PhoneToolResult.Failed("فشلت الخطوة 3: لم يثبت تفعيل بيانات الجوال بعد الأمر. " + SafeOutput(dataRead));
                    report.AppendLine("• الخطوة 3 — بيانات الجوال: تم التفعيل والتحقق الفعلي ✅");
                }
                else report.AppendLine("• الخطوة 3 — بيانات الجوال: كانت مفعّلة — تخطّي");

                // Step 4: replace incompatible network mode only when detected.
                var currentMode = snap.ModeKeys.Count > 0 ? DescribeModeKeys(snap.ModeKeys) : String.Empty;
                var noLte = snap.ModeKeys.Any(modeKey =>
                {
                    int modeNumber;
                    return Int32.TryParse(modeKey.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out modeNumber) &&
                        (modeNumber <= 7 || (modeNumber >= 13 && modeNumber <= 16));
                });
                if (noLte)
                {
                    Say(output, "الخطوة 4: وضع الشبكة يمنع 4G — ضبطه على تلقائي يسمح بـ4G...");
                    var cycleFix = await SetPreferredNetworkModeAsync(9, "تلقائي يسمح بـ4G", token, null).ConfigureAwait(false);
                    if (cycleFix.WasCancelled || cycleFix.TimedOut) return cycleFix;
                    if (!cycleFix.Success) return PhoneToolResult.Failed("فشلت الخطوة 4: لم يتم ضبط وضع الشبكة والتحقق منه. " + cycleFix.Output);
                    report.AppendLine("• الخطوة 4 — وضع الشبكة: كان " + currentMode + " → ضُبط وتحقق منه ✅");
                }
                else report.AppendLine("• الخطوة 4 — وضع الشبكة: " + (String.IsNullOrEmpty(currentMode) ? "افتراضي" : currentMode) + " — لا يحتاج تغييراً");

                // Step 5: restore APNs only if no preferred APN exists. Failure is explicit.
                if (snap.PreferId < 0)
                {
                    Say(output, "الخطوة 5: لا يوجد APN مفعّل — استعادة APNs الافتراضية...");
                    var restore = await RunAdbAsync("shell content delete --uri content://telephony/carriers/restore", 30000, token, null).ConfigureAwait(false);
                    if (restore.WasCancelled || restore.TimedOut) return restore;
                    if (!restore.Success || LooksLikeCommandFailure(SafeOutput(restore)))
                        return PhoneToolResult.Failed("فشلت الخطوة 5: تعذرت استعادة APNs؛ لا يمكن إعلان نجاح الإصلاح. " + SafeOutput(restore));
                    var apns = await RunAdbAsync("shell content query --uri content://telephony/carriers", 30000, token, null).ConfigureAwait(false);
                    if (apns.WasCancelled || apns.TimedOut) return apns;
                    if (!apns.Success || ParseApnRows(SafeOutput(apns), -1).Count == 0)
                        return PhoneToolResult.Failed("أُرسل أمر استعادة APNs لكن لم يتم تأكيد وجود نقاط وصول بعده. " + SafeOutput(apns));
                    report.AppendLine("• الخطوة 5 — استعادة APNs: تم التحقق من وجود نقاط الوصول ✅");
                }
                else report.AppendLine("• الخطوة 5 — APN المفعّل: " + snap.PreferApn + " — تخطّي");

                Say(output, "الخطوة 6: إعادة تسجيل الشبكة (دورة وضع الطيران)...");
                var cycle = await CycleAirplaneModeAsync(token, null).ConfigureAwait(false);
                if (cycle.WasCancelled || cycle.TimedOut) return cycle;
                if (!cycle.Success) return PhoneToolResult.Failed("فشلت الخطوة 6: تعذرت إعادة تسجيل الشبكة أو التحقق منها. " + cycle.Output);
                report.AppendLine("• الخطوة 6 — إعادة تسجيل الشبكة: تم التحقق منها ✅");
                await Task.Delay(3000, token).ConfigureAwait(false);

                Say(output, "الخطوة 7: اختبار اتصال فعلي (نبضات إنترنت)...");
                var test = await TestConnectivityAsync(token, null).ConfigureAwait(false);
                if (test.WasCancelled || test.TimedOut) return test;
                if (!test.Success) return PhoneToolResult.Failed("فشلت الخطوة 7: تعذر اختبار الاتصال. " + test.Output);
                var stats = Regex.Match(test.Output ?? String.Empty, @"وصلت (?<rx>\d+)");
                var rx = stats.Success ? Int32.Parse(stats.Groups["rx"].Value, CultureInfo.InvariantCulture) : -1;
                report.AppendLine("• الخطوة 7 — اختبار الإنترنت: " + (rx > 0 ? "وصلت " + rx.ToString(CultureInfo.InvariantCulture) + " نبضة ✅" :
                    rx == 0 ? "لا تصل نبضات ❌" : "نتيجة غير قابلة للتحقق ❌"));

                var after = new NetworkSnapshot();
                var reread = await ReadNetworkSnapshotAsync(after, token).ConfigureAwait(false);
                if (reread != null && (reread.WasCancelled || reread.TimedOut)) return reread;
                if (reread != null)
                    return PhoneToolResult.Failed(report + "\nتعذرت قراءة الحالة النهائية؛ لا يمكن إثبات نجاح الإصلاح: " + Truncate(SafeOutput(reread), 250));
                report.AppendLine("=== النتيجة النهائية ===");
                report.AppendLine("• الشبكة: " + (String.IsNullOrWhiteSpace(after.Operator) ? "غير مسجّلة" : after.Operator) +
                    " | تسجيل البيانات: " + DescribeServiceState(after.VoiceReg, after.DataReg) +
                    " | نوع البيانات: " + (String.IsNullOrWhiteSpace(after.DataNetworkType) ? "—" : ArabicNetworkWords(after.DataNetworkType)) +
                    " | APN: " + (after.PreferId < 0 ? "لا يوجد" : after.PreferApn));
                if (rx > 0 && after.DataReg == 0)
                {
                    report.AppendLine("الحكم: الإصلاح نجح — الاتصال بالإنترنت يعمل ✅");
                    return PhoneToolResult.SuccessResult(report.ToString());
                }
                if (after.DataReg != 0) report.AppendLine("الحكم: فشل الاتصال — الجهاز خارج نطاق خدمة البيانات أو غير مسجّل ❌");
                else report.AppendLine("الحكم: تم تطبيق الإعدادات لكن الإنترنت لم يُثبت؛ تحقق من التغطية وAPN واشتراك البيانات ❌");
                return PhoneToolResult.Failed(report.ToString());
            }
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
            if (!airplane.Success) return PhoneToolResult.Failed("تعذرت قراءة وضع الطيران؛ أُوقفت معالجة الشبكة قبل أي تغيير. " + SafeOutput(airplane));
            snap.Airplane = FirstSettingValue(airplane);
            if (!(snap.Airplane == "0" || snap.Airplane == "1" || String.Equals(snap.Airplane, "true", StringComparison.OrdinalIgnoreCase) || String.Equals(snap.Airplane, "false", StringComparison.OrdinalIgnoreCase)))
                return PhoneToolResult.Failed("أعاد الهاتف قيمة غير معروفة لوضع الطيران؛ لم تُنفّذ أي خطوة إصلاح.");

            var data = await RunAdbAsync("shell settings get global mobile_data", 15000, token, null).ConfigureAwait(false);
            if (data.WasCancelled || data.TimedOut) return data;
            if (!data.Success) return PhoneToolResult.Failed("تعذرت قراءة حالة بيانات الجوال؛ أُوقفت معالجة الشبكة قبل أي تغيير. " + SafeOutput(data));
            snap.DataEnabled = FirstSettingValue(data);
            if (!(snap.DataEnabled == "0" || snap.DataEnabled == "1" || String.Equals(snap.DataEnabled, "true", StringComparison.OrdinalIgnoreCase) || String.Equals(snap.DataEnabled, "false", StringComparison.OrdinalIgnoreCase)))
                return PhoneToolResult.Failed("أعاد الهاتف قيمة غير معروفة لبيانات الجوال؛ لم تُنفّذ أي خطوة إصلاح.");

            var wifi = await RunAdbAsync("shell settings get global wifi_on", 15000, token, null).ConfigureAwait(false);
            if (wifi.WasCancelled || wifi.TimedOut) return wifi;
            if (!wifi.Success) return PhoneToolResult.Failed("تعذرت قراءة حالة Wi-Fi؛ أُوقفت معالجة الشبكة قبل أي تغيير. " + SafeOutput(wifi));
            snap.WifiEnabled = FirstSettingValue(wifi);
            if (!(snap.WifiEnabled == "0" || snap.WifiEnabled == "1" || String.Equals(snap.WifiEnabled, "true", StringComparison.OrdinalIgnoreCase) || String.Equals(snap.WifiEnabled, "false", StringComparison.OrdinalIgnoreCase)))
                return PhoneToolResult.Failed("أعاد الهاتف قيمة غير معروفة لحالة Wi-Fi؛ لم تُنفّذ أي خطوة إصلاح.");

            var list = await RunAdbAsync("shell settings list global", 15000, token, null).ConfigureAwait(false);
            if (list.WasCancelled || list.TimedOut) return list;
            if (!list.Success) return PhoneToolResult.Failed("تعذرت قراءة إعدادات وضع الشبكة؛ لم تُنفّذ أي خطوة إصلاح. " + SafeOutput(list));
            snap.ModeKeys = ExtractModeKeys(SafeOutput(list));

            var registry = await RunAdbAsync("shell dumpsys telephony.registry", 30000, token, null).ConfigureAwait(false);
            if (registry.WasCancelled || registry.TimedOut) return registry;
            if (!registry.Success) return PhoneToolResult.Failed("تعذرت قراءة سجل تسجيل الشبكة؛ لم تُنفّذ أي خطوة إصلاح. " + SafeOutput(registry));
            var regText = SafeOutput(registry);
            if (String.IsNullOrWhiteSpace(regText)) return PhoneToolResult.Failed("أعاد سجل الشبكة مخرجات فارغة؛ لم تُنفّذ أي خطوة إصلاح.");
            snap.VoiceReg = ExtractServiceState(regText, true);
            snap.DataReg = ExtractServiceState(regText, false);
            snap.DataConn = ExtractInt(regText, "mDataConnectionState=");
            var rsrp = Regex.Match(regText, @"rsrp=(?<v>-?\d+)");
            if (rsrp.Success) snap.SignalRsrp = rsrp.Groups["v"].Value;

            var prefer = await RunAdbAsync("shell content query --uri content://telephony/carriers/preferapn", 25000, token, null).ConfigureAwait(false);
            if (prefer.WasCancelled || prefer.TimedOut) return prefer;
            var preferText = SafeOutput(prefer);
            var noPreferredApn = preferText.IndexOf("No result found", StringComparison.OrdinalIgnoreCase) >= 0;
            if (String.IsNullOrWhiteSpace(preferText) || (!prefer.Success && !noPreferredApn))
                return PhoneToolResult.Failed("تعذرت قراءة APN المفضّل؛ لا يمكن تنفيذ إصلاح موثوق دون معرفة نقطة الوصول الحالية. " + preferText);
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
        private static bool ApnFieldsMatch(PhoneApnEntry actual, PhoneApnEntry expected, string expectedType, string mcc, string mnc)
        {
            if (actual == null || expected == null) return false;
            Func<string, string> clean = value => String.IsNullOrWhiteSpace(value) || String.Equals(value.Trim(), "NULL", StringComparison.OrdinalIgnoreCase) ? String.Empty : value.Trim();
            if (!String.Equals(clean(actual.Name), clean(expected.Name), StringComparison.Ordinal) ||
                !String.Equals(clean(actual.Apn), clean(expected.Apn), StringComparison.Ordinal) ||
                !String.Equals(clean(actual.Type), clean(expectedType), StringComparison.Ordinal) ||
                !String.Equals(clean(actual.User), clean(expected.User), StringComparison.Ordinal) ||
                !String.Equals(clean(actual.Password), clean(expected.Password), StringComparison.Ordinal) ||
                !String.Equals(clean(actual.Mmsc), clean(expected.Mmsc), StringComparison.Ordinal) ||
                !String.Equals(clean(actual.MmsProxy), clean(expected.MmsProxy), StringComparison.Ordinal) ||
                !String.Equals(clean(actual.MmsPort), clean(expected.MmsPort), StringComparison.Ordinal)) return false;
            var wantedNumeric = clean(mcc) + clean(mnc);
            return wantedNumeric.Length == 0 || String.Equals(clean(actual.Numeric), wantedNumeric, StringComparison.Ordinal);
        }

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
            if (!match.Success) return String.Empty;
            var value = match.Groups["v"].Value.Trim();
            return String.Equals(value, "NULL", StringComparison.OrdinalIgnoreCase) ? String.Empty : value;
        }

        private static bool IsAirplaneBroadcastAccepted(PhoneToolResult result)
        {
            if (result == null || !result.Success) return false;
            var text = SafeOutput(result);
            if (LooksLikeCommandFailure(text)) return false;
            if (text.IndexOf("Broadcast completed:", StringComparison.OrdinalIgnoreCase) < 0) return false;
            return !Regex.IsMatch(text, @"(?i)\bresult\s*=\s*-1\b");
        }

        private static bool LooksLikeCommandFailure(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return false;
            var markers = new[] { "Permission Denial", "SecurityException", "Exception", "Error:", "Unknown command", "Unknown option", "not found", "Operation not permitted", "Permission denied" };
            return markers.Any(marker => text.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0) ||
                Regex.IsMatch(text, @"(?i)\bresult\s*=\s*-1\b");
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
                var hasLegacyNoLteMode = snap.ModeKeys.Any(modeKey =>
                {
                    int number;
                    return Int32.TryParse(modeKey.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number) &&
                        (number <= 7 || (number >= 13 && number <= 16));
                });
                if (hasLegacyNoLteMode)
                    steps.Add("⚠️ أحد إعدادات الشريحتين أو أكثر يفرض وضعاً لا يسمح بـ4G — اضغط «وضع تلقائي يسمح بـ4G».");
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
            if (prefer.WasCancelled || prefer.TimedOut) return prefer;
            if (!prefer.Success || LooksLikeCommandFailure(SafeOutput(prefer)))
                return PhoneToolResult.Failed("تعذرت قراءة APN الافتراضي للتحقق. " + SafeOutput(prefer));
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
