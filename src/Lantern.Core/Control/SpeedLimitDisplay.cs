namespace Lantern.Core.Control;

/// <summary>
/// Speed limit entry values are always decimal MB/s. Persisted values remain
/// decimal KB/s so older settings are preserved without migration.
/// </summary>
public static class SpeedLimitDisplay
{
    public const int KilobytesPerMegabyte = 1_000;

    public static double ToDisplayValue(int kiloBytesPerSecond) =>
        Math.Max(0, kiloBytesPerSecond) / (double)KilobytesPerMegabyte;

    public static string GetUnit(int kiloBytesPerSecond) => "MB/s";

    public static int FromDisplayValue(double value, int previousKiloBytesPerSecond)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            return 0;
        }

        var converted = Math.Round(
            value * KilobytesPerMegabyte,
            MidpointRounding.AwayFromZero);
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
