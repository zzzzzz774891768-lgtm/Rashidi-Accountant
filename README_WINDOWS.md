# محاسب الراشدي — مشروع Windows x86

هذا مستودع مصدر لتطبيق WPF/C# يستهدف **.NET Framework 4.8** و**x86**، ومهيأ لبناء مثبت Windows ونسخة Portable عبر GitHub Actions. يعتمد إعدادات Firebase من مشروع Android المرفق، ويحتفظ بمسارات بيانات الغرفة الفعلية بدلاً من إنشاء عقد موازية.

> **تنبيه حالة الإصدار:** هذه النسخة تطويرية جزئية، وليست بديلاً محاسبياً مكتملاً أو مطابقاً 100% لتطبيق Android. تم نقل أجزاء من تسجيل الدخول والمزامنة والفواتير والسندات والجرد ودفتر اليومية، لكن محركات الحسابات والتقارير والإقفالات السنوية والإدارة والواجهات والطباعة لم تكتمل. لا تستخدمها لإدارة حسابات إنتاجية قبل اجتياز الاختبارات الموضحة في `PARITY_STATUS_AR.md`.

## 1. أنظمة التشغيل والمتطلبات

- الهدف: `.NET Framework 4.8` و`PlatformTarget=x86` و`LangVersion=7.3`.
- يدعم شرط .NET Framework 4.8 أنظمة Windows 7 SP1 وWindows 8.1 وWindows 10 وWindows 11 بحسب تحديثات ومتطلبات النظام. **Windows 8.0 غير متوافق مع .NET Framework 4.8**؛ لا يمكن تحقيق الشرطين معاً. إذا كان Windows 8.0 ضرورياً فيلزم تغيير Target Framework إلى إصدار أقدم، وهذا خارج مواصفة هذه الحزمة.
- يستطيع ملف x86 العمل على Windows 32-bit و64-bit (WOW64)، لكن لم يتم إجراء اختبار فعلي على جميع الإصدارات أو أجهزة RAM 2 GB.
- يفعل `App.xaml.cs` بروتوكولات TLS 1.2 و1.1 و1.0 قبل بدء التطبيق. قد تتطلب أجهزة Windows 7 SP1 تحديثات نظام وشهادات جذر حتى تعمل اتصالات HTTPS الحديثة.
- يلزم وجود .NET Framework 4.8؛ يتحقق Inno Setup من قيمة Release في سجل النظام ويعرض رسالة عربية عند غيابه، مع توضيح متطلبات Windows 7 SP1 وعدم دعم Windows 8.0.
- لم يتم قياس استهلاك RAM، ولا توجد ضمانة بأقل من 80 MB؛ يتغير الاستهلاك وفق حجم البيانات وWPF وSQLite.

## 2. بنية المستودع

عند فك الأرشيف تظهر ملفات المشروع مباشرة في الجذر:

- `.github/workflows/build-windows.yml`
- `Rashidi.Accountant.Windows.sln`
- `Rashidi.Accountant.Windows.csproj`
- `App.xaml` و`App.xaml.cs`
- `Views/` بما فيها `Views/Pages/` للصفحات المستقلة، و`Domain/`, `Infrastructure/`, `Services/`, `Models/`, `Configuration/`
- `Installer/`, `Scripts/`

تمت إزالة `DataGrid` العام من `MainWindow`، ويستخدم المحتوى `ContentControl` لاستضافة صفحة القسم. صفحة التقارير والإعدادات تحتوي عناصر التنقل المطلوبة، لكن جميع محركاتها وصفحاتها التفصيلية ليست مكتملة بعد؛ راجع جدول الفجوات في `PARITY_STATUS_AR.md`. قفل PIN محلي يعتمد SHA-256 مع قفل مؤقت بعد خمس محاولات، وليس بديلاً عن تشفير قاعدة البيانات أو نظام التشغيل.

يسجل ملف `.csproj` ملفات C# وXAML صراحةً؛ المشروع قديم النمط ولا يعتمد على الإدراج الضمني للملفات. شغّل `Scripts/verify-source.ps1` على Windows PowerShell 7 أو شغّل `python Scripts/verify-source.py` لفحص البنية باستخدام Python 3.

## 3. رفع المشروع إلى GitHub

1. أنشئ مستودعاً جديداً على GitHub.
2. فك الأرشيف وارفع **محتوياته مباشرةً** إلى جذر المستودع، مع تضمين المجلد المخفي `.github`.
3. لا ترفع مجلدات `bin/` أو `obj/` أو `packages/`؛ سيستعيد GitHub Actions الحزم من NuGet.
4. ادفع الملفات إلى `main` أو `master`، أو شغّل Workflow يدوياً من تبويب Actions.

## 4. بناء EXE وPortable ZIP

يعمل Workflow عند `push` إلى `main`/`master`، وعند الوسوم `v*`، وعند `workflow_dispatch`. يستخدم `windows-latest` وNuGet وMSBuild لإعادة بناء Release x86، ثم Inno Setup لإنشاء:

