using System.Collections.Concurrent;
using Lantern.Core.Usage;

namespace Lantern.Core.Control;

[Flags]
public enum InterceptionTargets
{
    None = 0,
    Client = 1,
    Gateway = 2,
}

public sealed class TrafficPolicy
{
    private readonly ConcurrentDictionary<string, DeviceLimiters> rules =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string[]> blockedDomains =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, QuotaThrottle> quotaThrottles =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<double>? clockSeconds;
    private int trackAllDeviceUsage = 1;

    public TrafficPolicy(
        Func<double>? clockSeconds = null,
        UsageTracker? usage = null,
        bool trackAllDeviceUsage = false)
    {
        this.clockSeconds = clockSeconds;
        this.trackAllDeviceUsage = trackAllDeviceUsage ? 1 : 0;
        Usage = usage ?? new UsageTracker();
    }

    /// <summary>
    /// When enabled, intercept every client so its traffic can be included in
    /// usage totals. When disabled, only devices with active controls are intercepted.
    /// </summary>
    public bool TrackAllDeviceUsage
    {
        get => Volatile.Read(ref trackAllDeviceUsage) != 0;
        set => Volatile.Write(ref trackAllDeviceUsage, value ? 1 : 0);
    }

    /// <summary>Per-device usage history and data quotas.</summary>
    public UsageTracker Usage { get; }

    public void SetQuota(string macAddress, QuotaRule rule)
    {
        var key = NormalizeMac(macAddress);
        Usage.SetQuota(key, rule);
        quotaThrottles.TryRemove(key, out _);
    }

    public QuotaRule GetQuota(string macAddress) => Usage.GetQuota(NormalizeMac(macAddress));

    public QuotaEnforcement GetQuotaEnforcement(string macAddress) =>
        Usage.GetEnforcement(NormalizeMac(macAddress));

    /// <summary>True when the device used up its allowance and must be cut off.</summary>
    public bool IsQuotaBlocked(string macAddress) =>
        GetQuotaEnforcement(macAddress).State == QuotaState.Blocked;

    public void SetRule(string macAddress, TrafficRule rule)
    {
        var normalized = rule.Normalize();
        var key = NormalizeMac(macAddress);
        if (!normalized.PauseInternet &&
            normalized.DownloadKiloBytesPerSecond == 0 &&
            normalized.UploadKiloBytesPerSecond == 0)
        {
            rules.TryRemove(key, out _);
            return;
        }

        rules[key] = new DeviceLimiters(
            normalized,
            new TokenBucket(normalized.DownloadKiloBytesPerSecond * 1_000D, clockSeconds),
            new TokenBucket(normalized.UploadKiloBytesPerSecond * 1_000D, clockSeconds));
    }

    public TrafficRule GetRule(string macAddress) =>
        rules.TryGetValue(NormalizeMac(macAddress), out var limiters)
            ? limiters.Rule
            : new TrafficRule(false, 0, 0);

    public bool RequiresInterception(string macAddress)
    {
        return GetInterceptionTargets(macAddress) != InterceptionTargets.None;
    }

    public InterceptionTargets GetInterceptionTargets(string macAddress)
    {
        var key = NormalizeMac(macAddress);
        const InterceptionTargets both = InterceptionTargets.Client | InterceptionTargets.Gateway;

        if (TrackAllDeviceUsage)
        {
            return both;
        }

        // Only redirect directions that require enforcement. A download-only
        // cap must not pull uploads through this computer, and vice versa.
        // Pauses and combined data quotas need both directions.
        var rule = GetRule(key);
        if (rule.PauseInternet || Usage.GetQuota(key).HasLimit)
        {
            return both;
        }

        var targets = InterceptionTargets.None;
        if (rule.UploadKiloBytesPerSecond > 0 ||
            (blockedDomains.TryGetValue(key, out var domains) && domains.Length > 0))
        {
            targets |= InterceptionTargets.Client;
        }

        if (rule.DownloadKiloBytesPerSecond > 0)
        {
            targets |= InterceptionTargets.Gateway;
        }

        return targets;
    }

    public void RemoveRule(string macAddress) => rules.TryRemove(NormalizeMac(macAddress), out _);

