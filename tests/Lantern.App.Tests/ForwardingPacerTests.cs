using System.Diagnostics;
using System.Net.NetworkInformation;
using Lantern.App.Services;
using Lantern.Core.Control;
using Xunit;

namespace Lantern.App.Tests;

public sealed class ForwardingPacerTests
{
    private const string DeviceA = "E261190DBD54";
    private const string DeviceB = "0E4F69CCE4F0";
    private static readonly PhysicalAddress MacA = PhysicalAddress.Parse(DeviceA);
    private static readonly PhysicalAddress MacB = PhysicalAddress.Parse(DeviceB);

    [Fact]
    public async Task RunAsync_SendsFramesAtConfiguredRateInsteadOfDroppingThem()
    {
        var pacer = new ForwardingPacer();
        const int packetSize = 1_000;
        const int packetCount = 4;
        var sentBytes = 0;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var stopwatch = Stopwatch.StartNew();

        var worker = pacer.RunAsync(
            (_, _, frame, _) => Interlocked.Add(ref sentBytes, frame.Length),
            () => Volatile.Read(ref sentBytes) >= packetSize * packetCount,
            cancellation.Token);

        for (var index = 0; index < packetCount; index++)
        {
            Assert.True(pacer.TryEnqueue(
                DeviceA,
                TrafficDirection.Download,
                kiloBytesPerSecond: 8,
                new byte[packetSize],
                packetSize,
                MacA));
        }

        await worker.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(packetSize * packetCount, sentBytes);
        Assert.True(
            stopwatch.Elapsed >= TimeSpan.FromMilliseconds(400),
            $"4 KB at 8 KB/s should take approximately 0.5 seconds, but took {stopwatch.Elapsed}.");
        Assert.Equal(0, pacer.QueuedBytes);
    }

    [Fact]
    public async Task RunAsync_PacesDevicesIndependently()
    {
        var pacer = new ForwardingPacer();
        const int packetSize = 1_000;
        const int packetCountPerDevice = 4;
        var sentByDevice = new int[2];
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var stopwatch = Stopwatch.StartNew();

        var worker = pacer.RunAsync(
            (_, _, frame, _) =>
            {
                var marker = frame[0];
                Interlocked.Add(ref sentByDevice[marker], frame.Length);
            },
            () => Volatile.Read(ref sentByDevice[0]) >= packetSize * packetCountPerDevice &&
                  Volatile.Read(ref sentByDevice[1]) >= packetSize * packetCountPerDevice,
            cancellation.Token);

        for (var index = 0; index < packetCountPerDevice; index++)
        {
            var a = new byte[packetSize];
            a[0] = 0;
            var b = new byte[packetSize];
            b[0] = 1;
            Assert.True(pacer.TryEnqueue(
                DeviceA, TrafficDirection.Download, 8, a, packetSize, MacA));
            Assert.True(pacer.TryEnqueue(
                DeviceB, TrafficDirection.Upload, 8, b, packetSize, MacB));
        }

        await worker.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(packetSize * packetCountPerDevice, sentByDevice[0]);
        Assert.Equal(packetSize * packetCountPerDevice, sentByDevice[1]);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromMilliseconds(900),
            "Independent clients should not be serialized behind one shared speed bucket.");
    }

    [Fact]
    public void TryEnqueue_RejectsExcessiveBacklogAndBoundsMemory()
    {
        var pacer = new ForwardingPacer();
        var packet = new byte[1_000];
        var accepted = 0;

        while (pacer.TryEnqueue(DeviceA, TrafficDirection.Download, 8, packet, packet.Length, MacA))
        {
            accepted++;
        }

        Assert.True(accepted > 0);
        Assert.True(pacer.GetQueuedBytes(DeviceA, TrafficDirection.Download) <= 4_000);
        Assert.True(pacer.QueuedBytes <= 16 * 1024 * 1024);
    }

    [Fact]
    public void ClearDevice_DropsOnlyThatDevicesPendingFrames()
    {
        var pacer = new ForwardingPacer();
        Assert.True(pacer.TryEnqueue(DeviceA, TrafficDirection.Download, 8, new byte[1_000], 1_000, MacA));
        Assert.True(pacer.TryEnqueue(DeviceB, TrafficDirection.Upload, 8, new byte[1_000], 1_000, MacB));

        pacer.ClearDevice(DeviceA);

        Assert.Equal(0, pacer.GetQueuedBytes(DeviceA, TrafficDirection.Download));
        Assert.Equal(1_000, pacer.GetQueuedBytes(DeviceB, TrafficDirection.Upload));
        Assert.Equal(1_000, pacer.QueuedBytes);
    }

    [Fact]
    public void Clear_DiscardsAllPendingFrames()
    {
        var pacer = new ForwardingPacer();
        Assert.True(pacer.TryEnqueue(DeviceA, TrafficDirection.Download, 8, new byte[1_000], 1_000, MacA));
        Assert.True(pacer.TryEnqueue(DeviceB, TrafficDirection.Upload, 8, new byte[1_000], 1_000, MacB));

        pacer.Clear();

        Assert.Equal(0, pacer.QueuedBytes);
    }
}
