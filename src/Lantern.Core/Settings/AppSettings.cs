using Lantern.Core.Usage;

namespace Lantern.Core.Settings;

public sealed class AppSettings
{
    public bool DisableUpdateChecks { get; set; }

    /// <summary>
    /// Routes all clients through the controller to collect whole-network usage.
    /// Disabled by default so only devices with active rules or quotas are intercepted.
    /// </summary>
    public bool TrackAllDeviceUsage { get; set; }

    /// <summary>First day of the week for weekly usage and quotas (Egypt: Saturday).</summary>
    public DayOfWeek WeekStartsOn { get; set; } = DayOfWeek.Saturday;

    /// <summary>Day of the month (1-28) when the internet package renews and monthly usage restarts.</summary>
    public int MonthlyResetDay { get; set; } = 1;

    public DateTimeOffset? LastUpdateCheckUtc { get; set; }

    public Dictionary<string, DevicePreferences> Devices { get; init; } =
        new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, List<string>> BlockedDomains { get; init; } =
        new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, List<string>> AppliedDomainPresets { get; init; } =
        new(StringComparer.OrdinalIgnoreCase);
}

public sealed class DevicePreferences
{
    public string? Alias { get; set; }

    public string? LearnedHostName { get; set; }

    /// <summary>True only when a download speed cap was explicitly configured.</summary>
    public bool DownloadLimitEnabled { get; set; }

    /// <summary>True only when an upload speed cap was explicitly configured.</summary>
    public bool UploadLimitEnabled { get; set; }

    public int DownloadKiloBytesPerSecond { get; set; }

    public int UploadKiloBytesPerSecond { get; set; }

    public bool PauseInternet { get; set; }

    public string? LastKnownIp { get; set; }

    /// <summary>Data allowance per day in GB (download + upload). 0 means unlimited.</summary>
    public double DailyQuotaGb { get; set; }

    public double WeeklyQuotaGb { get; set; }

    public double MonthlyQuotaGb { get; set; }

    /// <summary>What happens when a quota is reached: cut the device off or slow it down.</summary>
    public QuotaAction QuotaAction { get; set; } = QuotaAction.Block;

    /// <summary>Speed in KB/s used when <see cref="QuotaAction"/> is Throttle.</summary>
    public int QuotaThrottleKiloBytesPerSecond { get; set; }

    public QuotaRule ToQuotaRule() =>
        new QuotaRule(
            UsageUnits.GbToBytes(DailyQuotaGb),
            UsageUnits.GbToBytes(WeeklyQuotaGb),
            UsageUnits.GbToBytes(MonthlyQuotaGb),
            QuotaAction,
            QuotaThrottleKiloBytesPerSecond).Normalize();
}
