using System.Net.NetworkInformation;

namespace Lantern.App.Services;

/// <summary>
/// Restricts the forwarding capture to IPv4 Ethernet frames addressed to or
/// originating from the controller adapter, avoiding unrelated interface traffic.
/// </summary>
public static class ForwardingCaptureFilter
{
    public static string ForAdapter(PhysicalAddress macAddress)
    {
        ArgumentNullException.ThrowIfNull(macAddress);
        var bytes = macAddress.GetAddressBytes();
        if (bytes.Length != 6)
        {
            throw new ArgumentException("A six-byte Ethernet MAC address is required.", nameof(macAddress));
        }

        var formatted = string.Join(":", bytes.Select(value => value.ToString("x2")));
        return $"ip and ether host {formatted}";
    }
}
