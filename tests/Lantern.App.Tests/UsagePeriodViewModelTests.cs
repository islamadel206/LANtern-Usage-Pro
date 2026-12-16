using Lantern.App.ViewModels;
using Xunit;

namespace Lantern.App.Tests;

public sealed class UsagePeriodViewModelTests
{
    [Theory]
    [InlineData(0d, 1, 0.1d)]
    [InlineData(9.9d, 1, 10d)]
    [InlineData(10d, 1, 11d)]
    [InlineData(99d, 1, 100d)]
    [InlineData(100d, 1, 110d)]
    [InlineData(0.1d, -1, 0d)]
    [InlineData(10d, -1, 9d)]
    [InlineData(100d, -1, 90d)]
    public void AdjustQuota_UsesAdaptiveStepsAndNeverGoesBelowZero(
        double initial,
        int direction,
        double expected)
    {
        var current = initial;
        var period = new UsagePeriodViewModel(
            "TODAY",
            () => current,
            value => current = value);

        period.AdjustQuota(direction);

        Assert.Equal(expected, current, 2);
    }

    [Fact]
    public void AdjustQuota_ZeroDirectionLeavesTheValueUnchanged()
    {
        var current = 2.5d;
        var period = new UsagePeriodViewModel(
            "TODAY",
            () => current,
            value => current = value);

        period.AdjustQuota(0);

        Assert.Equal(2.5d, current);
    }
}