using System.Collections.Concurrent;
using System.Globalization;
using System.Net.NetworkInformation;

namespace Lantern.Core.Devices;

/// <summary>What a vendor usually makes. <see cref="Weak"/> hints are only used when nothing better is known.</summary>
public sealed record VendorInfo(string Name, DeviceKind LikelyKind, bool IsStrongHint);

/// <summary>
/// MAC address to vendor lookup. A small curated table is built in; a full IEEE
/// <c>oui.csv</c> (or Wireshark <c>manuf</c>) file placed next to the program is loaded on top of it,
/// so coverage can be extended without rebuilding.
/// </summary>
public sealed class VendorDatabase
{
    private readonly ConcurrentDictionary<string, VendorInfo> prefixes = new(StringComparer.OrdinalIgnoreCase);

    public static VendorDatabase Default { get; } = CreateBuiltIn();

    public int Count => prefixes.Count;

    /// <summary>True when the locally-administered bit is set (random "private" Wi-Fi addresses on phones/PCs).</summary>
    public static bool IsLocallyAdministered(PhysicalAddress mac)
    {
        var bytes = mac.GetAddressBytes();
        return bytes.Length == 6 && (bytes[0] & 0x02) != 0;
    }

    public VendorInfo? Lookup(PhysicalAddress? mac)
    {
        if (mac is null)
        {
            return null;
        }

        var bytes = mac.GetAddressBytes();
        if (bytes.Length != 6 || IsLocallyAdministered(mac) || (bytes[0] & 0x01) != 0)
        {
            return null;
        }

        return prefixes.TryGetValue(Convert.ToHexString(bytes, 0, 3), out var info) ? info : null;
    }

