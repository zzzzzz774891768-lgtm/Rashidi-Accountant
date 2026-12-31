# إصلاح إعداد Firebase والتنبيه المنبثق للتاريخ — Part 12

## السبب الجذري
كان ملف `Configuration/source-google-services.json` موجوداً في مشروع ويندوز، ويحمل إعداد عميل Firebase المتطابق مع مشروع Android، لكن `Rashidi.Accountant.Windows.csproj` لم ينسخه إلى مجلد التشغيل. وكان `FirebaseConfig.Load()` يعتمد على متغير بيئة أو `firebase.local.json` فقط. أنشأ GitHub Actions الملف المحلي بعد البناء، لكن التشغيل المباشر من المصدر أو أي توزيع لا يحتوي الملف المولّد كان يعطّل Firebase ويعرض رسالة الإعداد غير المكتمل.

## الإصلاح
- يقرأ التطبيق المفتاح من متغير البيئة أو `firebase.local.json` عند وجودهما، ثم من `firebase.json`، ثم تلقائياً من `source-google-services.json`.
- يتحقق من تطابق Firebase `projectId` و`databaseUrl` بين ملفي الإعداد قبل الاتصال لمنع إرسال بيانات إلى مشروع مختلف.
- ينسخ ملف Google Services إلى `Configuration` بجانب EXE في Debug/Release، وبالتالي يصل مع المثبت وPortable ZIP.
- يستبدل خطوة CI التي كانت تولّد `firebase.local.json` بعد البناء بخطوة تحقق من الملفين وبيانات المشروع.
- يحذف نافذة التحذير المنبثقة التي كانت تظهر عند تاريخ نظام أقدم من 2026-12-01، من دون تغيير إعداد ساعة Windows أو بيانات المستخدم.

## ما الذي لم يُدّعَ
نجاح قراءة المفتاح والتحقق من تطابق المشروع ثابت من الملفات المرفقة. لم يتم إجراء تسجيل دخول فعلي أو قراءة/كتابة إلى Firebase في بيئة العمل هذه؛ ذلك يتطلب تشغيل Windows واتصال الشبكة، كما قد يتطلب مفتاح عميل غير مقيد بتطبيق Android فقط وتفعيل Email/Password في Firebase Authentication. لا يتضمن المشروع Service Account أو صلاحيات إدارية أو مفتاحاً سرياً.

## نتائج التحقق
- فحص Part 12 الخاص بـ Firebase ونافذة التاريخ: 17/17.
- جميع أدوات التحقق الإلزامية المسجلة في سير GitHub Actions: 25/25.
- `python -m compileall -q Scripts`: ناجح.
- تحليل ملفات XML الخاصة بالمشروع وApp.config وApp.xaml: ناجح.
- بقي بناء `.NET Framework 4.8 / x86` واختبار تسجيل دخول حقيقي إلى Firebase لاختبار Windows/GitHub Actions؛ أدوات MSBuild وC# وWPF غير متوفرة في بيئة التحرير الحالية.
