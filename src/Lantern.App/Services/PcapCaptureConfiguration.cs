using SharpPcap;

namespace Lantern.App.Services;

public static class PcapCaptureConfiguration
{
    private const int ForwardingMinimumCopyBytes = 16 * 1024;

    public static DeviceConfiguration CreateForArpDiscovery() =>
        Create(DeviceModes.Promiscuous, immediate: true, minimumCopyBytes: 0);

    public static DeviceConfiguration CreateForForwarding() =>
        Create(DeviceModes.None, immediate: false, minimumCopyBytes: ForwardingMinimumCopyBytes);

    private static DeviceConfiguration Create(
        DeviceModes mode,
        bool immediate,
        int minimumCopyBytes) =>
        new()
        {
            Mode = mode,
            // Keep the polling timeout short so low-volume traffic remains responsive.
            ReadTimeout = 1,
            Snaplen = 65_536,
            BufferSize = 16 * 1024 * 1024,
            KernelBufferSize = 16 * 1024 * 1024,
            MinToCopy = minimumCopyBytes,
            Immediate = immediate,
        };
}
