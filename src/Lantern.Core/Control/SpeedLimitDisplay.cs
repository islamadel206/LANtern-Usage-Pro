namespace Lantern.Core.Control;

/// <summary>
/// Speed caps are entered in megabits per second (Mbps), matching the units
/// used by ISP plans and speed tests. Persisted values remain decimal KB/s.
/// </summary>
public static class SpeedLimitDisplay
{
    public const int KilobytesPerMegabit = 125;

    public static double ToDisplayValue(int kiloBytesPerSecond) =>
        Math.Max(0, kiloBytesPerSecond) / (double)KilobytesPerMegabit;

    public static string GetUnit(int kiloBytesPerSecond) => "Mbps";

    public static int FromDisplayValue(double value, int previousKiloBytesPerSecond)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            return 0;
        }

        var converted = Math.Round(
            value * KilobytesPerMegabit,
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
        var step = current >= 1_250 ? 125 : 25;
        var next = (long)current + (Math.Sign(direction) * (long)step);
        return (int)Math.Clamp(next, 0, int.MaxValue);
    }
}