- `Rashidi-Accountant-Setup-x86.exe`
- `Rashidi-Accountant-Portable-x86.zip`

يُرفع Artifact لمدة يوم واحد كقناة تنزيل مؤقتة، ثم ينشر الملفان إلى GitHub Releases في كل بناء ناجح. على push عادي ينشئ وسم Release مثل `build-123`، وعلى tag يستخدم الوسم الفعلي.

لإنشاء إصدار معنْون:

```bash
git tag v0.1.0
git push origin v0.1.0
```

**لم يتم إنتاج EXE داخل بيئة العمل الحالية**؛ فهي Linux ولا تتوفر فيها MSBuild/WPF/.NET Framework/ Inno Setup. نجاح البناء الفعلي ينتظر تشغيل Workflow على Windows runner.

## 5. البناء المحلي على Windows

ثبّت Visual Studio Build Tools مع WPF و.NET Framework 4.8 Developer Pack، وNuGet، وInno Setup 6، ثم افتح PowerShell من جذر المشروع:

```powershell
nuget restore .\Rashidi.Accountant.Windows.sln -PackagesDirectory .\packages -NonInteractive
msbuild .\Rashidi.Accountant.Windows.sln /m /t:Rebuild /p:Configuration=Release /p:Platform=x86 /verbosity:minimal
ISCC.exe .\Installer\Rashidi-Accountant.iss
```

ملفات البناء تحت `bin\Release` والمثبت تحت `artifacts`.

## 6. Firebase

إعدادات التطبيق مأخوذة من `app/google-services.json` للمشروع الأصلي، والملفات المحفوظة في `Configuration/` للمراجعة:

- Project ID: `accountant-al-rashidi`
- Realtime Database: `https://accountant-al-rashidi-default-rtdb.firebaseio.com`
- Project Number: `982812185150`

المفتاح الموجود في `firebase.json` هو مفتاح تطبيق عميل؛ لا يغني عن قواعد أمان Firebase ولا يجب جعل Realtime Database عامة. لم يتم اختبار هذه النسخة بقواعد Firebase الحية أو بحساب مالك/مستخدم فرعي؛ اختبرها في غرفة تجريبية أولاً.

مسارات البيانات مأخوذة من `FirebasePathsAndServices.kt`: `store`, `meta`, `roomWipeMeta`, `deleted_items`, `accounts`, `products`, `warehouses`, `invoices`, `transactions`, `stockMovements`, `stockAdjustments`, `dailyJournalEntries`, `dailyRepaymentSchedules`, `dailyClosings`, `serviceOrders`, `printingCopyRecordsV31`, `quotations`, `users`, `devices`, `auditLogs`، إضافة إلى `rashidi_user_directory`, `invitation_codes` و`rashidi_deleted_rooms_guard`. الإقفال السنوي في `store.annualClosings`.

المجموعات المستقلة `vouchers` و`journalEntries` و`expenses` و`services` ليست عقود السحب المحاسبية الأساسية في المرجع المفحوص. يستخدم Android `transactions` للسندات والقيود، و`dailyJournalEntries` لسجل اليومية، و`serviceOrders` للصيانة والخدمات. عقد `notificationsV16` الإضافي يُقرأ اختيارياً للمالك؛ لا يظهر ضمن `CloudRoomPullResult` الأساسي.

## 7. الوظائف المنقولة والقيود

الوظائف المتاحة جزئياً تشمل Firebase Auth، إنشاء المالك برمز دعوة مع ETag، كاش SQLite وoutbox، مزامنة دورية كل 30 ثانية، ترحيل بعض فواتير البيع والشراء ومرتجع البيع، عروض الأسعار، إنشاء الحسابات، سندات متوازنة، تسوية جرد مخزني، ملاحظات دفتر اليومية، أرشفة/حذف الإقفال اليومي ضمن السياسة، نسخ JSON احتياطي/استعادة، Wipe للمالك، حذف الحساب النهائي، وطرد جهاز عن بُعد.

القيود المعروفة المهمة:

- `saveInvoice` في نسخة Android المرجعية المفحوصة يقبل `sale` و`purchase` و`sale_return`؛ لا يقبل `purchase_return` في مسار الحفظ العام الذي تم نقله.
- محرك `DoubleEntryAndBalanceEngine.kt` و`AnnualClosingEngine.kt` و`SmartRecapEngine.kt` لم تُترجم كامل دوالها وتفرعاتها واختباراتها. توجد دوال حساب/تقدير جزئية فقط.
- محرك إنشاء الإقفال اليومي الكامل، والإقفال السنوي وترحيل الأرصدة والأرشيف، وإدارة المستخدمين الفرعيين والصلاحيات التفصيلية، وخدمات الصيانة الكاملة غير مكتملة في Windows.
- بعض صفحات السجلات التي لا تملك عملية حفظ Windows مكافئة تبقى للعرض فقط؛ لا يُسمح بتحرير JSON عشوائياً لمعاملات محاسبية مترابطة.
- الطباعة الحالية عامة عبر WPF `PrintDialog`، وليست قوالب فاتورة وكشف حساب A4 أو إيصالات حرارية 58/80mm مطابقة للأندرويد. حفظ PDF يعتمد على طابعة PDF المثبتة في Windows.
- المزامنة دورية وليست بثاً لحظياً؛ لا توجد ضمانة التحديث الفوري بين الهاتف والكمبيوتر.
- لا يوجد اختبار تكافؤ آلي لمخرجات Kotlin/C# أو اختبار Firebase Rules أو اختبار أداء/ذاكرة أو اختبار تشغيل Windows 7/8.1/10/11 في هذه البيئة.

