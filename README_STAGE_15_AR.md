# محاسب الراشدي Windows — Stage 15

## المحتويات

هذا أرشيف مصدر كامل للمشروع بعد إضافة الجزء السابع، ويتضمن:
- جميع تعديلات المراحل السابقة الموجودة في Stage 13.
- إصلاحات Stage 14 للإعدادات والقائمة الجانبية وترتيب الفواتير.
- إصلاحات البحث عن DashboardPanel، ومساحة Models في شاشة الفواتير، وAPI الخاص بـ TableRowGroup.
- عرض الأرصدة بعبارات «له / عليه» وإعادة تصميم كشف الحساب والتقارير.
- سكربتات التحقق وتقارير نتائجها.

## بناء Windows المطلوب

من Developer PowerShell أو بيئة Windows مجهزة بـ Visual Studio Build Tools:

```powershell
./Scripts/verify-source.ps1
python ./Scripts/verify-source.py
python ./Scripts/verify-stage15-financial-display-redesign.py
msbuild ./Rashidi.Accountant.Windows.sln /m /t:Rebuild /p:Configuration=Release /p:Platform=x86 /p:BuildProjectReferences=true /verbosity:minimal
```

كما يشغّل GitHub Actions مجموعة فحوص المصدر ثم `Rebuild` لمنصة Release x86. لا تعتبر هذه الحزمة مبنية فعليًا حتى تنجح تلك الخطوات على Windows.
