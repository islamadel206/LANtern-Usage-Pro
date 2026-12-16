using Lantern.App.Services;
using Xunit;

namespace Lantern.App.Tests;

public sealed class ForwardingBatchPolicyTests
{
    [Fact]
    public void ShouldFlush_WhenBatchReachesThreshold()
    {
        Assert.True(ForwardingBatchPolicy.ShouldFlush(
            ForwardingBatchPolicy.FlushAtBytes,
            TimeSpan.Zero));
    }

    [Fact]
    public void ShouldFlush_WhenMaximumPacketDelayExpires()
    {
        Assert.True(ForwardingBatchPolicy.ShouldFlush(
            128,
            ForwardingBatchPolicy.MaximumQueueAge));
    }

    [Fact]
    public void ShouldNotFlushEmptyQueue()
    {
        Assert.False(ForwardingBatchPolicy.ShouldFlush(
            0,
            TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void ShouldNotFlushSmallRecentBatch()
    {
        Assert.False(ForwardingBatchPolicy.ShouldFlush(
            128,
            TimeSpan.FromTicks(1)));
    }

    [Fact]
    public void QueueCapacityCanHoldSeveralFlushBatches()
    {
        Assert.True(ForwardingBatchPolicy.QueueCapacityBytes >
                    ForwardingBatchPolicy.FlushAtBytes * 4);
    }
}
