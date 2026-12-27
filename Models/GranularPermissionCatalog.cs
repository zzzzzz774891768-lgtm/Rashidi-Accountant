using System.Collections.Generic;
using System.Linq;

namespace Rashidi.Accountant.Windows.Models
{
    public sealed class PermissionDefinition
    {
        public string Key { get; private set; }
        public string LabelAr { get; private set; }
        public string GroupAr { get; private set; }
        public PermissionDefinition(string key, string labelAr, string groupAr) { Key = key; LabelAr = labelAr; GroupAr = groupAr; }
    }

    /// <summary>Exact 56-key permission catalog aligned with the Android V1.3.80 v18 source catalog.</summary>
    public static class GranularPermissionCatalog
    {
        public static readonly IList<PermissionDefinition> All = new List<PermissionDefinition>
        {
            new PermissionDefinition("view_sales", "عرض المبيعات", "المبيعات"),
            new PermissionDefinition("create_sales", "إنشاء فواتير بيع", "المبيعات"),
            new PermissionDefinition("edit_delete_sales", "حذف/تعديل فواتير بيع", "المبيعات"),
            new PermissionDefinition("view_purchases", "عرض المشتريات", "المشتريات"),
            new PermissionDefinition("create_purchases", "إنشاء فواتير شراء", "المشتريات"),
            new PermissionDefinition("edit_delete_purchases", "حذف/تعديل فواتير شراء", "المشتريات"),
            new PermissionDefinition("view_products", "عرض قسم المنتجات والمخزون", "المنتجات والمخازن"),
            new PermissionDefinition("manage_products", "إدارة المنتجات (إضافة/تعديل/حذف)", "المنتجات والمخازن"),
            new PermissionDefinition("stock_adjustment", "الجرد والتسوية المخزنية (تالف/زيادة)", "المنتجات والمخازن"),
            new PermissionDefinition("view_accounts", "عرض قسم الحسابات وأرصدة الأموال", "الحسابات والعملاء"),
            new PermissionDefinition("manage_accounts", "إدارة الحسابات (إضافة/تعديل/حذف)", "الحسابات والعملاء"),
            new PermissionDefinition("view_customers", "عرض قوائم عملاء الحساب", "الحسابات والعملاء"),
            new PermissionDefinition("manage_customers", "إضافة/تعديل/حذف العملاء", "الحسابات والعملاء"),
            new PermissionDefinition("view_suppliers", "عرض قوائم موردين الحساب", "الحسابات والعملاء"),
            new PermissionDefinition("manage_suppliers", "إضافة/تعديل/حذف الموردين", "الحسابات والعملاء"),
            new PermissionDefinition("view_statements", "عرض كشوفات حسابات العملاء والموردين", "الحسابات والعملاء"),
            new PermissionDefinition("add_payments", "إضافة دفعات للعملاء والموردين (قبض وصرف)", "الحسابات والعملاء"),
            new PermissionDefinition("export_share_pdf", "تصدير وإرسال ملفات PDF وكشوفات الحسابات", "الحسابات والعملاء"),
            new PermissionDefinition("view_daily_journal", "عرض دفتر اليومية", "اليومية والصناديق"),
            new PermissionDefinition("manage_daily_journal", "إضافة وتعديل وتسديد قيود دفتر اليومية", "اليومية والصناديق"),
            new PermissionDefinition("manage_expenses", "تسجيل وإدارة المصروفات التشغيلية", "اليومية والصناديق"),
            new PermissionDefinition("manage_cashboxes", "عرض الصناديق والبنوك والتحويل بينها", "اليومية والصناديق"),
            new PermissionDefinition("view_transactions", "عرض المعاملات اليومية", "اليومية والصناديق"),
            new PermissionDefinition("manage_service_orders", "إدارة طلبات البرمجة والصيانة ورموز الجوالات", "الخدمات الإضافية"),
            new PermissionDefinition("view_reports", "عرض التقارير المالية", "التقارير والإحصائيات"),
            new PermissionDefinition("view_statistics", "عرض الإحصائيات والمؤشرات المالية", "التقارير والإحصائيات"),
            new PermissionDefinition("view_capital_report", "عرض تقرير رأس المال والمركز المالي", "التقارير والإحصائيات"),
            new PermissionDefinition("view_report_profit", "إظهار الأرباح في التقارير", "التقارير والإحصائيات"),
            new PermissionDefinition("use_ai_assistant", "استخدام المساعد الذكي (AI)", "الذكاء الاصطناعي والإعدادات"),
            new PermissionDefinition("access_settings", "الدخول إلى الإعدادات العامة (المظهر والطباعة)", "الذكاء الاصطناعي والإعدادات"),
            new PermissionDefinition("view_annual_closing", "عرض الإغلاق السنوي وتفاصيل السنوات المغلقة", "الإغلاق السنوي والأرشيف السنوي"),
            new PermissionDefinition("perform_annual_closing", "تنفيذ إغلاق سنة مالية وترحيل الأرصدة", "الإغلاق السنوي والأرشيف السنوي"),
            new PermissionDefinition("view_annual_archive", "عرض وطباعة الأرشيف السنوي", "الإغلاق السنوي والأرشيف السنوي"),
            new PermissionDefinition("manage_wholesale_sales", "إنشاء وإدارة فواتير مبيعات الجملة", "المبيعات المتخصصة والمرتجعات"),
            new PermissionDefinition("manage_returns", "إنشاء وإدارة مرتجعات المبيعات والمشتريات", "المبيعات المتخصصة والمرتجعات"),
            new PermissionDefinition("view_daily_closing", "عرض سجل الإغلاقات اليومية", "الإغلاق اليومي"),
            new PermissionDefinition("manage_daily_closing", "إنشاء وتنفيذ وإدارة الإغلاق اليومي", "الإغلاق اليومي"),
            new PermissionDefinition("view_product_cost", "عرض سعر تكلفة الشراء وإجمالي التكلفة", "المنتجات والمخازن"),
            new PermissionDefinition("view_dashboard_profit", "عرض صافي الربح في الشاشة الرئيسية", "لوحة التحكم والملخص"),
            new PermissionDefinition("view_smart_recap", "عرض الملخص الذكي الأسبوعي والشهري", "لوحة التحكم والملخص"),
            new PermissionDefinition("manage_additional_balance", "إدارة الرصيد الإضافي في الإغلاق اليومي", "الإغلاق اليومي"),
            new PermissionDefinition("send_whatsapp", "إرسال الفواتير والكشوف والتنبيهات عبر واتساب", "التواصل والتنبيهات"),
            new PermissionDefinition("access_whatsapp_settings", "الدخول إلى إعدادات واتساب", "التواصل والتنبيهات"),
            new PermissionDefinition("edit_whatsapp_templates", "التحكم في كتابات وقوالب رسائل واتساب", "التواصل والتنبيهات"),
            new PermissionDefinition("view_notifications", "عرض قائمة الإشعارات والتنبيهات", "التواصل والتنبيهات"),
            new PermissionDefinition("manage_trash_archive", "الوصول إلى الأرشفة واستعادة المحذوفات", "النظام والنسخ الاحتياطي"),
            new PermissionDefinition("manage_backups", "تصدير واستيراد النسخ الاحتياطية JSON", "النظام والنسخ الاحتياطي"),
            new PermissionDefinition("view_daily_customers", "الدخول إلى العملاء اليوميين", "العملاء اليوميون"),
            new PermissionDefinition("add_daily_customers", "إضافة معاملات ودفعات العملاء اليوميين", "العملاء اليوميون"),
            new PermissionDefinition("edit_daily_customers", "تعديل معاملات ودفعات العملاء اليوميين", "العملاء اليوميون"),
            new PermissionDefinition("delete_daily_customers", "حذف معاملات ودفعات العملاء اليوميين", "العملاء اليوميون"),
            new PermissionDefinition("export_daily_customers_pdf", "تصدير ومشاركة كشوف العملاء اليوميين PDF", "العملاء اليوميون"),
            new PermissionDefinition("edit_invoice_prices", "تعديل أسعار البيع يدوياً داخل الفاتورة", "المبيعات"),
            new PermissionDefinition("apply_invoice_discount", "إضافة خصم على الفواتير", "المبيعات"),
            new PermissionDefinition("sell_below_cost", "السماح بالبيع بأقل من سعر التكلفة", "المبيعات"),
            new PermissionDefinition("change_invoice_number", "تعديل رقم الفاتورة يدوياً", "المبيعات"),
            new PermissionDefinition("edit_daily_closing", "تعديل الإغلاقات اليومية السابقة", "الإغلاق اليومي"),
            new PermissionDefinition("delete_daily_closing", "حذف أو أرشفة الإغلاقات اليومية", "الإغلاق اليومي")
        };

