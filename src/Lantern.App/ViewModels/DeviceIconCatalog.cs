#if WINDOWS
using System.Windows.Media;

namespace Lantern.App.ViewModels;

public enum DeviceIconKind
{
    Unknown,
    Desktop,
    Laptop,
    Mobile,
    Tablet,
    Television,
    Router,
}

/// <summary>Small, consistent vector illustrations for the kinds of devices on a LAN.</summary>
public static class DeviceIconCatalog
{
    private static readonly Geometry Unknown = Create("M4,4 L20,4 L20,20 L4,20 Z M8,8 L16,8 L16,16 L8,16 Z");
    private static readonly Geometry Desktop = Create("M2,3 L22,3 L22,17 L2,17 Z M8,22 L16,22 M12,17 L12,22");
    private static readonly Geometry Laptop = Create("M5,3 L19,3 L19,16 L5,16 Z M2,20 L22,20 L20,17 L4,17 Z");
    private static readonly Geometry Mobile = Create("M8,2 L16,2 Q18,2 18,4 L18,20 Q18,22 16,22 L8,22 Q6,22 6,20 L6,4 Q6,2 8,2 Z M11,19 L13,19");
    private static readonly Geometry Tablet = Create("M5,2 L19,2 Q21,2 21,4 L21,20 Q21,22 19,22 L5,22 Q3,22 3,20 L3,4 Q3,2 5,2 Z M11,19 L13,19");
    private static readonly Geometry Television = Create("M3,5 L21,5 L21,18 L3,18 Z M9,2 L12,5 L15,2 M8,22 L16,22");
    private static readonly Geometry Router = Create("M4,10 L20,10 L20,19 L4,19 Z M7,10 L7,4 M17,10 L17,4 M8,15 L8.1,15 M12,15 L12.1,15 M16,15 L16.1,15");

    public static Geometry GetGeometry(DeviceIconKind kind) => kind switch
    {
        DeviceIconKind.Desktop => Desktop,
        DeviceIconKind.Laptop => Laptop,
        DeviceIconKind.Mobile => Mobile,
        DeviceIconKind.Tablet => Tablet,
        DeviceIconKind.Television => Television,
        DeviceIconKind.Router => Router,
        _ => Unknown,
    };

    public static DeviceIconKind Classify(string? deviceName, bool isLocalDevice = false)
    {
        if (isLocalDevice)
        {
            return DeviceIconKind.Laptop;
        }

        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return DeviceIconKind.Unknown;
        }

        var name = deviceName.Trim().ToLowerInvariant();

        // Check TVs and tablets before phone brands (for example, Xiaomi TV and iPad).
        if (ContainsAny(name,
                "smarttv", "androidtv", "googletv", "firetv", "appletv", "apple tv",
                "chromecast", "bravia", "tizen", "webos", "web os", "television",
                "roku", "hisense tv", "tcl tv", "mi tv", "xiaomi tv", "samsung tv",
                "lg tv", "sony tv", "tv-", "-tv", " tv"))
        {
            return DeviceIconKind.Television;
        }

        if (ContainsAny(name, "ipad", "tablet", "galaxy tab", "mi pad", "xiaomi pad",
                "redmi pad", "lenovo tab", "matepad", "surface pro"))
        {
            return DeviceIconKind.Tablet;
        }

        if (ContainsAny(name, "router", "gateway", "modem", "access point", "access-point",
                "tplink", "tp-link", "dlink", "d-link", "mikrotik", "fiberhome",
                "ont-", "dn8245", "hg8245", "eg8145"))
        {
            return DeviceIconKind.Router;
        }

        if (ContainsAny(name, "laptop", "notebook", "macbook", "thinkpad", "elitebook",
                "probook", "vivobook", "ideapad", "zenbook", "latitude", "pavilion",
                "surface laptop", "chromebook"))
        {
            return DeviceIconKind.Laptop;
        }

        if (ContainsAny(name, "iphone", "phone", "mobile", "android", "redmi", "xiaomi",
                "poco", "samsung", "galaxy", "oppo", "vivo", "oneplus", "pixel",
                "huawei", "honor", "realme", "motorola", "moto", "tecno", "infinix",
                "nokia", "nothing phone"))
        {
            return DeviceIconKind.Mobile;
        }

        if (ContainsAny(name, "desktop", "workstation", "imac", "windows-pc", "windows pc",
                "computer", "pc-", "-pc", "server"))
        {
            return DeviceIconKind.Desktop;
        }

        return DeviceIconKind.Unknown;
    }

    private static bool ContainsAny(string value, params string[] terms) =>
        terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static Geometry Create(string path)
    {
        var geometry = Geometry.Parse(path);
        if (geometry.CanFreeze)
        {
            geometry.Freeze();
        }

        return geometry;
    }
}

#endif
