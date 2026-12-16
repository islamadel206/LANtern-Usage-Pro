using System.Net.NetworkInformation;

namespace Lantern.Core.Devices;

/// <summary>Result of identifying a device: its kind and a readable name for when it announces none.</summary>
public sealed record DeviceIdentity(DeviceKind Kind, string FriendlyName, string? Vendor);

/// <summary>
/// Works out what a device is from (in order of trust): names the user/device gave, the vendor of its
/// MAC address, then whether the MAC is a random "private" address (almost always a phone or tablet).
/// </summary>
public static class DeviceClassifier
{
    private static readonly (DeviceKind Kind, string[] Terms)[] NameRules =
    [
        (DeviceKind.Television, ["smarttv", "smart-tv", "androidtv", "android tv", "googletv", "firetv", "fire tv",
            "appletv", "apple tv", "chromecast", "bravia", "tizen", "webos", "television", "roku", "mi tv", "mitv",
            "xiaomi tv", "samsung tv", "lg tv", "sony tv", "hisense", "tcl tv", "tv-", "-tv", " tv", "tv "]),
        (DeviceKind.Console, ["playstation", "ps4", "ps5", "xbox", "nintendo", "switch-", "steamdeck", "steam deck"]),
        (DeviceKind.Printer, ["printer", "laserjet", "deskjet", "officejet", "pixma", "epson", "brother-", "hp-print"]),
        (DeviceKind.Camera, ["camera", "ipcam", "cam-", "hikvision", "dahua", "reolink", "tapo c", "ring-"]),
        (DeviceKind.Speaker, ["echo", "alexa", "homepod", "sonos", "google home", "nest mini", "speaker", "soundbar"]),
        (DeviceKind.Watch, ["watch", "mi band", "miband", "galaxy fit", "amazfit", "fitbit"]),
        (DeviceKind.Tablet, ["ipad", "tablet", "galaxy tab", "sm-t", "sm-x", "mi pad", "xiaomi pad", "redmi pad",
            "lenovo tab", "matepad", "surface pro", "kindle", "fire hd"]),
        (DeviceKind.Router, ["router", "gateway", "modem", "access point", "access-point", "tplink", "tp-link", "dlink",
            "d-link", "mikrotik", "fiberhome", "ont-", "dn8245", "hg8245", "eg8145", "repeater", "extender", "mesh"]),
        (DeviceKind.SmartHome, ["esp-", "esp32", "esp8266", "tuya", "shelly", "sonoff", "smartplug", "smart-plug",
            "bulb", "yeelight", "homeassistant", "home-assistant", "plug-", "thermostat"]),
        (DeviceKind.Laptop, ["laptop", "notebook", "macbook", "thinkpad", "elitebook", "probook", "vivobook", "ideapad",
            "zenbook", "latitude", "pavilion", "inspiron", "surface laptop", "chromebook", "swift-", "aspire"]),
        (DeviceKind.Mobile, ["iphone", "phone", "mobile", "android", "redmi", "xiaomi", "poco", "galaxy", "samsung",
            "oppo", "vivo", "oneplus", "pixel", "huawei", "honor", "realme", "motorola", "moto-", "tecno", "infinix",
            "nokia", "nothing", "sm-a", "sm-s", "sm-g", "sm-m", "sm-f", "cph", "rmx", "mi-", "mi ", "iqoo", "zte"]),
        (DeviceKind.Desktop, ["desktop", "workstation", "imac", "mac-mini", "macmini", "mac mini", "windows-pc",
            "windows pc", "computer", "pc-", "-pc", "server", "raspberrypi", "raspberry", "optiplex"]),
    ];

