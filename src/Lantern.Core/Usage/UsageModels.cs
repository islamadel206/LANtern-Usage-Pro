using System.Globalization;

namespace Lantern.Core.Usage;

public enum UsagePeriod
{
    Today,
    Week,
    Month,
}

public enum QuotaAction
{
    /// <summary>Cut the device's internet completely once a quota is reached.</summary>
    Block = 0,

    /// <summary>Keep the device online but slow it down once a quota is reached.</summary>
    Throttle = 1,
}

public enum QuotaState
{
    Within,
    Blocked,
    Throttled,
}

public static class UsageUnits
{
    /// <summary>
    /// Internet providers in Egypt (and most router counters) treat 1 GB as 1024 MB,
    /// so quotas are measured the same way to match the bill.
    /// </summary>
    public const long BytesPerGb = 1_073_741_824L;

    public static long GbToBytes(double gigabytes)
    {
        if (double.IsNaN(gigabytes) || double.IsInfinity(gigabytes) || gigabytes <= 0)
        {
            return 0;
        }

        var bytes = gigabytes * BytesPerGb;
        return bytes >= long.MaxValue / 2D ? long.MaxValue / 2 : (long)bytes;
    }

    public static double BytesToGb(long bytes) => bytes <= 0 ? 0 : bytes / (double)BytesPerGb;

    public static string Format(long bytes)
    {
        var value = Math.Max(0, bytes);
        return value switch
        {
            >= 1L << 40 => string.Create(CultureInfo.InvariantCulture, $"{value / (double)(1L << 40):0.00} TB"),
            >= 1L << 30 => string.Create(CultureInfo.InvariantCulture, $"{value / (double)(1L << 30):0.00} GB"),
            >= 1L << 20 => string.Create(CultureInfo.InvariantCulture, $"{value / (double)(1L << 20):0.0} MB"),
            >= 1L << 10 => string.Create(CultureInfo.InvariantCulture, $"{value / (double)(1L << 10):0} KB"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{value} B"),
        };
    }
}

/// <summary>
/// Per-device data allowance. A value of zero means "no limit" for that period.
/// Download and upload are counted together, which is how ISP packages count.
/// </summary>
public sealed record QuotaRule(
    long DailyBytes = 0,
    long WeeklyBytes = 0,
    long MonthlyBytes = 0,
    QuotaAction Action = QuotaAction.Block,
    int ThrottleKiloBytesPerSecond = 0)
{
    public static QuotaRule None { get; } = new();

    public bool HasLimit => DailyBytes > 0 || WeeklyBytes > 0 || MonthlyBytes > 0;

    public QuotaRule Normalize() =>
        this with
        {
            DailyBytes = Math.Max(0, DailyBytes),
            WeeklyBytes = Math.Max(0, WeeklyBytes),
            MonthlyBytes = Math.Max(0, MonthlyBytes),
            Action = Enum.IsDefined(Action) ? Action : QuotaAction.Block,
            ThrottleKiloBytesPerSecond = Math.Max(0, ThrottleKiloBytesPerSecond),
        };

    public long LimitFor(UsagePeriod period) =>
        period switch
        {
            UsagePeriod.Today => DailyBytes,
            UsagePeriod.Week => WeeklyBytes,
            UsagePeriod.Month => MonthlyBytes,
            _ => 0,
        };
}

/// <summary>What the traffic path must currently do with a device because of its quota.</summary>
public sealed record QuotaEnforcement(
    QuotaState State,
    UsagePeriod? Period = null,
    int ThrottleKiloBytesPerSecond = 0)
{
    public static QuotaEnforcement WithinQuota { get; } = new(QuotaState.Within);

    public bool IsExceeded => State != QuotaState.Within;
}

public readonly record struct UsageTotals(long DownloadBytes, long UploadBytes)
{
    public long TotalBytes => DownloadBytes + UploadBytes;

    public static UsageTotals operator +(UsageTotals left, UsageTotals right) =>
        new(left.DownloadBytes + right.DownloadBytes, left.UploadBytes + right.UploadBytes);
}

public readonly record struct DailyUsage(DateOnly Date, long DownloadBytes, long UploadBytes)
{
    public long TotalBytes => DownloadBytes + UploadBytes;
}

/// <summary>Everything the UI needs to show one device's quota status.</summary>
public sealed record QuotaProgress(
    UsageTotals Today,
    UsageTotals Week,
    UsageTotals Month,
    QuotaRule Quota,
    QuotaEnforcement Enforcement);

/// <summary>
/// Defines when a "day", "week" and "month" start. Egyptian weeks start on Saturday and
/// internet packages usually renew on a fixed day of the month, so both are configurable.
/// </summary>
public sealed record UsageCalendar(
    DayOfWeek WeekStartsOn = DayOfWeek.Saturday,
    int MonthlyResetDay = 1)
{
    public int ResetDay => Math.Clamp(MonthlyResetDay, 1, 28);

    public DateOnly WeekStart(DateOnly day)
    {
        var offset = (((int)day.DayOfWeek - (int)WeekStartsOn) + 7) % 7;
        return day.AddDays(-offset);
    }

    public DateOnly MonthStart(DateOnly day)
    {
        if (day.Day >= ResetDay)
        {
            return new DateOnly(day.Year, day.Month, ResetDay);
        }

        var previous = day.AddMonths(-1);
        return new DateOnly(previous.Year, previous.Month, ResetDay);
    }

    public (DateOnly Start, DateOnly End) Range(UsagePeriod period, DateOnly today) =>
        period switch
        {
            UsagePeriod.Today => (today, today),
            UsagePeriod.Week => (WeekStart(today), today),
            UsagePeriod.Month => (MonthStart(today), today),
            _ => throw new ArgumentOutOfRangeException(nameof(period)),
        };

    public (DateOnly Start, DateOnly End) PreviousWeek(DateOnly today)
    {
        var start = WeekStart(today).AddDays(-7);
        return (start, start.AddDays(6));
    }

    public (DateOnly Start, DateOnly End) PreviousMonth(DateOnly today)
    {
        var currentStart = MonthStart(today);
        var end = currentStart.AddDays(-1);
        return (MonthStart(end), end);
    }
}

public sealed class UsageSnapshot
{
    public int Version { get; set; } = 1;

    public Dictionary<string, List<UsageDayEntry>> Devices { get; init; } =
        new(StringComparer.OrdinalIgnoreCase);
}

public sealed class UsageDayEntry
{
    public string Date { get; set; } = string.Empty;

    public long DownloadBytes { get; set; }

    public long UploadBytes { get; set; }
}
