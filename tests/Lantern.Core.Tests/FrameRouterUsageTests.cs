using System.Net;
using System.Net.NetworkInformation;
using Lantern.Core.Control;
using Lantern.Core.Networking;
using Lantern.Core.Usage;

namespace Lantern.Core.Tests;

public sealed class FrameRouterUsageTests
{
    private static readonly PhysicalAddress LocalMac = PhysicalAddress.Parse("345A6063C052");
    private static readonly PhysicalAddress GatewayMac = PhysicalAddress.Parse("64644A380A15");
    private static readonly PhysicalAddress ClientMac = PhysicalAddress.Parse("E261190DBD54");
    private static readonly IPAddress LocalIp = IPAddress.Parse("192.168.31.247");
    private static readonly IPAddress ClientIp = IPAddress.Parse("192.168.31.61");

    [Fact]
    public void Route_CountsForwardedUploadAndDownloadAsIpBytes()
    {
        var policy = new TrafficPolicy();
        var router = CreateRouter(policy);

        var upload = router.Route(BuildFrame(LocalMac, ClientMac, ClientIp, IPAddress.Parse("1.1.1.1"), 100));
        var download = router.Route(BuildFrame(LocalMac, GatewayMac, IPAddress.Parse("1.1.1.1"), ClientIp, 1_000));

        Assert.Equal(FrameAction.Forward, upload.Action);
        Assert.Equal(FrameAction.Forward, download.Action);
        var totals = policy.Usage.GetTotals(ClientMac.ToString(), UsagePeriod.Today);
        Assert.Equal(120, totals.UploadBytes);
        Assert.Equal(1_020, totals.DownloadBytes);
    }

    [Fact]
    public void Route_QuotaReachedDropsTrafficAndStopsCounting()
    {
        var policy = new TrafficPolicy();
        policy.SetQuota(ClientMac.ToString(), new QuotaRule(DailyBytes: 500));
        var router = CreateRouter(policy);
        var frame = BuildFrame(LocalMac, ClientMac, ClientIp, IPAddress.Parse("8.8.8.8"), 300);

        Assert.Equal(FrameAction.Forward, router.Route(frame).Action); // 320 bytes used
        Assert.Equal(FrameAction.Forward, router.Route(frame).Action); // 640 bytes: quota reached
        Assert.Equal(FrameAction.Drop, router.Route(frame).Action);
        Assert.Equal(FrameAction.Drop, router.Route(frame).Action);

        Assert.Equal(640, policy.Usage.GetTotals(ClientMac.ToString(), UsagePeriod.Today).TotalBytes);
    }

    [Fact]
    public void Route_QuotaBlockAlsoAppliesWhenRateLimitsArePacedElsewhere()
    {
        var policy = new TrafficPolicy();
        policy.SetQuota(ClientMac.ToString(), new QuotaRule(DailyBytes: 100));
        var router = CreateRouter(policy, enforceRateLimits: false);
        var frame = BuildFrame(LocalMac, ClientMac, ClientIp, IPAddress.Parse("8.8.8.8"), 200);

        Assert.Equal(FrameAction.Forward, router.Route(frame).Action);
        Assert.Equal(FrameAction.Drop, router.Route(frame).Action);
    }

    [Fact]
    public void Route_ThrottleQuotaStillAppliesWhenRateLimitsArePacedElsewhere()
    {
        var policy = new TrafficPolicy();
        policy.SetQuota(
            ClientMac.ToString(),
            new QuotaRule(DailyBytes: 100, Action: QuotaAction.Throttle, ThrottleKiloBytesPerSecond: 1));
        var router = CreateRouter(policy, enforceRateLimits: false);
        var frame = BuildFrame(LocalMac, ClientMac, ClientIp, IPAddress.Parse("8.8.8.8"), 1_200);

        Assert.Equal(FrameAction.Forward, router.Route(frame).Action); // quota now exceeded
        Assert.Equal(FrameAction.Forward, router.Route(frame).Action); // uses the 1.5 KB burst
        Assert.Equal(FrameAction.Drop, router.Route(frame).Action); // beyond 1 KB/s
    }

    [Fact]
    public void Route_PausedDeviceUsesNoQuota()
    {
        var policy = new TrafficPolicy();
        policy.SetRule(ClientMac.ToString(), new TrafficRule(true, 0, 0));
        var router = CreateRouter(policy);

        router.Route(BuildFrame(LocalMac, ClientMac, ClientIp, IPAddress.Parse("8.8.8.8"), 300));

        Assert.Equal(0, policy.Usage.GetTotals(ClientMac.ToString(), UsagePeriod.Today).TotalBytes);
    }

    private static FrameRouter CreateRouter(TrafficPolicy policy, bool enforceRateLimits = true) =>
        new(
            LocalMac,
            LocalIp,
            GatewayMac,
            new Dictionary<IPAddress, PhysicalAddress> { [ClientIp] = ClientMac },
            policy,
            enforceRateLimits);

    private static byte[] BuildFrame(
        PhysicalAddress destinationMac,
        PhysicalAddress sourceMac,
        IPAddress sourceIp,
        IPAddress destinationIp,
        int payloadBytes)
    {
        var frame = new byte[14 + 20 + payloadBytes];
        destinationMac.GetAddressBytes().CopyTo(frame, 0);
        sourceMac.GetAddressBytes().CopyTo(frame, 6);
        frame[12] = 0x08;
        frame[13] = 0x00;
        frame[14] = 0x45;
        var totalLength = 20 + payloadBytes;
        frame[16] = (byte)(totalLength >> 8);
        frame[17] = (byte)totalLength;
        frame[22] = 64;
        frame[23] = 6;
        sourceIp.GetAddressBytes().CopyTo(frame, 26);
        destinationIp.GetAddressBytes().CopyTo(frame, 30);
        return frame;
    }
}
