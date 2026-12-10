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
            DateTime day;
            if (!DateTime.TryParseExact((date ?? "").Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)) return null;
            TimeSpan clock;
            if (!TimeSpan.TryParseExact((time ?? "").Trim(), "hh\\:mm", CultureInfo.InvariantCulture, out clock)) clock = TimeSpan.Zero;
            var local = DateTime.SpecifyKind(day.Date.Add(clock), DateTimeKind.Local);
            try { return new DateTimeOffset(local).ToUnixTimeMilliseconds(); }
            catch { return null; }
        }

        public static bool CanHardDelete(string date, string time, bool allowDeleteAfter24Hours, long? nowEpochMillis = null)
        {
            if (allowDeleteAfter24Hours) return true;
            var now = nowEpochMillis ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var createdAt = CreatedAtMillis(date, time);
            if (!createdAt.HasValue)
            {
                DateTime recorded;
                if (!DateTime.TryParseExact((date ?? "").Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out recorded)) return false;
                return recorded.Date == DateTime.Today;
            }
            var age = now - createdAt.Value;
            return age >= 0L && age <= GracePeriodMillis;
        }
    }
}
