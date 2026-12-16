#if WINDOWS
namespace Lantern.App.ViewModels;

/// <summary>
/// Presents the internally stored decimal KB/s value in the most useful unit.
/// Values below 1000 are shown as KB/s; 1000 KB/s and above are shown as MB/s.
/// </summary>
public static class SpeedLimitDisplay
{
    public const int KilobytesPerMegabyte = 1_000;

    public static double ToDisplayValue(int kiloBytesPerSecond) =>
        kiloBytesPerSecond >= KilobytesPerMegabyte
            ? kiloBytesPerSecond / (double)KilobytesPerMegabyte
            : Math.Max(0, kiloBytesPerSecond);

    public static string GetUnit(int kiloBytesPerSecond) =>
        kiloBytesPerSecond >= KilobytesPerMegabyte ? "MB/s" : "KB/s";

    /// <summary>
    /// Interprets edits using the unit currently displayed before the edit is committed.
    /// This allows 0.5 MB/s to become 500 KB/s, then immediately display as 500 KB/s.
    /// </summary>
    public static int FromDisplayValue(double value, int previousKiloBytesPerSecond)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            return 0;
        }

        var multiplier = previousKiloBytesPerSecond >= KilobytesPerMegabyte
            ? KilobytesPerMegabyte
            : 1D;
        var converted = Math.Round(value * multiplier, MidpointRounding.AwayFromZero);
        return converted >= int.MaxValue ? int.MaxValue : (int)converted;
    }

    /// <summary>
    /// Uses fine 100 KB/s steps below 1 MB/s and 500 KB/s steps above it.
    /// Crossing 1000 KB/s automatically changes the displayed unit.
    /// </summary>
    public static int Adjust(int currentKiloBytesPerSecond, int direction)
    {
        if (direction == 0)
        {
            return Math.Max(0, currentKiloBytesPerSecond);
        }

        var current = Math.Max(0, currentKiloBytesPerSecond);
        var step = current >= KilobytesPerMegabyte ? 500 : 100;
        var next = (long)current + (Math.Sign(direction) * (long)step);
        return (int)Math.Clamp(next, 0, int.MaxValue);
    }
}

#endif
