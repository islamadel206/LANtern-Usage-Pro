#if WINDOWS
namespace Lantern.App.ViewModels;

/// <summary>
/// Compatibility facade for the shared Mbps display and conversion policy.
/// </summary>
public static class SpeedLimitDisplay
{
    public const int KilobytesPerMegabit =
        Lantern.Core.Control.SpeedLimitDisplay.KilobytesPerMegabit;

    public static double ToDisplayValue(int kiloBytesPerSecond) =>
        Lantern.Core.Control.SpeedLimitDisplay.ToDisplayValue(kiloBytesPerSecond);

    public static string GetUnit(int kiloBytesPerSecond) =>
        Lantern.Core.Control.SpeedLimitDisplay.GetUnit(kiloBytesPerSecond);

    public static int FromDisplayValue(double value, int previousKiloBytesPerSecond) =>
        Lantern.Core.Control.SpeedLimitDisplay.FromDisplayValue(value, previousKiloBytesPerSecond);

    public static int Adjust(int currentKiloBytesPerSecond, int direction) =>
        Lantern.Core.Control.SpeedLimitDisplay.Adjust(currentKiloBytesPerSecond, direction);
}
#endif
