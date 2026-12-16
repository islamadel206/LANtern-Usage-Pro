using System.Net;
using Lantern.Core.Networking;

namespace Lantern.App.Services;

/// <summary>
/// Extracts friendly device names from mDNS/DNS-SD responses observed on the LAN.
/// It deliberately accepts only known device-oriented services rather than arbitrary
/// service names, so a printer queue or application name is not mistaken for a device.
/// </summary>
public static class MdnsDeviceNameParser
{
    private static readonly (string Suffix, int Priority, bool IsTelevision)[] DeviceServices =
    [
        ("_device-info._tcp.local", 120, false),
        ("_apple-mobdev2._tcp.local", 115, false),
        ("_companion-link._tcp.local", 110, false),
        ("_googlecast._tcp.local", 105, false),
        ("_airplay._tcp.local", 100, false),
        ("_raop._tcp.local", 95, false),
        ("_androidtvremote2._tcp.local", 95, true),
        ("_samsungmsf._tcp.local", 95, true),
        ("_mediaremotetv._tcp.local", 90, true),
        ("_spotify-connect._tcp.local", 85, false),
    ];

    public static bool TryParse(ReadOnlySpan<byte> frame, out string deviceName)
    {
        deviceName = string.Empty;
        if (!EthernetFrameCodec.TryParseIpv4(frame, out var ipv4))
        {
            return false;
        }

        var ipOffset = ipv4.HeaderOffset;
        var ipHeaderLength = (frame[ipOffset] & 0x0f) * 4;
        if (frame[ipOffset + 9] != 17)
        {
            return false;
        }

        var udpOffset = ipOffset + ipHeaderLength;
        if (frame.Length < udpOffset + 8)
        {
            return false;
        }

        var sourcePort = ReadUInt16(frame, udpOffset);
        var destinationPort = ReadUInt16(frame, udpOffset + 2);
        if (sourcePort != 5353 && destinationPort != 5353)
        {
            return false;
        }

        var udpLength = ReadUInt16(frame, udpOffset + 4);
        if (udpLength < 20 || udpOffset + udpLength > frame.Length)
        {
            return false;
        }

        var packet = frame.Slice(udpOffset + 8, udpLength - 8);
        if (packet.Length < 12 ||
            (ReadUInt16(packet, 2) & 0x8000) == 0)
        {
            return false;
        }

        var questionCount = ReadUInt16(packet, 4);
        var recordCount = (int)ReadUInt16(packet, 6) +
                          ReadUInt16(packet, 8) +
                          ReadUInt16(packet, 10);
        var offset = 12;
        for (var index = 0; index < questionCount; index++)
        {
            if (!TryReadName(packet, ref offset, out _) || offset + 4 > packet.Length)
            {
                return false;
            }

            offset += 4;
        }

        string? bestName = null;
        var bestPriority = 0;
        for (var index = 0; index < recordCount; index++)
        {
            if (!TryReadName(packet, ref offset, out var owner) || offset + 10 > packet.Length)
            {
                return false;
            }

            var type = ReadUInt16(packet, offset);
            var dataLength = ReadUInt16(packet, offset + 8);
            offset += 10;
            if (offset + dataLength > packet.Length)
            {
                return false;
            }

            var dataOffset = offset;
            string? candidate = null;
            var priority = 0;

            if (type == 12 &&
                TryReadName(packet, ref dataOffset, out var ptrTarget) &&
                TryExtractServiceInstance(ptrTarget, out candidate, out priority))
            {
                // PTR targets often carry the user-visible iPhone/TV name.
            }
            else if (type == 33 &&
                     dataLength >= 7 &&
                     TryExtractServiceInstance(owner, out candidate, out priority))
            {
                // SRV records are owned by the service instance, which is commonly
                // the exact friendly name shown by Apple and Google Cast devices.
                priority += 5;
            }
            else if (type == 16 &&
                     TryExtractServiceInstance(owner, out candidate, out priority))
            {
                priority += 3;
            }
            else if (type == 1 &&
                     owner.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            {
                candidate = owner[..^6].Split('.')[0];
                priority = 20;
            }

            if (candidate is not null &&
                priority > bestPriority &&
                IsUsableName(candidate))
            {
                bestName = candidate;
                bestPriority = priority;
            }

            offset += dataLength;
        }

        if (bestName is null)
        {
            return false;
        }

        deviceName = bestName;
        return true;
    }

    private static bool TryExtractServiceInstance(
        string fullName,
        out string? instanceName,
        out int priority)
    {
        instanceName = null;
        priority = 0;
        foreach (var service in DeviceServices)
        {
            var suffix = "." + service.Suffix;
            if (!fullName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = fullName[..^suffix.Length].TrimEnd('.');
            if (IsUsableName(value))
            {
                instanceName = service.IsTelevision &&
                               !value.Contains("tv", StringComparison.OrdinalIgnoreCase)
                    ? $"{value} TV"
                    : value;
                priority = service.Priority;
                return true;
            }
        }

        return false;
    }

    private static bool IsUsableName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var name = value.Trim().TrimEnd('.').Trim();
        return name.Length is > 0 and <= 63 &&
               !name.StartsWith('_') &&
               !name.Equals("local", StringComparison.OrdinalIgnoreCase) &&
               !IPAddress.TryParse(name, out _) &&
               name.All(character =>
                   !char.IsControl(character) &&
                   character is not '\\' and not '/');
    }

    private static bool TryReadName(
        ReadOnlySpan<byte> packet,
        ref int offset,
        out string name)
    {
        var labels = new List<string>();
        var cursor = offset;
        var resumeOffset = -1;
        var jumps = 0;
        while (cursor < packet.Length && jumps <= packet.Length)
        {
            var length = packet[cursor++];
            if (length == 0)
            {
                offset = resumeOffset >= 0 ? resumeOffset : cursor;
                name = string.Join('.', labels);
                return true;
            }

            if ((length & 0xc0) == 0xc0)
            {
                if (cursor >= packet.Length)
                {
                    break;
                }

                var pointer = ((length & 0x3f) << 8) | packet[cursor++];
                if (pointer >= packet.Length)
                {
                    break;
                }

                resumeOffset = resumeOffset >= 0 ? resumeOffset : cursor;
                cursor = pointer;
                jumps++;
                continue;
            }

            if ((length & 0xc0) != 0 || length > 63 || cursor + length > packet.Length)
            {
                break;
            }

            labels.Add(System.Text.Encoding.UTF8.GetString(packet.Slice(cursor, length)));
            cursor += length;
        }

        name = string.Empty;
        return false;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> bytes, int offset) =>
        (ushort)((bytes[offset] << 8) | bytes[offset + 1]);
}
