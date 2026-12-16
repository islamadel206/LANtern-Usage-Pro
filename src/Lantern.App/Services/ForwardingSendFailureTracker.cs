using System.Collections.Concurrent;
using Lantern.Core.Control;

namespace Lantern.App.Services;

/// <summary>
/// Tracks consecutive packet-injection failures per device. A successful send
/// resets that device's counter; repeated failures isolate only that device.
/// </summary>
public sealed class ForwardingSendFailureTracker
{
    public const int ClientBypassThreshold = 3;

    private readonly ConcurrentDictionary<string, int> failures =
        new(StringComparer.OrdinalIgnoreCase);

    public int RecordFailure(string macAddress)
    {
        var key = TrafficPolicy.NormalizeMac(macAddress);
        return failures.AddOrUpdate(key, 1, static (_, current) => checked(current + 1));
    }

    public void RecordSuccess(string macAddress)
    {
        failures.TryRemove(TrafficPolicy.NormalizeMac(macAddress), out _);
    }

    public int GetConsecutiveFailures(string macAddress) =>
        failures.GetValueOrDefault(TrafficPolicy.NormalizeMac(macAddress));

    public void Clear() => failures.Clear();
}