راجع `PARITY_STATUS_AR.md` للتفصيل. لا تعتبر نجاح الفحص الساكن بديلاً عن MSBuild أو اختبارات تكامل Firebase والقبول المحاسبي.


## 8. تحديثات واجهة سطح المكتب ومراجعة الحسابات

تتضمن نسخة المصدر الحالية التغييرات التالية فوق الأساس السابق:

- إصلاح تعارض الاسم `CS0136` في `EnsureDefaultStructures()` بتسمية متغير الغرفة الجزئية `defaultWarehouse`.
- ضبط النافذة إلى Maximized وبحد أدنى 960×600، مع سبعة تبويبات علوية: الرئيسية، الحسابات، الفواتير، الإحصائيات اليومية، التسوية الجردية، البرمجة والصيانة، والطباعة والتصوير.
- فصل لوحة الإحصائيات عن الرئيسية؛ تحتوي لوحة الرئيسية سبع بطاقات وصول وظيفية ولا تعرض بطاقات مؤشرات أو تحصيلات.
- إبقاء القائمة الجانبية منزلقة فوق المحتوى بدلاً من حجز عمود دائم، وإضافة شريط المزامنة الأحمر مع زر إعادة المحاولة.
- تجميع رأس المال والسحوبات في مجموعة تصفية واحدة ضمن الفئات التسع، مع استمرار تخزين كل حساب بنوعه المحاسبي الأصلي.
- توسيع نموذج إنشاء/تعديل الحساب ليشمل الكود والهاتف وسقف الائتمان ومدة الاستحقاق ونوع المصروف والملاحظات. الرصيد الافتتاحي الجديد يُحفظ مع قيد مزدوج متوازن مقابل `ACC-CAP-RETAINED` ضمن دفعة ذرية؛ ويُمنع تعديل الرصيد التاريخي من محرر البيانات.
- إضافة شاشة كشف حساب تفصيلية، وسند قبض/صرف، وطباعة عامة A4، ورابط مشاركة واتساب، ونافذة قيد مزدوج يدوي تتحقق من توازن المدين والدائن قبل حفظه في `transactions`.
- إضافة الملفات الجديدة إلى `Page` و`Compile` الصريحين في ملف المشروع.

**الوظائف التي ما زالت ناقصة وليست مكتملة:** التقارير الـ18 بمحركاتها وأعمدتها المحاسبية الكاملة، صفحات الإعدادات الـ15، إدارة الفئات المخصصة، أرشفة/حذف الحسابات بسياسات Android، دورة أوامر الصيانة والطباعة (إضافة/تعديل وربط الإيراد بالصندوق)، واجهة AI كاملة بمزودي Gemini/OpenRouter/Groq، قفل PIN الفعلي، اكتمال الإقفال اليومي والسنوي وأرشيف السنوات، التغطية الكاملة لصلاحيات المستخدمين الفرعيين، وقوالب الفواتير وكشوف الحساب PDF/حراري 58/80mm. تظهر وحدتا الصيانة والطباعة في هذه النسخة كسجلات للعرض حيث لا يتوفر محرك حفظ مكتمل، ولا تدّعي الواجهة إتمام ذلك.

## 9. الفحوص المتاحة وحدودها

شُغّل `python Scripts/verify-source.py` بنجاح بعد التحديث، وشمل 33 ملف C# و14 ملف XAML: صحة XML، تغطية ملفات `Compile` و`Page`، فحص أسماء XAML ومعالجات الأحداث، توازن الأقواس النصي، إعدادات Firebase ومسارات SQLite، الانحدارات المعروفة، والتحقق الساكن من لوحة الرئيسية والقيد المزدوج ومحرر الحساب.

لم يُشغّل `Scripts/verify-source.ps1` لأن PowerShell غير متوفر في بيئة البناء الحالية. ولم تتوفر أدوات MSBuild أو `dotnet` أو `csc` أو `mcs` أو Mono أو WPF أو Inno Setup، لذلك لم يُنفذ Compile/Rebuild، ولم يُنتج ملف EXE. كما لم يجر اختبار Windows 7 SP1 x86 أو اتصال Firebase حي أو اختبار كل معادلات الحسابات بمقارنة مرجعية بين Kotlin وC#.

**الحكم:** المصدر مُحدّث واجتاز الفحص البنيوي المتاح، لكنه لا يحقق 100% من نطاق المطابقة ولا يجوز وصفه بأنه جاهز إنتاجياً قبل استكمال الوحدات الناقصة وتشغيل البناء والاختبارات الفعلية على Windows وFirebase.
