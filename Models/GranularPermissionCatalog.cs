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

    /// <summary>Exact 40-key permission catalog from Android V1.3.76.</summary>
    public static class GranularPermissionCatalog
    {
        public static readonly IList<PermissionDefinition> All = new List<PermissionDefinition>
        {
            new PermissionDefinition("view_sales", "عرض المبيعات", "المبيعات"),
            new PermissionDefinition("create_sales", "إنشاء فواتير بيع", "المبيعات"),
            new PermissionDefinition("edit_delete_sales", "تعديل وحذف فواتير البيع", "المبيعات"),
            new PermissionDefinition("view_purchases", "عرض المشتريات", "المشتريات"),
            new PermissionDefinition("create_purchases", "إنشاء فواتير شراء", "المشتريات"),
            new PermissionDefinition("edit_delete_purchases", "تعديل وحذف فواتير الشراء", "المشتريات"),
            new PermissionDefinition("view_products", "عرض المنتجات والمخزون", "المنتجات والمخازن"),
            new PermissionDefinition("manage_products", "إدارة المنتجات", "المنتجات والمخازن"),
            new PermissionDefinition("stock_adjustment", "الجرد والتسوية المخزنية", "المنتجات والمخازن"),
            new PermissionDefinition("view_accounts", "عرض الحسابات والعملاء والموردين", "الحسابات والعملاء"),
            new PermissionDefinition("manage_accounts", "إدارة الحسابات والعملاء والموردين", "الحسابات والعملاء"),
            new PermissionDefinition("view_statements", "عرض كشوف الحسابات", "الحسابات والعملاء"),
            new PermissionDefinition("add_payments", "إضافة دفعات قبض وصرف", "الحسابات والعملاء"),
            new PermissionDefinition("export_share_pdf", "تصدير وإرسال PDF", "الحسابات والعملاء"),
            new PermissionDefinition("view_daily_journal", "عرض دفتر اليومية", "اليومية والصناديق"),
            new PermissionDefinition("manage_daily_journal", "إدارة قيود اليومية", "اليومية والصناديق"),
            new PermissionDefinition("manage_expenses", "إدارة المصروفات", "اليومية والصناديق"),
            new PermissionDefinition("manage_cashboxes", "إدارة الصناديق والبنوك والتحويلات", "اليومية والصناديق"),
            new PermissionDefinition("view_transactions", "عرض المعاملات اليومية", "اليومية والصناديق"),
            new PermissionDefinition("manage_service_orders", "إدارة طلبات البرمجة والصيانة والطباعة", "الخدمات الإضافية"),
            new PermissionDefinition("view_reports", "عرض التقارير المالية", "التقارير والإحصائيات"),
            new PermissionDefinition("view_statistics", "عرض الإحصائيات", "التقارير والإحصائيات"),
            new PermissionDefinition("view_capital_report", "عرض رأس المال والمركز المالي", "التقارير والإحصائيات"),
            new PermissionDefinition("use_ai_assistant", "استخدام المساعد الذكي", "الذكاء الاصطناعي والإعدادات"),
            new PermissionDefinition("access_settings", "الدخول إلى الإعدادات العامة", "الذكاء الاصطناعي والإعدادات"),
            new PermissionDefinition("view_annual_closing", "عرض الإغلاق السنوي", "الإغلاق السنوي والأرشيف"),
            new PermissionDefinition("perform_annual_closing", "تنفيذ الإغلاق السنوي", "الإغلاق السنوي والأرشيف"),
            new PermissionDefinition("view_annual_archive", "عرض الأرشيف السنوي", "الإغلاق السنوي والأرشيف"),
            new PermissionDefinition("manage_wholesale_sales", "إدارة مبيعات الجملة", "المبيعات المتخصصة والمرتجعات"),
            new PermissionDefinition("manage_returns", "إدارة المرتجعات", "المبيعات المتخصصة والمرتجعات"),
            new PermissionDefinition("view_daily_closing", "عرض سجل الإغلاق اليومي", "الإغلاق اليومي"),
            new PermissionDefinition("manage_daily_closing", "إدارة الإغلاق اليومي", "الإغلاق اليومي"),
            new PermissionDefinition("view_product_cost", "عرض سعر التكلفة", "المنتجات والمخازن"),
            new PermissionDefinition("view_dashboard_profit", "عرض صافي الربح في الرئيسية", "لوحة التحكم والملخص"),
            new PermissionDefinition("view_smart_recap", "عرض الملخص الذكي", "لوحة التحكم والملخص"),
            new PermissionDefinition("manage_additional_balance", "إدارة الرصيد الإضافي للإغلاق", "الإغلاق اليومي"),
            new PermissionDefinition("send_whatsapp", "إرسال عبر واتساب", "التواصل والتنبيهات"),
            new PermissionDefinition("view_notifications", "عرض الإشعارات والتنبيهات", "التواصل والتنبيهات"),
            new PermissionDefinition("manage_trash_archive", "إدارة الأرشفة واستعادة المحذوفات", "النظام والنسخ الاحتياطي"),
            new PermissionDefinition("manage_backups", "إدارة النسخ الاحتياطية", "النظام والنسخ الاحتياطي")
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
