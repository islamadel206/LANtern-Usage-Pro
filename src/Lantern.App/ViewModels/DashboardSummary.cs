namespace Lantern.App.ViewModels;

public sealed record DashboardSummary(
    int ConnectedDevices,
    double DownloadBytesPerSecond,
    double UploadBytesPerSecond,
    int ActiveRules,
    string? TopDeviceName,
    double TopDeviceDownloadBytesPerSecond,
    double TopDeviceUploadBytesPerSecond,
    IReadOnlyList<DeviceTrafficSnapshot> DeviceTraffic)
{
    public TrafficSample ToTrafficSample(DateTimeOffset timestamp) =>
        new(
            timestamp,
            DownloadBytesPerSecond,
            UploadBytesPerSecond,
            TopDeviceName,
            TopDeviceDownloadBytesPerSecond,
            TopDeviceUploadBytesPerSecond,
            DeviceTraffic);

    public static DashboardSummary From(IEnumerable<DeviceViewModel> devices)
    {
        var observedDevices = devices
            .Where(device => device.CanControl || device.IsLocalDevice)
            .ToArray();
        var controllableClients = observedDevices
            .Where(device => device.CanControl)
            .ToArray();
        var topDevice = observedDevices
            .OrderByDescending(device => device.TotalRate)
            .FirstOrDefault();

        return new DashboardSummary(
            controllableClients.Length,
            observedDevices.Sum(device => device.DownloadBytesPerSecond),
            observedDevices.Sum(device => device.UploadBytesPerSecond),
            controllableClients.Count(device => device.HasActiveRule),
            topDevice?.DisplayName,
            topDevice?.DownloadBytesPerSecond ?? 0,
            topDevice?.UploadBytesPerSecond ?? 0,
            observedDevices
                .Select(device => new DeviceTrafficSnapshot(
                    device.DisplayName,
                    device.DownloadBytesPerSecond,
                    device.UploadBytesPerSecond))
                .OrderByDescending(device => device.TotalBytesPerSecond)
                .ToArray());
    }
}
