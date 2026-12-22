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
            var text = NormalizeDateText(storedValue);
            if (text.Length == 0) return null;
            var datePart = text.Split(new[] { ' ', 'T' }, StringSplitOptions.RemoveEmptyEntries)[0];
            DateTime parsed;
            var formats = new[] { "yyyy-MM-dd", "yyyy-M-d", "yyyy/MM/dd", "yyyy/M/d", "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy" };
            if (DateTime.TryParseExact(datePart, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)) return parsed;
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)) return parsed;
            if (DateTime.TryParse(text, CultureInfo.GetCultureInfo("ar-YE"), DateTimeStyles.None, out parsed)) return parsed;
            return null;
        }

        private static string NormalizeDateText(string value)
        {
            var text = (value ?? String.Empty).Trim();
            var builder = new System.Text.StringBuilder(text.Length);
            foreach (var ch in text)
            {
                if (ch >= '\u0660' && ch <= '\u0669') builder.Append((char)('0' + ch - '\u0660'));
                else if (ch >= '\u06F0' && ch <= '\u06F9') builder.Append((char)('0' + ch - '\u06F0'));
                else if (ch == '/') builder.Append('-');
                else builder.Append(ch);
            }
            return builder.ToString();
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
