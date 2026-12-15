using System.Collections.Concurrent;
using System.Globalization;
using Lantern.Core.Control;

namespace Lantern.Core.Usage;

/// <summary>
/// Counts how many bytes each device moves per calendar day and decides, per packet,
/// whether a device has used up its daily, weekly or monthly allowance.
/// </summary>
public sealed class UsageTracker
{
    public const int RetentionDays = 400;

    /// <summary>One petabyte per day per direction: far above any real home network.</summary>
    public const long MaxBytesPerDay = 1L << 50;

    private readonly ConcurrentDictionary<string, DeviceUsage> devices =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset> clock;
    private UsageCalendar calendar;
    private long version;

    public UsageTracker(Func<DateTimeOffset>? clock = null, UsageCalendar? calendar = null)
    {
        this.clock = clock ?? (() => DateTimeOffset.Now);
        this.calendar = calendar ?? new UsageCalendar();
    }

    /// <summary>Increases whenever usage data changes; used to skip needless disk writes.</summary>
    public long Version => Interlocked.Read(ref version);

    public UsageCalendar Calendar => Volatile.Read(ref calendar);

    public DateOnly Today => ToDay(clock());

    public IReadOnlyCollection<string> DeviceKeys => devices.Keys.ToArray();

    public void SetCalendar(UsageCalendar newCalendar)
    {
        ArgumentNullException.ThrowIfNull(newCalendar);
        Volatile.Write(ref calendar, newCalendar);
        foreach (var device in devices.Values)
        {
            lock (device.Sync)
            {
                device.CachedDay = default;
                EnsureCurrent(device, ToDay(clock()));
            }
        }
    }

    /// <summary>Adds forwarded bytes to a device's usage for the current day.</summary>
    public void Record(string macAddress, TrafficDirection direction, long byteCount)
    {
        if (byteCount <= 0)
        {
            return;
        }

        var device = devices.GetOrAdd(KeyOf(macAddress), static _ => new DeviceUsage());
        var day = ToDay(clock());
        lock (device.Sync)
        {
            EnsureCurrent(device, day);
            if (!device.Days.TryGetValue(day, out var usage))
            {
                usage = new DayUsage();
                device.Days[day] = usage;
            }

            if (direction == TrafficDirection.Download)
            {
                usage.Download += byteCount;
            }
            else
            {
                usage.Upload += byteCount;
            }

            device.Today += byteCount;
            device.Week += byteCount;
            device.Month += byteCount;
            Evaluate(device);
        }

        Interlocked.Increment(ref version);
    }

    public void SetQuota(string macAddress, QuotaRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var device = devices.GetOrAdd(KeyOf(macAddress), static _ => new DeviceUsage());
        lock (device.Sync)
        {
            EnsureCurrent(device, ToDay(clock()));
            device.Quota = rule.Normalize();
            Evaluate(device);
        }
    }

    public QuotaRule GetQuota(string macAddress) =>
        devices.TryGetValue(KeyOf(macAddress), out var device)
            ? Volatile.Read(ref device.Quota)
            : QuotaRule.None;

    /// <summary>
    /// Fast per-packet check. Also rolls the device over to the new day, so a device that
    /// was blocked yesterday is released after midnight even though it sent no traffic.
    /// </summary>
    public QuotaEnforcement GetEnforcement(string macAddress)
    {
        if (!devices.TryGetValue(KeyOf(macAddress), out var device))
        {
            return QuotaEnforcement.WithinQuota;
        }

        var day = ToDay(clock());
        if (device.CachedDay != day)
        {
            lock (device.Sync)
            {
                EnsureCurrent(device, day);
            }
        }

        return Volatile.Read(ref device.Enforcement);
    }

    public QuotaProgress GetProgress(string macAddress)
    {
        if (!devices.TryGetValue(KeyOf(macAddress), out var device))
        {
            return new QuotaProgress(
                default,
                default,
                default,
                QuotaRule.None,
                QuotaEnforcement.WithinQuota);
        }

        var day = ToDay(clock());
        lock (device.Sync)
        {
            EnsureCurrent(device, day);
            var current = Calendar;
            return new QuotaProgress(
                SumRange(device, day, day),
                SumRange(device, current.WeekStart(day), day),
                SumRange(device, current.MonthStart(day), day),
                device.Quota,
                device.Enforcement);
        }
    }

    public UsageTotals GetTotals(string macAddress, UsagePeriod period)
    {
        var today = ToDay(clock());
        var (start, end) = Calendar.Range(period, today);
        return GetTotals(macAddress, start, end);
    }

    public UsageTotals GetTotals(string macAddress, DateOnly from, DateOnly to)
    {
        if (!devices.TryGetValue(KeyOf(macAddress), out var device))
        {
            return default;
        }

        lock (device.Sync)
        {
            return SumRange(device, from, to);
        }
    }