    public void SetBlockedDomains(string macAddress, IEnumerable<string> domains)
    {
        ArgumentNullException.ThrowIfNull(domains);
        var macKey = NormalizeMac(macAddress);
        var normalized = domains
            .Select(domain => TryNormalizeDomain(domain, out var value) ? value : null)
            .Where(domain => domain is not null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalized.Length == 0)
        {
            blockedDomains.TryRemove(macKey, out _);
            return;
        }

        blockedDomains[macKey] = normalized;
    }

    public IReadOnlyList<string> GetBlockedDomains(string macAddress) =>
        blockedDomains.TryGetValue(NormalizeMac(macAddress), out var domains)
            ? domains
            : [];

    public bool ShouldBlockDomain(string macAddress, string domain)
    {
        if (!TryNormalizeDomain(domain, out var normalized) ||
            !blockedDomains.TryGetValue(NormalizeMac(macAddress), out var domains))
        {
            return false;
        }

        return domains.Any(blocked =>
            normalized.Equals(blocked, StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith($".{blocked}", StringComparison.OrdinalIgnoreCase));
    }

    public bool ShouldForward(string macAddress, TrafficDirection direction, int byteCount)
    {
        var key = NormalizeMac(macAddress);
        var quota = Usage.GetEnforcement(key);
        if (quota.State == QuotaState.Blocked)
        {
            return false;
        }

        if (rules.TryGetValue(key, out var limiters))
        {
            if (limiters.Rule.PauseInternet)
            {
                return false;
            }

            var withinRule = direction == TrafficDirection.Download
                ? limiters.Download.TryConsume(byteCount)
                : limiters.Upload.TryConsume(byteCount);
            if (!withinRule)
            {
                return false;
            }
        }

        if (quota.State != QuotaState.Throttled)
        {
            return true;
        }

        var throttle = GetQuotaThrottle(key, quota.ThrottleKiloBytesPerSecond);
        return direction == TrafficDirection.Download
            ? throttle.Download.TryConsume(byteCount)
            : throttle.Upload.TryConsume(byteCount);
    }

    /// <summary>
    /// Enforces only the data quota (block or throttle), not per-device speed rules.
    /// Used when speed limits are paced elsewhere, so a quota can never be bypassed.
    /// </summary>
    public bool ShouldForwardUnderQuota(
        string macAddress,
        TrafficDirection direction,
        int byteCount)
    {
        var key = NormalizeMac(macAddress);
        var quota = Usage.GetEnforcement(key);
        switch (quota.State)
        {
            case QuotaState.Blocked:
                return false;
            case QuotaState.Throttled:
                var throttle = GetQuotaThrottle(key, quota.ThrottleKiloBytesPerSecond);
                return direction == TrafficDirection.Download
                    ? throttle.Download.TryConsume(byteCount)
                    : throttle.Upload.TryConsume(byteCount);
            default:
                return true;
        }
    }

    private QuotaThrottle GetQuotaThrottle(string key, int kiloBytesPerSecond)
    {
        if (quotaThrottles.TryGetValue(key, out var existing) &&
            existing.KiloBytesPerSecond == kiloBytesPerSecond)
        {
            return existing;
        }

        var created = new QuotaThrottle(
            kiloBytesPerSecond,
            new TokenBucket(kiloBytesPerSecond * 1_000D, clockSeconds),
            new TokenBucket(kiloBytesPerSecond * 1_000D, clockSeconds));
        quotaThrottles[key] = created;
        return created;
    }

    public static string NormalizeMac(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var normalized = new string(value.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (normalized.Length != 12)
        {
            throw new FormatException("A MAC address must contain 12 hexadecimal digits.");
        }

        return normalized;
    }

    public static string NormalizeDomain(string value)
    {
        if (!TryNormalizeDomain(value, out var normalized))
        {
            throw new FormatException("Enter a valid domain such as example.com.");
        }

        return normalized;
    }

    private static bool TryNormalizeDomain(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        value = value.Trim().TrimEnd('.').ToLowerInvariant();
        if (value.StartsWith("*.", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        if (value.Length is 0 or > 253 ||
            !value.Contains('.', StringComparison.Ordinal) ||
            Uri.CheckHostName(value) != UriHostNameType.Dns)
        {
            return false;
        }

        normalized = value;
        return true;
    }

    private sealed record DeviceLimiters(
        TrafficRule Rule,
        TokenBucket Download,
        TokenBucket Upload);

    private sealed record QuotaThrottle(
        int KiloBytesPerSecond,
        TokenBucket Download,
        TokenBucket Upload);
}
