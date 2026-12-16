namespace Lantern.App.Services;

/// <summary>
/// Bounds the amount of time a captured frame can wait in the native Npcap send queue.
/// Small batches reduce per-packet driver calls without creating long forwarding delays.
/// </summary>
public static class ForwardingBatchPolicy
{
    public const int QueueCapacityBytes = 2 * 1024 * 1024;
    public const int FlushAtBytes = 64 * 1024;
    public static TimeSpan MaximumQueueAge { get; } = TimeSpan.FromMilliseconds(2);

    public static bool ShouldFlush(int queuedBytes, TimeSpan queueAge) =>
        queuedBytes > 0 &&
        (queuedBytes >= FlushAtBytes || queueAge >= MaximumQueueAge);
}