    /// <summary>Usage for every day in the range, including days with no traffic.</summary>
    public IReadOnlyList<DailyUsage> GetDaily(string macAddress, DateOnly from, DateOnly to)
    {
        if (to < from)
        {
            return [];
        }

        devices.TryGetValue(KeyOf(macAddress), out var device);
        var result = new List<DailyUsage>(to.DayNumber - from.DayNumber + 1);
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            if (device is null)
            {
                result.Add(new DailyUsage(day, 0, 0));
                continue;
            }

            lock (device.Sync)
            {
                result.Add(
                    device.Days.TryGetValue(day, out var usage)
                        ? new DailyUsage(day, usage.Download, usage.Upload)
                        : new DailyUsage(day, 0, 0));
            }
        }

        return result;
    }

    /// <summary>Usage of all devices combined, per day (for the whole-network chart).</summary>
    public IReadOnlyList<DailyUsage> GetDailyAllDevices(DateOnly from, DateOnly to)
    {
        if (to < from)
        {
            return [];
        }

        var combined = new DailyUsage[to.DayNumber - from.DayNumber + 1];
        for (var index = 0; index < combined.Length; index++)
        {
            combined[index] = new DailyUsage(from.AddDays(index), 0, 0);
        }

        foreach (var key in devices.Keys)
        {
            var daily = GetDaily(key, from, to);
            for (var index = 0; index < combined.Length; index++)
            {
                combined[index] = new DailyUsage(
                    combined[index].Date,
                    combined[index].DownloadBytes + daily[index].DownloadBytes,
                    combined[index].UploadBytes + daily[index].UploadBytes);
            }
        }

        return combined;
    }

    /// <summary>
    /// Moves a device's whole history to a new MAC address (phones that rotate their
    /// private MAC are recognised by name). Without this, changing the MAC would reset
    /// the device's usage and let it walk around its quota.
    /// </summary>
    public void MoveDevice(string fromMacAddress, string toMacAddress)
    {
        var fromKey = KeyOf(fromMacAddress);
        var toKey = KeyOf(toMacAddress);
        if (string.Equals(fromKey, toKey, StringComparison.Ordinal) ||
            !devices.TryRemove(fromKey, out var source))
        {
            return;
        }

        var target = devices.GetOrAdd(toKey, static _ => new DeviceUsage());
        lock (source.Sync)
        {
            lock (target.Sync)
            {
                foreach (var pair in source.Days)
                {
                    if (!target.Days.TryGetValue(pair.Key, out var existing))
                    {
                        existing = new DayUsage();
                        target.Days[pair.Key] = existing;
                    }

                    existing.Download = Math.Min(MaxBytesPerDay, existing.Download + pair.Value.Download);
                    existing.Upload = Math.Min(MaxBytesPerDay, existing.Upload + pair.Value.Upload);
                }

                target.CachedDay = default;
                EnsureCurrent(target, ToDay(clock()));
            }
        }

        Interlocked.Increment(ref version);
    }

    /// <summary>Clears one period (for example "give this device a fresh day").</summary>
    public void ResetPeriod(string macAddress, UsagePeriod period)
    {
        if (!devices.TryGetValue(KeyOf(macAddress), out var device))
        {
            return;
        }

        var today = ToDay(clock());
        var (start, end) = Calendar.Range(period, today);
        lock (device.Sync)
        {
            foreach (var day in device.Days.Keys.Where(day => day >= start && day <= end).ToArray())
            {
                device.Days.Remove(day);
            }

            device.CachedDay = default;
            EnsureCurrent(device, today);
        }

        Interlocked.Increment(ref version);
    }

    public void ClearDevice(string macAddress)
    {
        if (!devices.TryGetValue(KeyOf(macAddress), out var device))
        {
            return;
        }

        lock (device.Sync)
        {
            device.Days.Clear();
            device.CachedDay = default;
            EnsureCurrent(device, ToDay(clock()));
        }

        Interlocked.Increment(ref version);
    }

    public UsageSnapshot ExportSnapshot()
    {
        var snapshot = new UsageSnapshot();
        var cutoff = ToDay(clock()).AddDays(-RetentionDays);
        foreach (var pair in devices)
        {
            var entries = new List<UsageDayEntry>();
            lock (pair.Value.Sync)
            {
                foreach (var day in pair.Value.Days.OrderBy(item => item.Key))
                {
                    if (day.Key < cutoff || (day.Value.Download == 0 && day.Value.Upload == 0))
                    {
                        continue;
                    }

                    entries.Add(
                        new UsageDayEntry
                        {
                            Date = day.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            DownloadBytes = day.Value.Download,
                            UploadBytes = day.Value.Upload,
                        });
                }
            }

            if (entries.Count > 0)
            {
                snapshot.Devices[pair.Key] = entries;
            }
        }

        return snapshot;
    }

    /// <summary>Loads saved history, replacing the history of the devices it contains.</summary>
    public void Import(UsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var today = ToDay(clock());
        foreach (var pair in snapshot.Devices)
        {
            string key;
            try
            {
                key = TrafficPolicy.NormalizeMac(pair.Key);
            }
            catch (FormatException)
            {
                continue;
            }

            var device = devices.GetOrAdd(key, static _ => new DeviceUsage());
            lock (device.Sync)
            {
                device.Days.Clear();
                foreach (var entry in pair.Value ?? [])
                {
                    if (!DateOnly.TryParseExact(
                            entry.Date,
                            "yyyy-MM-dd",
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.None,
                            out var day))
                    {
                        continue;
                    }

                    // A hand-edited file must not be able to overflow the sums and
                    // turn a huge value into a negative one that hides real usage.
                    device.Days[day] = new DayUsage
                    {
                        Download = Math.Clamp(entry.DownloadBytes, 0, MaxBytesPerDay),
                        Upload = Math.Clamp(entry.UploadBytes, 0, MaxBytesPerDay),
                    };
                }

                device.CachedDay = default;
                EnsureCurrent(device, today);
            }
        }
    }

    private DateOnly ToDay(DateTimeOffset moment) => DateOnly.FromDateTime(moment.DateTime);

    private static string KeyOf(string macAddress)
    {
        ArgumentNullException.ThrowIfNull(macAddress);
        return IsNormalized(macAddress) ? macAddress : TrafficPolicy.NormalizeMac(macAddress);
    }

    private static bool IsNormalized(string value)
    {
        if (value.Length != 12)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!(character is >= '0' and <= '9' or >= 'A' and <= 'F'))
            {
                return false;
            }
        }

        return true;
    }

    private static UsageTotals SumRange(DeviceUsage device, DateOnly from, DateOnly to)
    {
        long download = 0;
        long upload = 0;
        foreach (var pair in device.Days)
        {
            if (pair.Key >= from && pair.Key <= to)
            {
                download += pair.Value.Download;
                upload += pair.Value.Upload;
            }
        }

        return new UsageTotals(download, upload);
    }

    // Must be called while holding device.Sync.
    private void EnsureCurrent(DeviceUsage device, DateOnly day)
    {
        if (device.CachedDay == day)
        {
            return;
        }

        var cutoff = day.AddDays(-RetentionDays);
        foreach (var old in device.Days.Keys.Where(existing => existing < cutoff).ToArray())
        {
            device.Days.Remove(old);
        }

        var current = Calendar;
        device.Today = SumRange(device, day, day).TotalBytes;
        device.Week = SumRange(device, current.WeekStart(day), day).TotalBytes;
        device.Month = SumRange(device, current.MonthStart(day), day).TotalBytes;
        device.CachedDay = day;
        Evaluate(device);
    }

    // Must be called while holding device.Sync.
    private static void Evaluate(DeviceUsage device)
    {
        var quota = device.Quota;
        var next = QuotaEnforcement.WithinQuota;
        if (quota.HasLimit)
        {
            UsagePeriod? exceeded = null;
            if (quota.DailyBytes > 0 && device.Today >= quota.DailyBytes)
            {
                exceeded = UsagePeriod.Today;
            }
            else if (quota.WeeklyBytes > 0 && device.Week >= quota.WeeklyBytes)
            {
                exceeded = UsagePeriod.Week;
            }
            else if (quota.MonthlyBytes > 0 && device.Month >= quota.MonthlyBytes)
            {
                exceeded = UsagePeriod.Month;
            }

            if (exceeded is { } period)
            {
                next = quota.Action == QuotaAction.Throttle && quota.ThrottleKiloBytesPerSecond > 0
                    ? new QuotaEnforcement(
                        QuotaState.Throttled,
                        period,
                        quota.ThrottleKiloBytesPerSecond)
                    : new QuotaEnforcement(QuotaState.Blocked, period);
            }
        }

        Volatile.Write(ref device.Enforcement, next);
    }

    private sealed class DayUsage
    {
        public long Download;

        public long Upload;
    }

    private sealed class DeviceUsage
    {
        public readonly object Sync = new();

        public readonly Dictionary<DateOnly, DayUsage> Days = [];

        public QuotaRule Quota = QuotaRule.None;

        public QuotaEnforcement Enforcement = QuotaEnforcement.WithinQuota;

        public DateOnly CachedDay;

        public long Today;

        public long Week;

        public long Month;
    }
}
