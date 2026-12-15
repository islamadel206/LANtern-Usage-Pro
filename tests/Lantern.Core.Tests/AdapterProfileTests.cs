using System.Net;
using System.Net.NetworkInformation;
using Lantern.Core.Networking;

namespace Lantern.Core.Tests;

public sealed class AdapterProfileTests
{
    [Fact]
    public void DisplayName_UsesTheActualConnectedSsid()
    {
        var profile = CreateProfile(
            networkSsid: "Home-5G",
            description: "Intel(R) Dual Band Wireless-AC 8260");

        Assert.Equal("Home-5G", profile.DisplayName);
    }

    [Fact]
    public void DisplayName_FallsBackToHardwareNameWhenSsidCannotBeRead()
    {
        var profile = CreateProfile(
            networkSsid: null,
            description: "Intel(R) Dual Band Wireless-AC 8260");

        Assert.Equal("Intel(R) Dual Band Wireless-AC 8260", profile.DisplayName);
    }

    [Fact]
    public void Summary_ContainsHardwareAddressingAndAccessPointIdentity()
    {
        var profile = CreateProfile(
            networkSsid: "Home-5G",
            description: "Intel(R) Dual Band Wireless-AC 8260",
            bssid: "AA:BB:CC:DD:EE:FF");

        Assert.Contains("Intel(R) Dual Band Wireless-AC 8260", profile.Summary, StringComparison.Ordinal);
        Assert.Contains("192.168.1.4/24", profile.Summary, StringComparison.Ordinal);
        Assert.Contains("Gateway 192.168.1.1", profile.Summary, StringComparison.Ordinal);
        Assert.Contains("BSSID AA:BB:CC:DD:EE:FF", profile.Summary, StringComparison.Ordinal);
    }

    private static AdapterProfile CreateProfile(
        string? networkSsid,
        string description,
        string? bssid = null) =>
        new(
            "{11111111-2222-3333-4444-555555555555}",
            "Wi-Fi",
            description,
            IPAddress.Parse("192.168.1.4"),
            24,
            IPAddress.Parse("192.168.1.1"),
            PhysicalAddress.Parse("001122334455"),
            networkSsid,
            bssid);
}
