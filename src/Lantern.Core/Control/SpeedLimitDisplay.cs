namespace Lantern.Core.Control;

/// <summary>
/// Shared, platform-independent speed limit value conversion and stepping.
/// The value persisted by LANtern is decimal kilobytes per second.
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
