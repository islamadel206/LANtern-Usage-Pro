using System.Net.NetworkInformation;
using Lantern.App.Services;
using Xunit;

namespace Lantern.App.Tests;

public sealed class ForwardingCaptureFilterTests
{
    [Fact]
    public void ForAdapter_RestrictsCaptureToIpv4FramesUsingControllerMac()
    {
        var mac = PhysicalAddress.Parse("001122AABBCC");

        Assert.Equal("ip and ether host 00:11:22:aa:bb:cc", ForwardingCaptureFilter.ForAdapter(mac));
    }

    [Fact]
    public void ForAdapter_RejectsNonEthernetMacLengths()
    {
        var mac = PhysicalAddress.Parse("001122");

        Assert.Throws<ArgumentException>(() => ForwardingCaptureFilter.ForAdapter(mac));
    }
}