        public static Dictionary<string, bool> EmptyMap()
        {
            return All.ToDictionary(x => x.Key, x => false, System.StringComparer.Ordinal);
        }
        public static Dictionary<string, bool> Normalize(IDictionary<string, bool> source)
        {
            var result = EmptyMap();
            if (source != null) foreach (var pair in source) if (result.ContainsKey(pair.Key)) result[pair.Key] = pair.Value;
            return result;
        }
        public static Dictionary<string, bool> RolePreset(string role)
        {
            var p = EmptyMap();
            System.Action<string[]> grant = keys => { foreach (var key in keys) if (p.ContainsKey(key)) p[key] = true; };
            if (role == "كاشير") grant(new[] { "view_sales", "create_sales", "view_products", "view_accounts", "view_statements", "add_payments", "view_transactions", "manage_cashboxes" });
            else if (role == "محاسب") grant(new[] { "view_sales", "create_sales", "edit_delete_sales", "view_purchases", "create_purchases", "edit_delete_purchases", "view_products", "manage_products", "stock_adjustment", "view_accounts", "manage_accounts", "view_statements", "add_payments", "export_share_pdf", "view_daily_journal", "manage_daily_journal", "manage_expenses", "manage_cashboxes", "view_transactions", "view_reports", "view_statistics", "manage_daily_closing", "view_daily_closing", "manage_returns", "manage_wholesale_sales", "send_whatsapp", "view_notifications" });
            else if (role == "فني صيانة") grant(new[] { "manage_service_orders", "view_products", "view_notifications", "send_whatsapp" });
            return p;
        }
    }
}