    public static DeviceKind ClassifyName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return DeviceKind.Unknown;
        }

        var lower = name.Trim().ToLowerInvariant();
        // Match both the raw form ("tv-") and a spaced form ("galaxy-tab" -> "galaxy tab").
        var text = " " + lower + " | " + lower.Replace('-', ' ').Replace('_', ' ') + " ";
        // Windows default host names: DESKTOP-ABC123 / LAPTOP-ABC123.
        if (text.Contains(" laptop-", StringComparison.Ordinal))
        {
            return DeviceKind.Laptop;
        }

        if (text.Contains(" desktop-", StringComparison.Ordinal))
        {
            return DeviceKind.Desktop;
        }

        foreach (var (kind, terms) in NameRules)
        {
            foreach (var term in terms)
            {
                if (text.Contains(term, StringComparison.Ordinal))
                {
                    return kind;
                }
            }
        }

        return DeviceKind.Unknown;
    }

    public static DeviceIdentity Identify(
        string? alias,
        string? hostName,
        PhysicalAddress? mac,
        bool isLocalDevice = false,
        VendorDatabase? vendors = null)
    {
        vendors ??= VendorDatabase.Default;
        var vendor = vendors.Lookup(mac);
        var cleanedHost = CleanHostName(hostName);

        if (isLocalDevice)
        {
            var local = ClassifyName(alias) is var a and not DeviceKind.Unknown ? a : ClassifyName(hostName);
            return new DeviceIdentity(
                local == DeviceKind.Unknown ? DeviceKind.Laptop : local,
                cleanedHost ?? "This computer",
                vendor?.Name);
        }

        var kind = ClassifyName(alias);
        if (kind == DeviceKind.Unknown)
        {
            kind = ClassifyName(hostName);
        }

        if (kind == DeviceKind.Unknown && vendor is not null && vendor.LikelyKind != DeviceKind.Unknown)
        {
            kind = vendor.LikelyKind;
        }

        var privateAddress = mac is not null && VendorDatabase.IsLocallyAdministered(mac);
        if (kind == DeviceKind.Unknown && privateAddress)
        {
            kind = DeviceKind.Mobile;
        }

        var name = cleanedHost ?? FallbackName(kind, vendor, privateAddress);
        return new DeviceIdentity(kind, name, vendor?.Name);
    }

    /// <summary>Turns "Islams-iPhone.local" into "Islams iPhone" and hides auto-generated gibberish.</summary>
    public static string? CleanHostName(string? hostName)
    {
        if (string.IsNullOrWhiteSpace(hostName))
        {
            return null;
        }

        var value = hostName.Trim();
        foreach (var suffix in new[] { ".local", ".lan", ".home", ".localdomain", ".home.arpa" })
        {
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                value = value[..^suffix.Length];
            }
        }

        var lower = value.ToLowerInvariant();
        // Android's default "android-<16 hex>" carries no information.
        if (lower.StartsWith("android-", StringComparison.Ordinal) &&
            lower[8..].All(Uri.IsHexDigit))
        {
            return "Android phone";
        }

        if (value.Contains('-') && !value.Contains(' ') && !HasUpperTail(value))
        {
            value = value.Replace('-', ' ');
        }
        else if (value.Contains('_'))
        {
            value = value.Replace('_', ' ');
        }

        value = value.Trim();
        return value.Length == 0 ? null : value;
    }

    // "DESKTOP-ABC123" style names keep their dash; ordinary "Islams-iPhone" loses it.
    private static bool HasUpperTail(string value)
    {
        var dash = value.LastIndexOf('-');
        var tail = value[(dash + 1)..];
        return tail.Length >= 5 && tail.Any(char.IsDigit) && tail.All(c => char.IsUpper(c) || char.IsDigit(c));
    }

    private static string FallbackName(DeviceKind kind, VendorInfo? vendor, bool privateAddress)
    {
        var noun = Noun(kind);
        if (vendor is not null)
        {
            return kind is DeviceKind.Unknown ? $"{vendor.Name} device" : $"{vendor.Name} {noun}";
        }

        if (privateAddress)
        {
            return "Phone or tablet (private address)";
        }

        return kind is DeviceKind.Unknown ? "Unknown device" : char.ToUpperInvariant(noun[0]) + noun[1..];
    }

    private static string Noun(DeviceKind kind) => kind switch
    {
        DeviceKind.Desktop => "computer",
        DeviceKind.Laptop => "laptop",
        DeviceKind.Mobile => "phone",
        DeviceKind.Tablet => "tablet",
        DeviceKind.Television => "TV",
        DeviceKind.Router => "router",
        DeviceKind.Printer => "printer",
        DeviceKind.Console => "game console",
        DeviceKind.Camera => "camera",
        DeviceKind.Speaker => "speaker",
        DeviceKind.Watch => "watch",
        DeviceKind.SmartHome => "smart device",
        _ => "device",
    };
}
