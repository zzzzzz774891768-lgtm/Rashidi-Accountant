using System;
using System.Globalization;
using System.Windows.Controls;

namespace Rashidi.Accountant.Windows.Services
{
    /// <summary>
    /// أدوات موحّدة لاختيار التاريخ من التقويم بدل كتابته يدوياً.
    /// كل الحقول التاريخية في التطبيق تُخزَّن بصيغة yyyy-MM-dd ثابتة.
    /// </summary>
    public static class DatePickerHelper
    {
        /// <summary>يحوّل نص تاريخ مخزَّن إلى تاريخ مختار، أو null إذا كان النص غير صالح.</summary>
        public static DateTime? Parse(string storedValue)
        {
            if (String.IsNullOrWhiteSpace(storedValue)) return null;
            var text = storedValue.Trim();
            DateTime parsed;
            if (DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)) return parsed;
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)) return parsed;
            if (DateTime.TryParse(text, CultureInfo.GetCultureInfo("ar-YE"), DateTimeStyles.None, out parsed)) return parsed;
            return null;
        }

        /// <summary>النص المخزَّن للتاريخ المختار، أو فراغ عند عدم الاختيار.</summary>
        public static string ToStoredText(DatePicker picker)
        {
            return picker == null || picker.SelectedDate == null
                ? String.Empty
                : picker.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        /// <summary>ملصق عربي مقروء للتاريخ المختار، للاستخدام في الفواتير والتقارير.</summary>
        public static string ToDisplayText(DatePicker picker)
        {
            if (picker == null || picker.SelectedDate == null) return "بدون تاريخ";
            return picker.SelectedDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }
}
