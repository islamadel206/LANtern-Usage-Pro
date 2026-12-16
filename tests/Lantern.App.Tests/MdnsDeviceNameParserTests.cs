using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using Lantern.App.Services;
using Xunit;

namespace Lantern.App.Tests;

public sealed class MdnsDeviceNameParserTests
{
    [Theory]
    [InlineData("_device-info._tcp.local", "Islam-iPhone._device-info._tcp.local", "Islam-iPhone")]
    [InlineData("_googlecast._tcp.local", "Living-Room-TV._googlecast._tcp.local", "Living-Room-TV")]
    [InlineData("_airplay._tcp.local", "Family-iPad._airplay._tcp.local", "Family-iPad")]
    public void TryParse_ReturnsFriendlyNamesFromDeviceServiceAdvertisements(
        string service,
        string instance,
        string expectedName)
    {
        var frame = BuildPtrResponse(service, instance);

        var parsed = MdnsDeviceNameParser.TryParse(frame, out var name);

        Assert.True(parsed);
        Assert.Equal(expectedName, name);
    }

    [Fact]
    public void TryParse_LabelsAndroidTvServiceInstancesAsTelevisions()
    {
        var frame = BuildPtrResponse(
            "_androidtvremote2._tcp.local",
            "Living-Room._androidtvremote2._tcp.local");

        var parsed = MdnsDeviceNameParser.TryParse(frame, out var name);

        Assert.True(parsed);
        Assert.Equal("Living-Room TV", name);
    }

    [Fact]
    public void TryParse_RejectsNonMdnsAndMalformedPackets()
    {
        Assert.False(MdnsDeviceNameParser.TryParse(new byte[80], out _));
        var frame = BuildPtrResponse(
            "_device-info._tcp.local",
            "Islam-iPhone._device-info._tcp.local");
        frame[14 + 20 + 8 + 2] = 0;
        frame[14 + 20 + 8 + 3] = 0;
        Assert.False(MdnsDeviceNameParser.TryParse(frame, out _));
    }

    private static byte[] BuildPtrResponse(string service, string instance)
    {
        using var dns = new MemoryStream();
        WriteU16(dns, 0);
        WriteU16(dns, 0x8400);
        WriteU16(dns, 0);
        WriteU16(dns, 1);
        WriteU16(dns, 0);
        WriteU16(dns, 0);
        WriteName(dns, service);
        WriteU16(dns, 12);
        WriteU16(dns, 1);
        WriteU32(dns, 120);
        using var rdata = new MemoryStream();
        WriteName(rdata, instance);
        var recordData = rdata.ToArray();
        WriteU16(dns, (ushort)recordData.Length);
        dns.Write(recordData);
        var dnsBytes = dns.ToArray();

        var udpLength = 8 + dnsBytes.Length;
        var ipLength = 20 + udpLength;
        var frame = new byte[14 + ipLength];
        new byte[] { 0x01, 0x00, 0x5e, 0x00, 0x00, 0xfb }.CopyTo(frame, 0);
        PhysicalAddress.Parse("AABBCCDDEEFF").GetAddressBytes().CopyTo(frame, 6);
        frame[12] = 0x08;
        frame[13] = 0x00;
        var ip = 14;
        frame[ip] = 0x45;
        frame[ip + 2] = (byte)(ipLength >> 8);
        frame[ip + 3] = (byte)ipLength;
        frame[ip + 8] = 255;
        frame[ip + 9] = 17;
        IPAddress.Parse("192.168.31.100").GetAddressBytes().CopyTo(frame, ip + 12);
        IPAddress.Parse("224.0.0.251").GetAddressBytes().CopyTo(frame, ip + 16);
        var udp = ip + 20;
        frame[udp] = 0x14;
        frame[udp + 1] = 0xe9;
        frame[udp + 2] = 0x14;
        frame[udp + 3] = 0xe9;
        frame[udp + 4] = (byte)(udpLength >> 8);
        frame[udp + 5] = (byte)udpLength;
        dnsBytes.CopyTo(frame, udp + 8);
        return frame;
    }

    private static void WriteName(Stream stream, string name)
    {
        foreach (var label in name.Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }

        stream.WriteByte(0);
    }

    private static void WriteU16(Stream stream, ushort value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static void WriteU32(Stream stream, uint value)
    {
        stream.WriteByte((byte)(value >> 24));
        stream.WriteByte((byte)(value >> 16));
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }
}
