using Lantern.App.Services;
using Xunit;

namespace Lantern.App.Tests;

public sealed class PacketInjectionPolicyTests
{
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void ShouldUseNativeSendQueue_PacedTrafficAlwaysUsesDirectInjection(
        bool isPaced,
        bool hardwareAccelerated,
        bool expected)
    {
        Assert.Equal(
            expected,
            PacketInjectionPolicy.ShouldUseNativeSendQueue(isPaced, hardwareAccelerated));
    }
}