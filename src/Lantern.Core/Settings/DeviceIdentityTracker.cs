using System.Net;
using System.Net.Sockets;
using Lantern.Core.Control;

namespace Lantern.Core.Settings;

public sealed record DeviceIdentityResult(
    string MacKey,
    string? PreviousMacKey,
    DevicePreferences Preferences);

public static class DeviceIdentityTracker
{
    public static DeviceIdentityResult Learn(
        AppSettings settings,
        string macAddress,
        string hostName,
        string? lastKnownIp,
        Func<string, bool>? isDeviceActive = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var macKey = TrafficPolicy.NormalizeMac(macAddress);
        var normalizedHostName = NormalizeHostName(hostName);
        var normalizedIp = NormalizeIpv4(lastKnownIp);
        settings.Devices.TryGetValue(macKey, out var current);

        // A profile (speed limit, pause, quota) only follows a name to a new MAC when the old MAC is gone.
        // If the old device is still online, a second device is merely using the same name,
        // and moving the profile would let it free the restricted device.
        var matches = settings.Devices
            .Where(pair =>
                !string.Equals(pair.Key, macKey, StringComparison.OrdinalIgnoreCase) &&
                (isDeviceActive is null || !isDeviceActive(pair.Key)) &&
                string.Equals(
                    pair.Value.LearnedHostName,
                    normalizedHostName,
                    StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length == 1 && CanReplaceWithMigratedProfile(current))
        {
            var previous = matches[0];
            settings.Devices.Remove(previous.Key);
            settings.Devices.Remove(macKey);
            previous.Value.LearnedHostName = normalizedHostName;
            previous.Value.LastKnownIp =
                normalizedIp ?? current?.LastKnownIp ?? previous.Value.LastKnownIp;
            settings.Devices[macKey] = previous.Value;
            return new DeviceIdentityResult(macKey, previous.Key, previous.Value);
        }

        current ??= settings.Devices[macKey] = new DevicePreferences();
        current.LearnedHostName = normalizedHostName;
        if (normalizedIp is not null)
        {
            current.LastKnownIp = normalizedIp;
        }

        return new DeviceIdentityResult(macKey, null, current);
    }

    private static bool CanReplaceWithMigratedProfile(DevicePreferences? current) =>
        current is null ||
        (string.IsNullOrWhiteSpace(current.Alias) &&
         string.IsNullOrWhiteSpace(current.LearnedHostName) &&
         (!current.DownloadLimitEnabled || current.DownloadKiloBytesPerSecond == 0) &&
         (!current.UploadLimitEnabled || current.UploadKiloBytesPerSecond == 0) &&
         !current.PauseInternet &&
         current.DailyQuotaGb == 0 &&
         current.WeeklyQuotaGb == 0 &&
         current.MonthlyQuotaGb == 0);

    private static string NormalizeHostName(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return value.Trim();
    }

    private static string? NormalizeIpv4(string? value) =>
        IPAddress.TryParse(value, out var address) &&
        address.AddressFamily == AddressFamily.InterNetwork
            ? address.ToString()
            : null;
}
