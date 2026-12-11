# محاسب الراشدي — مصدر تطبيق Windows x86

هذا مشروع WPF يستهدف `.NET Framework 4.8` و`C# 7.3` و`PlatformTarget=x86` و`Prefer32Bit=false`.

## حالة الحزمة

هذه الحزمة هي **تسليم مصدر للمرحلة الأولى** ضمن تنفيذ متدرج لمواصفات التطبيق. تتضمن الشاشات ومحركات المصدر التي نُقلت حتى الآن، لكنها ليست نسخة إنتاجية مثبتة البناء، ولا تحقق جميع البنود الـ525. اقرأ `STAGE_01_REPORT_AR.md` و`PARITY_STATUS_AR.md` قبل البناء أو الاستخدام.

## الفحص

من جذر المشروع شغّل:

```bash
python Scripts/verify-source.py
python Scripts/verify-delivery-stage1.py
```

هذه فحوص بنيوية وليست بديلاً عن مترجم C# أو MSBuild.

## البناء على Windows

المتطلبات: Visual Studio Build Tools مع WPF و.NET Framework 4.8 Developer Pack، وNuGet، وInno Setup.

```powershell
nuget restore .\Rashidi.Accountant.Windows.sln -PackagesDirectory .\packages -NonInteractive
msbuild .\Rashidi.Accountant.Windows.sln /m /t:Rebuild /p:Configuration=Release /p:Platform=x86 /verbosity:minimal
ISCC.exe .\Installer\Rashidi-Accountant.iss
```

لم يتم تنفيذ هذه الأوامر في بيئة إنشاء الحزمة الحالية لأنها لا تحتوي أدوات بناء .NET/WPF/Windows. لا تعتبر وجود سكربت المثبت دليلاً على إنتاج Installer صالح.

## مخرجات البناء المتوقعة

- ملفات البرنامج: `bin\Release\x86`
- ملفات التوزيع: `artifacts` وفق إعدادات Workflow وInno Setup.

## Windows 7 SP1

الهدف x86 و.NET Framework 4.8. التوافق النهائي مع Windows 7 SP1 يتطلب تحديثات النظام و.NET Framework المناسبة واختباراً فعلياً على جهاز/آلة افتراضية Windows 7 SP1 x86؛ لم يجر هذا الاختبار هنا.
