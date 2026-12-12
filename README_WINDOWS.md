# محاسب الراشدي — مشروع Windows x86

## النسخة

هذه حزمة مصدر المرحلة 12 (Stage 12) المبنية على Stage 11، وتشمل إعادة تصميم عامة للواجهة، وتوحيد الأنماط في `App.xaml`، وتحسين التمرير في الشاشات والجداول والنوافذ الطويلة، مع الحفاظ على وظائف المراحل السابقة.

التقرير التفصيلي: `STAGE_12_VISUAL_DESIGN_REPORT_AR.md`.
نتائج الاختبارات: `QA_STAGE_12_RESULT.txt` و`QA_STAGE_12_ALL_RESULTS.txt`.

## المتطلبات التقنية

- .NET Framework 4.8
- WPF
- C# 7.3
- x86 (`PlatformTarget=x86`, `Prefer32Bit=false`)
- Visual Studio Build Tools مع WPF و.NET Framework 4.8 Developer Pack
- NuGet وInno Setup لإنشاء المثبت

## فحوص المصدر

من مجلد المشروع:

```powershell
python .\Scripts\verify-source.py
python .\Scripts\verify-stage12-visual-design.py
```

ويشغّل GitHub Actions فحوص المراحل السابقة والمرحلة 12 قبل استعادة الحزم والبناء.

## البناء الفعلي على Windows

```powershell
nuget restore .\Rashidi.Accountant.Windows.sln -PackagesDirectory .\packages -NonInteractive
msbuild .\Rashidi.Accountant.Windows.sln /m /t:Rebuild /p:Configuration=Release /p:Platform=x86 /p:BuildProjectReferences=true /verbosity:minimal
```

بعد نجاح البناء، يتحقق Workflow من وجود ملف EXE ومكتبة SQLite x86 وإعداد Firebase، ثم ينشئ المثبت والنسخة المحمولة.

## حالة التحقق

اجتازت جميع فحوصات المصدر وXAML والموارد والتخطيط الساكنة. لم يتم تنفيذ MSBuild الفعلي في بيئة الإنشاء الحالية لعدم توفر أدوات Windows/.NET/WPF؛ لذلك يجب مراجعة نجاح Windows CI قبل اعتماد النسخة أو توزيعها. كما لم يُختبر سلوك الطباعة الفعلية أو Windows 7 SP1 في هذه المرحلة.

## Stage 13 — Android-style PDF line and typography parity

All user-facing PDF outputs now share a portrait A4 renderer with larger Arabic text, weighted RTL columns, full black horizontal/vertical grid rules, golden repeated table headers, alternating rows, highlighted totals, pagination and a final-page summary panel. The preview uses the same portrait page geometry and remains before PDF save/print.

See `STAGE_13_PDF_ANDROID_PARITY_REPORT_AR.md`, `QA_STAGE_13_RESULT.txt` and `QA_STAGE_13_ALL_RESULTS.txt`. The new `Scripts/verify-stage13-pdf-android-parity.py` is executed by the Windows build workflow before NuGet restore/build.
