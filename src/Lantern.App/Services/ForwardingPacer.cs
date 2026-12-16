using System.Diagnostics;
using System.Net.NetworkInformation;
using Lantern.Core.Control;

namespace Lantern.App.Services;

/// <summary>
/// Schedules per-device, per-direction traffic at a sustained byte rate.
/// Unlike the old token-bucket drop path, packets are held briefly and sent at
/// their due time. Queue sizes are bounded so a slow client cannot consume RAM.
/// </summary>
public sealed class ForwardingPacer
{
    private const int MaximumTotalQueuedBytes = 16 * 1024 * 1024;
    private const int MinimumPerFlowQueuedBytes = 4 * 1024;
    private const int MaximumPerFlowQueuedBytes = 512 * 1024;

    private readonly object sync = new();
    private readonly SemaphoreSlim signal = new(0, 1);
    private PriorityQueue<ScheduledFrame, long> queue = new();
    private readonly Dictionary<FlowKey, FlowState> flows = [];
    private readonly Dictionary<FlowKey, int> queuedBytesByFlow = [];
    private int queuedBytes;

    public int QueuedBytes
    {
        get
        {
            lock (sync)
            {
                return queuedBytes;
            }
        }
    }

    public int GetQueuedBytes(string macAddress, TrafficDirection direction)
    {
        var key = new FlowKey(TrafficPolicy.NormalizeMac(macAddress), direction);
        lock (sync)
        {
            return queuedBytesByFlow.GetValueOrDefault(key);
        }
    }

    public bool TryEnqueue(
        string macAddress,
        TrafficDirection direction,
        int kiloBytesPerSecond,
        byte[] frame,
        int meteredByteCount,
        PhysicalAddress clientMac)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(macAddress);
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(clientMac);
        if (meteredByteCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(meteredByteCount));
        }

        if (kiloBytesPerSecond <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(kiloBytesPerSecond));
        }

        if (frame.Length == 0)
        {
            return true;
        }

        var key = new FlowKey(TrafficPolicy.NormalizeMac(macAddress), direction);
        var bytesPerSecond = kiloBytesPerSecond * 1_000D;
        var flowQueueBudget = (int)Math.Clamp(
            Math.Ceiling(bytesPerSecond * 0.25D),
            MinimumPerFlowQueuedBytes,
            MaximumPerFlowQueuedBytes);

        lock (sync)
        {
            var currentFlowBytes = queuedBytesByFlow.GetValueOrDefault(key);
            if (queuedBytes + frame.Length > MaximumTotalQueuedBytes ||
                currentFlowBytes + frame.Length > flowQueueBudget)
            {
                return false;
            }

            var now = Stopwatch.GetTimestamp();
            if (!flows.TryGetValue(key, out var flow))
            {
                flow = new FlowState();
                flows.Add(key, flow);
            }

            // If the queue drained while the worker was busy, resume from now.
            var startAt = Math.Max(now, flow.NextDueTimestamp);
            var packetDuration = Math.Max(
                1L,
                (long)Math.Ceiling(frame.Length / bytesPerSecond * Stopwatch.Frequency));
            var dueAt = checked(startAt + packetDuration);
            flow.NextDueTimestamp = dueAt;

            var scheduled = new ScheduledFrame(
                key,
                clientMac,
                frame,
                meteredByteCount);
            queue.Enqueue(scheduled, dueAt);
            queuedBytes += frame.Length;
            queuedBytesByFlow[key] = currentFlowBytes + frame.Length;
            WakeWorker();
            return true;
        }
    }

    /// <summary>Removes pending packets for a device when its speed rule changes.</summary>
    public void ClearDevice(string macAddress)
    {
        var normalized = TrafficPolicy.NormalizeMac(macAddress);
        lock (sync)
        {
            var retained = new PriorityQueue<ScheduledFrame, long>();
            var retainedBytes = 0;
            foreach (var key in queuedBytesByFlow.Keys
                         .Where(key => key.MacAddress == normalized)
                         .ToArray())
            {
                queuedBytesByFlow.Remove(key);
            }

            foreach (var item in queue.UnorderedItems)
            {
                if (item.Element.Flow.MacAddress == normalized)
                {
                    continue;
                }

                retained.Enqueue(item.Element, item.Priority);
                retainedBytes += item.Element.Frame.Length;
                queuedBytesByFlow[item.Element.Flow] =
                    queuedBytesByFlow.GetValueOrDefault(item.Element.Flow) + item.Element.Frame.Length;
            }

            queue = retained;
            queuedBytes = retainedBytes;
            foreach (var key in flows.Keys.Where(key => key.MacAddress == normalized).ToArray())
            {
                flows.Remove(key);
            }

            WakeWorker();
        }
    }

    /// <summary>Discards pending packets during shutdown before ARP mappings are restored.</summary>
    public void Clear()
    {
        lock (sync)
        {
            queue.Clear();
            flows.Clear();
            queuedBytesByFlow.Clear();
            queuedBytes = 0;
            WakeWorker();
        }
    }

    public async Task RunAsync(
        Action<PhysicalAddress, TrafficDirection, byte[], int> send,
        Func<bool> stopRequested,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(stopRequested);

        while (!cancellationToken.IsCancellationRequested && !stopRequested())
        {
            ScheduledFrame? ready = null;
            TimeSpan? wait = null;

            lock (sync)
            {
                if (queue.TryPeek(out _, out var dueAt))
                {
                    var remainingTicks = dueAt - Stopwatch.GetTimestamp();
                    if (remainingTicks <= 0)
                    {
                        ready = queue.Dequeue();
                        queuedBytes -= ready.Frame.Length;
                        var flowBytes = queuedBytesByFlow.GetValueOrDefault(ready.Flow) -
                                        ready.Frame.Length;
                        if (flowBytes <= 0)
                        {
                            queuedBytesByFlow.Remove(ready.Flow);
                        }
                        else
                        {
                            queuedBytesByFlow[ready.Flow] = flowBytes;
                        }
                    }
                    else
                    {
                        wait = TimeSpan.FromSeconds(remainingTicks / (double)Stopwatch.Frequency);
                    }
                }
            }

            if (ready is not null)
            {
                if (!stopRequested())
                {
                    send(
                        ready.ClientMac,
                        ready.Flow.Direction,
                        ready.Frame,
                        ready.MeteredByteCount);
                }

                continue;
            }

            try
            {
                if (wait is { } delay)
                {
                    await signal.WaitAsync(delay, cancellationToken);
                }
                else
                {
                    await signal.WaitAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private void WakeWorker()
    {
        if (signal.CurrentCount == 0)
        {
            signal.Release();
        }
    }

    private readonly record struct FlowKey(string MacAddress, TrafficDirection Direction);

    private sealed class FlowState
    {
        public long NextDueTimestamp { get; set; }
    }

    private sealed record ScheduledFrame(
        FlowKey Flow,
        PhysicalAddress ClientMac,
        byte[] Frame,
        int MeteredByteCount);
}