    public VendorInfo? Lookup(string? macText)
    {
        if (string.IsNullOrWhiteSpace(macText))
        {
            return null;
        }

        var hex = new string(macText.Where(Uri.IsHexDigit).ToArray());
        if (hex.Length < 12)
        {
            return null;
        }

        try
        {
            return Lookup(new PhysicalAddress(Convert.FromHexString(hex[..12])));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public void Add(string ouiHex, string vendor, DeviceKind kind = DeviceKind.Unknown, bool strong = false)
    {
        var key = ouiHex.Replace(":", "").Replace("-", "").ToUpperInvariant();
        if (key.Length == 6 && key.All(Uri.IsHexDigit) && !string.IsNullOrWhiteSpace(vendor))
        {
            prefixes[key] = new VendorInfo(vendor.Trim(), kind, strong);
        }
    }

    /// <summary>
    /// Loads IEEE oui.csv ("MA-L,001122,Vendor,Address") or Wireshark manuf ("00:11:22&lt;tab&gt;Short&lt;tab&gt;Long").
    /// Existing entries keep their device-kind hints; unknown prefixes are added with no hint.
    /// Returns the number of entries read. Lines that don't parse are ignored.
    /// </summary>
    public int LoadFile(string path)
    {
        var read = 0;
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (TryParseLine(line, out var oui, out var vendor))
                {
                    var hint = prefixes.TryGetValue(oui, out var existing) ? existing : null;
                    prefixes[oui] = new VendorInfo(
                        hint?.Name ?? ShortName(vendor),
                        hint?.LikelyKind ?? DeviceKind.Unknown,
                        hint?.IsStrongHint ?? false);
                    read++;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Optional file; the built-in table still works.
        }

        return read;
    }

    private static bool TryParseLine(string line, out string oui, out string vendor)
    {
        oui = vendor = string.Empty;
        if (string.IsNullOrWhiteSpace(line) || line[0] == '#')
        {
            return false;
        }

        if (line.StartsWith("MA-L,", StringComparison.OrdinalIgnoreCase))
        {
            var parts = SplitCsv(line);
            if (parts.Count >= 3 && parts[1].Length == 6 && parts[1].All(Uri.IsHexDigit))
            {
                oui = parts[1].ToUpperInvariant();
                vendor = parts[2];
                return vendor.Length > 0;
            }

            return false;
        }

        var cells = line.Split('\t');
        if (cells.Length >= 2 && cells[0].Length == 8 && cells[0][2] == ':' && cells[0][5] == ':')
        {
            oui = cells[0].Replace(":", "").ToUpperInvariant();
            vendor = cells.Length >= 3 && cells[2].Length > 0 ? cells[2] : cells[1];
            return oui.All(Uri.IsHexDigit) && vendor.Length > 0;
        }

        return false;
    }

    private static List<string> SplitCsv(string line)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var ch in line)
        {
            if (ch == '"')
            {
                quoted = !quoted;
            }
            else if (ch == ',' && !quoted)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        result.Add(current.ToString());
        return result;
    }

    private static string ShortName(string vendor)
    {
        var cleaned = vendor.Trim();
        foreach (var suffix in new[]
                 {
                     ", Inc.", " Inc.", ", Inc", " Inc", " Co., Ltd.", " Co.,Ltd.", " Co.,Ltd", " Co., Ltd",
                     " Corporation", " Corp.", " Corp", " Limited", " Ltd.", " Ltd", " GmbH", " LLC", " S.A.",
                     " Technology", " Technologies", " Electronics", " Communication", " Communications",
                 })
        {
            if (cleaned.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned[..^suffix.Length].TrimEnd(',', ' ');
            }
        }

        return cleaned.Length == 0 ? vendor.Trim() : cleaned.ToString(CultureInfo.InvariantCulture);
    }

    private static VendorDatabase CreateBuiltIn()
    {
        var db = new VendorDatabase();
        // Curated, best-effort prefixes for common home-network brands. Vendor is only a hint:
        // host names and the user's own names always win. Extend with an IEEE oui.csv next to the exe.
        void Many(string vendor, DeviceKind kind, bool strong, params string[] ouis)
        {
            foreach (var oui in ouis)
            {
                db.Add(oui, vendor, kind, strong);
            }
        }

        Many("Apple", DeviceKind.Mobile, false,
            "000393", "000502", "000A27", "000A95", "000D93", "0010FA", "001124", "001451", "0016CB",
            "0017F2", "0019E3", "001B63", "001CB3", "001D4F", "001E52", "001EC2", "001F5B", "001FF3",
            "0021E9", "002241", "002312", "002332", "00236C", "0023DF", "002436", "002500", "00254B",
            "0025BC", "002608", "00264A", "0026B0", "0026BB", "3C0754", "28CFE9", "A45E60", "F01898");
        Many("Samsung", DeviceKind.Mobile, false,
            "0000F0", "001247", "001599", "001632", "0017C9", "001A8A", "8C7712", "5C0A5B", "FCA13E");
        Many("Xiaomi", DeviceKind.Mobile, false,
            "640980", "3480B3", "286C07", "F8A45F", "7811DC", "508F4C", "9C99A0", "742344", "04CF8C",
            "64B473", "8CBEBE", "ACC1EE");
        Many("Huawei", DeviceKind.Unknown, false,
            "00E0FC", "001882", "001E10", "00259E", "20F3A3", "4846FB", "70723C", "8853D4");
        Many("TP-Link", DeviceKind.Router, true,
            "001D0F", "14CC20", "50C7BF", "60E327", "A42BB0", "F4F26D", "C006C3");
        Many("Espressif", DeviceKind.SmartHome, true,
            "240AC4", "246F28", "30AEA4", "24B2DE", "A4CF12", "BCDDC2", "84F3EB");
        Many("Raspberry Pi", DeviceKind.Desktop, true, "B827EB", "DCA632", "E45F01");
        Many("Nintendo", DeviceKind.Console, true, "001656", "0017AB", "001AE9", "002709", "7CBB8A");
        Many("Sony Interactive", DeviceKind.Console, true, "00041F", "001315", "0019C5", "001D0D");
        Many("Microsoft", DeviceKind.Unknown, false, "000D3A", "00125A", "0017FA", "7C1E52");
        Many("Roku", DeviceKind.Television, true, "000DC5", "B0A737", "CC6DA0");
        Many("Sonos", DeviceKind.Speaker, true, "000E58", "5CAAFD", "78283C", "B8E937");
        Many("Hikvision", DeviceKind.Camera, true, "4419B6", "C056E3", "BC9B5E");
        return db;
    }
}
