# تقرير البند الرابع وإصلاح فاحص التقارير

## ملخص التنفيذ

- تمت مراجعة مرجع أندرويد 1.3.80 في `AllRepositories.kt`، الدالة `executeBatchStockAdjustment`، وفي `OperationsAndDailyScreens.kt`، الشاشة `StockAuditSubViewScreen`.
- تمت إضافة الجرد الجماعي داخل نافذة التسوية الموجودة: اختيار مخزن، اختيار عدة أصناف، زيادة أو عجز، تعديل كميات السطور، وإعادة إضافة الصنف لزيادة كميته في السطر نفسه.
- لا تُقبل الأصناف المركبة أو الصنف المكرر كسطر مستقل. يتم التحقق من صلاحية الكمية والتكلفة والمخزن، ومن توفر الرصيد عند العجز، قبل إنشاء أي تغيير.
- تتم إعادة حساب متوسط التكلفة المرجح، وتُنشأ حركة مخزون وتسوية مستقلة لكل صنف، وترتبط جميعها بمعاملة محاسبية إجمالية واحدة متوازنة، وتُحفظ التغييرات معاً في دفعة واحدة.
- الزيادة: مدين المخزون `ACC-ASSET-INV` ودائن الإيرادات الأخرى `ACC-REV-OTHER`.
- العجز: مدين خسائر عجز المخزون `ACC-EXP-INVADJ` ودائن المخزون `ACC-ASSET-INV`.
- يتم تحديث سجل الإغلاق اليومي ضمن نفس عملية الحفظ عند وجود إغلاق نشط لليوم.
- لا تظهر تكلفة الأصناف أو إجمالي الأثر لمن لا يملك صلاحية عرض تكلفة المنتج. تكلفة العجز تُحدد من محرك التكلفة، ولا يمكن تعديلها يدوياً من الجدول.
- لم تتم إضافة أي ملف مصدر جديد؛ لذلك لم يحتج ملف `Rashidi.Accountant.Windows.csproj` إلى تعديل، وتبقى ملفات المصدر الحالية مدرجة صراحةً فيه.

## إصلاح فشل GitHub Actions #188

في `Domain/ReportsEngine.cs` داخل تقرير رأس المال والمركز المالي:

- حُسب المتغير `periodProfit` بواسطة `EstimateNetProfit(...)`.
- أضيف صف مستقل بالنص `صافي ربح الفترة (إيضاح مستقل)`.
- تتضمن الملاحظة النص `لا يضاف مرة ثانية`.
- بقيت معادلات الأصول والالتزامات وصافي المركز المالي ومقاييس التقرير دون إضافة ربح الفترة إليها؛ الصف إيضاح فقط لتجنب الاحتساب المزدوج.

النتيجة النهائية: `python3 Scripts/verify-reports-stage3.py` — **50/50**.

## نتائج التحقق

- جميع سكربتات `Scripts/verify-*.py` وعددها 38 شُغّلت قبل التعديل وبعده.
- خط الأساس قبل هذا العمل: 27 ناجحاً، 11 إخفاقاً.
- بعد الإصلاحات النهائية: 28 ناجحاً، 10 إخفاقات قديمة موثقة أدناه؛ لم يبقَ إخفاق تقرير رأس المال، كما عولج فحص التمرير الذي كشفه `verify-stage12-visual-design.py` أثناء التطوير.
- `verify-products-stage4.py`: نجاح 122/122.
- `verify-part4-android-functional-parity.py`: نجاح 35/35.
- `verify-stage17-product-cost-quantity-android-v1377.py`: نجاح 21/21.
- `verify-stage12-visual-design.py`: نجاح 135/135.
- `verify-stage15-financial-display-redesign.py`: نجاح 37/37.
- `verify-source.py`: نجاح التحقق البنيوي وتغطية ملفات C# وXAML في ملف المشروع.
- `python3 -m compileall -q Scripts`: نجاح.
- فُحصت ملفات XAML وعددها 37 وملف المشروع XML: نجاح.

## الإخفاقات السابقة التي ما زالت قائمة

هذه الإخفاقات ظهرت في نسخة خط الأساس قبل التعديلات، ولم ينشئها البند الرابع:

1. `verify-android-product-schema-parity.py`: ملف التوافق المفقود `Docs/ANDROID_PRODUCT_WHOLESALEPRICE_COMPATIBILITY.patch`.
2. `verify-part2-p1.py`: الملف `Services/PhoneProgrammingService.cs` غير موجود في المدخل.
3. `verify-part3-p2.py`: الملف `Services/DeviceToolsService.cs` غير موجود في المسار الذي يتطلبه الفاحص.
4. `verify-part5-comprehensive.py`: يعتمد على `Services/PhoneProgrammingService.cs` المفقود.
5. `verify-repair-regressions.py`: يعتمد على `Services/PhoneProgrammingService.cs` المفقود.
6. `verify-phase20-parity.py`: فحص تصفية أرصدة الإشعارات المحسوبة مع الفواتير المحذوفة والترحيل السنوي.
7. `verify-phase22-performance.py`: الفاحص يشترط إدراج فاحص المرحلة 22 في سير عمل CI.
8. `verify-phase25-parity-fixes.py`: فحص تجهيز مفتاح Firebase والتحقق من SHA-256 في CI.
9. `verify-stage18-settings-permissions-navigation.py`: خمسة فحوص تخص تطابق تصنيفات الإعدادات والصلاحيات وبوابات الدخول.
10. `verify-stage19-text-pdf.py`: يشترط تشغيل فاحص المرحلة 19 في CI قبل الاستعادة والبناء.

## حدود التحقق

لم يُنفّذ بناء WPF فعلياً في هذه البيئة؛ أدوات MSBuild وC# compiler و.NET SDK غير متاحة هنا. إعدادات المشروع المستهدفة ما زالت `.NET Framework 4.8` و`C# 7.3` و`x86` و`Prefer32Bit=false`. يلزم تنفيذ بناء Release x86 على بيئة Windows للتأكد من تجميع C# وBAML والتشغيل الفعلي، بما في ذلك اختبار الذاكرة على Windows 7.
