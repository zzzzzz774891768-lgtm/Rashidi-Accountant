# محاسب الراشدي — Windows x86

المشروع WPF المستهدف لـ .NET Framework 4.8 / C# 7.3 / x86.

## مرجع المقارنة

Android V1.3.77: `Docs/ANDROID_V1.3.77_PARITY_MANIFEST.json`.

## الفحوصات

شغّل من PowerShell على Windows:

```powershell
./Scripts/verify-source.ps1
Get-ChildItem .\Scripts -Filter 'verify-*.py' -File | Sort-Object Name | ForEach-Object { python $_.FullName; if ($LASTEXITCODE -ne 0) { throw $_.Name } }
python -m compileall -q .\Scripts
nuget restore .\Rashidi.Accountant.Windows.sln -PackagesDirectory .\packages -NonInteractive
msbuild .\Rashidi.Accountant.Windows.sln /m /t:Rebuild /p:Configuration=Release /p:Platform=x86 /p:BuildProjectReferences=true /verbosity:minimal
```

GitHub Actions ينفذ الخطوات نفسها ثم يفحص ملف EXE وSQLite، ويبني المثبت والحزمة المحمولة.

## نتائج البيئة الحالية

اجتازت 20 سكربت Python و981 assertion وفحوص XML/XAML/JSON/YAML. لم تتوفر أدوات PowerShell/MSBuild/.NET في مضيف Linux، لذلك لا توجد شهادة بناء Release x86 فعلية. كما أن فروق الأرشيف المركزي والمحادثة واتصال مزودي AI وأتمتة WhatsApp وRaster PDF موثقة في `FINAL_STATUS_AR.md`.

## أحدث دفعة — Part 11

تتضمن هذه الدفعة إصلاح استعادة النسخ الاحتياطية عند عدم تفعيل PIN، تأكيدين منفصلين قبل الدمج، معاينة PDF بالتمرير المستمر وتكبير ابتدائي 110%، ومعالجة تاريخ التقرير عند فساد ساعة النظام، وإعادة توحيد ألوان الواجهة والإعدادات مع Android. راجع `RESTORE_PREVIEW_ANDROID_STYLE_REPAIR_AR.md` و`QA_FINAL/RESTORE_PREVIEW_THEME_FINAL_RESULTS.txt` للنتائج والحدود.

## إعداد Firebase تلقائياً

يتضمن مجلد `Configuration` ملف `firebase.json` لمعرّف المشروع ورابط قاعدة البيانات، وملف `source-google-services.json` المأخوذ من إعداد Android للمشروع نفسه. يقرأ Windows مفتاح تطبيق Firebase تلقائياً من الملف الثاني، ويتحقق من أن `projectId` ورابط Realtime Database متطابقان قبل الاتصال؛ لذلك لا يتطلب التشغيل المعتاد إضافة متغير بيئة أو إنشاء `firebase.local.json`. تبقى إمكانية تجاوز المفتاح بمتغير `RASHIDI_FIREBASE_API_KEY` أو الملف المحلي متاحة للنشر الخاص.

المفتاح المضمّن هو مفتاح عميل Firebase المستخدم أصلاً في تطبيق Android، وليس Service Account أو مفتاحاً خاصاً لإدارة المشروع. حماية البيانات تعتمد على Firebase Authentication وقواعد Realtime Database الصحيحة. إذا كان المفتاح مقيداً في Google Cloud ليعمل مع تطبيق Android فقط، فيلزم إنشاء مفتاح عميل منفصل للمشروع يسمح بتطبيق Windows وبتقييد واجهات Firebase الضرورية.

تم إلغاء نافذة التنبيه المنبثقة الخاصة بتاريخ ساعة Windows؛ لا يقوم التطبيق بتغيير ساعة النظام تلقائياً. عند كون ساعة الجهاز خاطئة، يجب تصحيحها حتى لا تُنشأ حركات جديدة بتاريخ محلي غير صحيح.
