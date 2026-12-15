using System.Runtime.InteropServices;
using System.Text;

namespace Lantern.App.Services;

/// <summary>
/// Reads the connected Wi-Fi network name and access-point BSSID from the Windows WLAN API.
/// These values are read-only and are never stored or transmitted.
/// </summary>
internal static class WlanConnectionReader
{
    private const uint WlanClientVersion = 2;
    private const uint CurrentConnectionOpcode = 7;
    private const uint ConnectedState = 1;
    private const int MaximumSsidLength = 32;

    public sealed record ConnectionInfo(string Ssid, string? Bssid);

    public static ConnectionInfo? TryGetCurrentConnection(string interfaceId)
    {
        if (!Guid.TryParse(interfaceId, out var interfaceGuid))
        {
            return null;
        }

        IntPtr clientHandle = IntPtr.Zero;
        IntPtr data = IntPtr.Zero;

        try
        {
            var openStatus = WlanOpenHandle(
                WlanClientVersion,
                IntPtr.Zero,
                out _,
                out clientHandle);
            if (openStatus != 0 || clientHandle == IntPtr.Zero)
            {
                return null;
            }

            var queryStatus = WlanQueryInterface(
                clientHandle,
                ref interfaceGuid,
                CurrentConnectionOpcode,
                IntPtr.Zero,
                out _,
                out data,
                out _);
            if (queryStatus != 0 || data == IntPtr.Zero)
            {
                return null;
            }

            var attributes = Marshal.PtrToStructure<WlanConnectionAttributes>(data);
            if (attributes.InterfaceState != ConnectedState)
            {
                return null;
            }

            var association = attributes.AssociationAttributes;
            var ssid = association.Ssid;
            if (ssid.Length is 0 or > MaximumSsidLength ||
                ssid.Bytes is null ||
                ssid.Bytes.Length < ssid.Length)
            {
                return null;
            }

            var networkName = Encoding.UTF8.GetString(ssid.Bytes, 0, (int)ssid.Length)
                .TrimEnd('\0');
            if (networkName.Length == 0)
            {
                return null;
            }

            var bssid = association.Bssid is { Length: >= 6 }
                ? string.Join(':', association.Bssid.Take(6).Select(value => value.ToString("X2")))
                : null;

            return new ConnectionInfo(networkName, bssid);
        }
        catch (Exception exception) when (
            exception is DllNotFoundException or
                EntryPointNotFoundException or
                BadImageFormatException or
                MarshalDirectiveException or
                SEHException)
        {
            // A missing WLAN service/API must not prevent the adapter itself from being listed.
            return null;
        }
        finally
        {
            if (data != IntPtr.Zero)
            {
                WlanFreeMemory(data);
            }

            if (clientHandle != IntPtr.Zero)
            {
                _ = WlanCloseHandle(clientHandle, IntPtr.Zero);
            }
        }
    }

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern uint WlanOpenHandle(
        uint clientVersion,
        IntPtr reserved,
        out uint negotiatedVersion,
        out IntPtr clientHandle);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern uint WlanQueryInterface(
        IntPtr clientHandle,
        ref Guid interfaceGuid,
        uint opcode,
        IntPtr reserved,
        out uint dataSize,
        out IntPtr data,
        out uint opcodeValueType);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern uint WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern void WlanFreeMemory(IntPtr memory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanConnectionAttributes
    {
        public uint InterfaceState;
        public uint ConnectionMode;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string? ProfileName;

        public WlanAssociationAttributes AssociationAttributes;
        public WlanSecurityAttributes SecurityAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanAssociationAttributes
    {
        public Dot11Ssid Ssid;
        public uint BssType;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6, ArraySubType = UnmanagedType.U1)]
        public byte[]? Bssid;

        public uint PhyType;
        public uint PhyIndex;
        public uint SignalQuality;
        public uint ReceiveRate;
        public uint TransmitRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dot11Ssid
    {
        public uint Length;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaximumSsidLength, ArraySubType = UnmanagedType.U1)]
        public byte[]? Bytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanSecurityAttributes
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool SecurityEnabled;

        [MarshalAs(UnmanagedType.Bool)]
        public bool OneXEnabled;

        public uint AuthenticationAlgorithm;
        public uint CipherAlgorithm;
    }
}
