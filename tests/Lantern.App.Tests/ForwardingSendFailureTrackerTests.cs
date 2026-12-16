using Lantern.App.Services;
using Xunit;

namespace Lantern.App.Tests;

public sealed class ForwardingSendFailureTrackerTests
{
    [Fact]
    public void FailuresAreCountedPerDeviceAndSuccessfulSendResetsOnlyThatDevice()
    {
        const string first = "00:11:22:33:44:55";
        const string second = "00:11:22:33:44:66";
        var tracker = new ForwardingSendFailureTracker();

        Assert.Equal(1, tracker.RecordFailure(first));
        Assert.Equal(2, tracker.RecordFailure(first));
        Assert.Equal(1, tracker.RecordFailure(second));

        tracker.RecordSuccess(first);

        Assert.Equal(0, tracker.GetConsecutiveFailures(first));
        Assert.Equal(1, tracker.GetConsecutiveFailures(second));
    }

    [Fact]
    public void RepeatedFailuresReachThePerDeviceBypassThreshold()
    {
        const string mac = "00:11:22:33:44:55";
        var tracker = new ForwardingSendFailureTracker();

        Assert.Equal(1, tracker.RecordFailure(mac));
        Assert.Equal(2, tracker.RecordFailure(mac));
        Assert.Equal(
            ForwardingSendFailureTracker.ClientBypassThreshold,
            tracker.RecordFailure(mac));
    }

    [Fact]
    public void ClearResetsAllDeviceFailureCounters()
    {
        const string mac = "00:11:22:33:44:55";
        var tracker = new ForwardingSendFailureTracker();
        tracker.RecordFailure(mac);

        tracker.Clear();

        Assert.Equal(0, tracker.GetConsecutiveFailures(mac));
    }
}
