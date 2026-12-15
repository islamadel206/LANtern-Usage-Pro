using System.Net;
using System.Net.NetworkInformation;

namespace Lantern.Core.Networking;

public sealed record AdapterProfile(
    string Id,
    string Name,
    string Description,
    IPAddress LocalAddress,
    int PrefixLength,
    IPAddress GatewayAddress,
    PhysicalAddress LocalMac,
    string? NetworkSsid = null,
    string? Bssid = null)
{
    /// <summary>The real connected Wi-Fi network name, not the generic Windows adapter label.</summary>
    public string DisplayName =>
        string.IsNullOrWhiteSpace(NetworkSsid) ? Description : NetworkSsid;

    /// <summary>Hardware adapter, local route and access-point identity.</summary>
    public string Summary =>
        $"{Description}  •  {LocalAddress}/{PrefixLength}  •  Gateway {GatewayAddress}" +
        (string.IsNullOrWhiteSpace(Bssid) ? string.Empty : $"  •  BSSID {Bssid}");
}
