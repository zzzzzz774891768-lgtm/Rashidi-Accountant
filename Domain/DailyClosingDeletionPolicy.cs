using System;
using System.Globalization;

namespace Rashidi.Accountant.Windows.Domain
{
    /// <summary>Port of DailyClosingDeletionPolicy.kt; archiving is separate from permanent deletion.</summary>
    public static class DailyClosingDeletionPolicy
    {
        public const long GracePeriodMillis = 24L * 60L * 60L * 1000L;

        public static long? CreatedAtMillis(string date, string time)
        {
            var cleanDate = ServiceDailyInvoiceEngine.NormalizeDateStrict(date);
            DateTime day;
            if (cleanDate.Length != 10 || !DateTime.TryParseExact(cleanDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)) return null;
            TimeSpan clock;
            var cleanTime = MoneyMath.NormalizeNumericText(time).Trim();
            if (!TimeSpan.TryParseExact(cleanTime, new[] { @"hh\:mm\:ss", @"h\:mm\:ss", @"hh\:mm", @"h\:mm" }, CultureInfo.InvariantCulture, out clock) || clock < TimeSpan.Zero || clock >= TimeSpan.FromDays(1))
                return null;
            var local = DateTime.SpecifyKind(day.Date.Add(clock), DateTimeKind.Local);
            try { return new DateTimeOffset(local).ToUnixTimeMilliseconds(); }
            catch { return null; }
        }

        public static bool CanHardDelete(string date, string time, bool allowDeleteAfter24Hours, long? nowEpochMillis = null)
        {
            if (allowDeleteAfter24Hours) return true;
            var now = nowEpochMillis ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var createdAt = CreatedAtMillis(date, time);
            if (!createdAt.HasValue) return false; // Missing/corrupt time must never grant hard-delete eligibility. 
            var age = now - createdAt.Value;
            return age >= 0L && age <= GracePeriodMillis;
        }
    }
}
