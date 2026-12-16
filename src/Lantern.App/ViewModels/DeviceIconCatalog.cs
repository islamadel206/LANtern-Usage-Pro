#if WINDOWS
using System.Windows.Media;
using Lantern.Core.Devices;

namespace Lantern.App.ViewModels;

/// <summary>Clean 24x24 outline icons, one per <see cref="DeviceKind"/>. Draw them with a round-capped stroke.</summary>
public static class DeviceIconCatalog
{
    private static readonly Geometry Unknown = Create("M21,12 A9,9 0 1 1 3,12 A9,9 0 1 1 21,12 Z M9.5,9.5 C9.5,6.8 14.5,6.8 14.5,9.5 C14.5,11.5 12,11.5 12,13.5 M12,16.8 L12,16.9");
    private static readonly Geometry Desktop = Create("M3,4 L21,4 L21,16 L3,16 Z M9,20 L15,20 M12,16 L12,20");
    private static readonly Geometry Laptop = Create("M5.5,5 L18.5,5 L18.5,15.5 L5.5,15.5 Z M2.5,19 L21.5,19");
    private static readonly Geometry Mobile = Create("M9,2.5 L15,2.5 A2,2 0 0 1 17,4.5 L17,19.5 A2,2 0 0 1 15,21.5 L9,21.5 A2,2 0 0 1 7,19.5 L7,4.5 A2,2 0 0 1 9,2.5 Z M10.5,18.5 L13.5,18.5");
    private static readonly Geometry Tablet = Create("M6,2.5 L18,2.5 A2,2 0 0 1 20,4.5 L20,19.5 A2,2 0 0 1 18,21.5 L6,21.5 A2,2 0 0 1 4,19.5 L4,4.5 A2,2 0 0 1 6,2.5 Z M11,18.5 L13,18.5");
    private static readonly Geometry Router = Create("M3,14 L21,14 L21,20 L3,20 Z M7,17 L7,17.1 M10.5,17 L10.5,17.1 M12,14 L12,11 M8.5,9 A5,5 0 0 1 15.5,9 M5.7,6.4 A8.8,8.8 0 0 1 18.3,6.4");
    private static readonly Geometry Printer = Create("M7,9 L7,3.5 L17,3.5 L17,9 M7,17 L5,17 A2,2 0 0 1 3,15 L3,11 A2,2 0 0 1 5,9 L19,9 A2,2 0 0 1 21,11 L21,15 A2,2 0 0 1 19,17 L17,17 M7,14 L17,14 L17,21 L7,21 Z");
    private static readonly Geometry Console = Create("M7,8 L17,8 A5,5 0 0 1 22,13 L22,15 A2.5,2.5 0 0 1 17.5,16.2 L15.5,14 L8.5,14 L6.5,16.2 A2.5,2.5 0 0 1 2,15 L2,13 A5,5 0 0 1 7,8 Z M7,10.5 L7,13.5 M5.5,12 L8.5,12 M16,11.5 L16,11.6 M18,13.5 L18,13.6");
    private static readonly Geometry Camera = Create("M3,8 L7,8 L8.5,5.5 L15.5,5.5 L17,8 L21,8 L21,19 L3,19 Z M15,13.5 A3,3 0 1 1 9,13.5 A3,3 0 1 1 15,13.5 Z");
    private static readonly Geometry Speaker = Create("M6,3 L18,3 L18,21 L6,21 Z M15,15 A3,3 0 1 1 9,15 A3,3 0 1 1 15,15 Z M12,7 L12,7.1");
    private static readonly Geometry Watch = Create("M8,7 L8,3 L16,3 L16,7 M8,17 L8,21 L16,21 L16,17 M7,7 L17,7 L17,17 L7,17 Z M12,10 L12,12.5 L13.8,13.6");
    private static readonly Geometry SmartHome = Create("M9,18 L15,18 M10,21 L14,21 M12,3 A6,6 0 0 0 8.5,14 C8.5,15.5 9,16.3 9,18 L15,18 C15,16.3 15.5,15.5 15.5,14 A6,6 0 0 0 12,3 Z");
    private static readonly Geometry Television = Create("M2.5,5.5 L21.5,5.5 L21.5,17 L2.5,17 Z M7,20.5 L8.5,17 M17,20.5 L15.5,17 M10.5,8.5 L14,11.25 L10.5,14 Z");

    public static Geometry GetGeometry(DeviceKind kind) => kind switch
    {
        DeviceKind.Desktop => Desktop,
        DeviceKind.Laptop => Laptop,
        DeviceKind.Mobile => Mobile,
        DeviceKind.Tablet => Tablet,
        DeviceKind.Television => Television,
        DeviceKind.Router => Router,
        DeviceKind.Printer => Printer,
        DeviceKind.Console => Console,
        DeviceKind.Camera => Camera,
        DeviceKind.Speaker => Speaker,
        DeviceKind.Watch => Watch,
        DeviceKind.SmartHome => SmartHome,
        _ => Unknown,
    };

    public static DeviceKind Classify(string? deviceName, bool isLocalDevice = false) =>
        DeviceClassifier.Identify(null, deviceName, null, isLocalDevice).Kind;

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
