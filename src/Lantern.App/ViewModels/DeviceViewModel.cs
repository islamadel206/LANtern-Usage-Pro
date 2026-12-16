using System.ComponentModel;
using System.Runtime.CompilerServices;
using Lantern.Core.Devices;
using Lantern.Core.Settings;

namespace Lantern.App.ViewModels;

public sealed class DeviceViewModel : INotifyPropertyChanged
{
    private readonly Func<DeviceViewModel, Task> changed;
    private string ipAddress = string.Empty;
    private string macAddress = string.Empty;
    private string displayName = "Unknown device";
    private string automaticName = "Unknown device";
    private string? hostName;
    private System.Net.NetworkInformation.PhysicalAddress? physicalAddress;
    private string? alias;
    private string downloadRate = "0 B/s";
    private string uploadRate = "0 B/s";
    private double downloadBytesPerSecond;
    private double uploadBytesPerSecond;
    private double totalRate;
    private int downloadLimit;
    private int uploadLimit;
    private bool pauseInternet;
    private bool isProtected;
    private bool isLocalDevice;
#if WINDOWS
    private DeviceKind deviceIconKind = DeviceKind.Unknown;
#endif
    private bool isOnline = true;
    private string protectedReason = string.Empty;
    private long todayUsageBytes;

    public DeviceViewModel(Func<DeviceViewModel, Task> changed)
    {
        this.changed = changed;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string IpAddress
    {
        get => ipAddress;
        private set => SetField(ref ipAddress, value);
    }

    public string MacAddress
    {
        get => macAddress;
        private set => SetField(ref macAddress, value);
    }

    public string MacKey { get; private set; } = string.Empty;

    public string DisplayName
    {
        get => displayName;
        private set
        {
            if (SetField(ref displayName, value))
            {
                OnPropertyChanged(nameof(EditableName));
#if WINDOWS
                RefreshDeviceIcon();
#endif
            }
        }
    }

    public string? Alias => alias;

#if WINDOWS
    public DeviceKind DeviceType => deviceIconKind;

    public System.Windows.Media.Geometry DeviceIconGeometry =>
        DeviceIconCatalog.GetGeometry(deviceIconKind);

    public string DeviceTypeLabel => deviceIconKind switch
    {
        DeviceKind.Desktop => "Computer",
        DeviceKind.Laptop => "Laptop",
        DeviceKind.Mobile => "Mobile",
        DeviceKind.Tablet => "Tablet",
        DeviceKind.Television => "TV",
        DeviceKind.Router => "Router",
        DeviceKind.Printer => "Printer",
        DeviceKind.Console => "Console",
        DeviceKind.Camera => "Camera",
        DeviceKind.Speaker => "Speaker",
        DeviceKind.Watch => "Watch",
        DeviceKind.SmartHome => "Smart home",
        _ => "Unknown device",
    };
#endif

    public string EditableName
    {
        get => DisplayName;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(alias, normalized, StringComparison.Ordinal))
            {
                return;
            }

            alias = normalized;
            OnPropertyChanged(nameof(Alias));
            DisplayName = alias ?? automaticName;
            _ = changed(this);
        }
    }

    public string DownloadRate
    {
        get => downloadRate;
        private set => SetField(ref downloadRate, value);
    }

    public string UploadRate
    {
        get => uploadRate;
        private set => SetField(ref uploadRate, value);
    }

    public double DownloadBytesPerSecond
    {
        get => downloadBytesPerSecond;
        private set => SetField(ref downloadBytesPerSecond, value);
    }

    public double UploadBytesPerSecond
    {
        get => uploadBytesPerSecond;
        private set => SetField(ref uploadBytesPerSecond, value);
    }

    public double TotalRate
    {
        get => totalRate;
        private set => SetField(ref totalRate, value);
    }

    /// <summary>Download cap displayed in decimal MB/s. Zero means unlimited.</summary>
    public double DownloadLimitMegabytesPerSecond
    {
        get => downloadLimit / 1_000D;
        set => DownloadLimit = ToKiloBytesPerSecond(value);
    }

    /// <summary>Upload cap displayed in decimal MB/s. Zero means unlimited.</summary>
    public double UploadLimitMegabytesPerSecond
    {
        get => uploadLimit / 1_000D;
        set => UploadLimit = ToKiloBytesPerSecond(value);
    }

    /// <summary>Current download cap, shown as KB/s below 1 MB/s and MB/s at or above it.</summary>
    public double DownloadLimitDisplayValue
    {
        get => Lantern.Core.Control.SpeedLimitDisplay.ToDisplayValue(downloadLimit);
        set => DownloadLimit = Lantern.Core.Control.SpeedLimitDisplay.FromDisplayValue(value, downloadLimit);
    }

    public string DownloadLimitUnit => Lantern.Core.Control.SpeedLimitDisplay.GetUnit(downloadLimit);

    /// <summary>Current upload cap, shown as KB/s below 1 MB/s and MB/s at or above it.</summary>
    public double UploadLimitDisplayValue
    {
        get => Lantern.Core.Control.SpeedLimitDisplay.ToDisplayValue(uploadLimit);
        set => UploadLimit = Lantern.Core.Control.SpeedLimitDisplay.FromDisplayValue(value, uploadLimit);
    }

    public string UploadLimitUnit => Lantern.Core.Control.SpeedLimitDisplay.GetUnit(uploadLimit);

    public void AdjustDownloadLimit(int direction) =>
        DownloadLimit = Lantern.Core.Control.SpeedLimitDisplay.Adjust(downloadLimit, direction);

    public void AdjustUploadLimit(int direction) =>
        UploadLimit = Lantern.Core.Control.SpeedLimitDisplay.Adjust(uploadLimit, direction);

    public int DownloadLimit
    {
        get => downloadLimit;
        set
        {
            if (SetField(ref downloadLimit, Math.Max(0, value)))
            {
                OnPropertyChanged(nameof(DownloadLimitMegabytesPerSecond));
                OnPropertyChanged(nameof(DownloadLimitDisplayValue));
                OnPropertyChanged(nameof(DownloadLimitUnit));
                OnPropertyChanged(nameof(HasActiveRule));
                OnPropertyChanged(nameof(SpeedLimitStatus));
                _ = changed(this);
            }
        }
    }

    public int UploadLimit
    {
        get => uploadLimit;
        set
        {
            if (SetField(ref uploadLimit, Math.Max(0, value)))
            {
                OnPropertyChanged(nameof(UploadLimitMegabytesPerSecond));
                OnPropertyChanged(nameof(UploadLimitDisplayValue));
                OnPropertyChanged(nameof(UploadLimitUnit));
                OnPropertyChanged(nameof(HasActiveRule));
                OnPropertyChanged(nameof(SpeedLimitStatus));
                _ = changed(this);
            }
        }
    }

    public bool PauseInternet
    {
        get => pauseInternet;
        set
        {
            if (SetField(ref pauseInternet, value))
            {
                OnPropertyChanged(nameof(HasActiveRule));
                OnPropertyChanged(nameof(InternetStateText));
                _ = changed(this);
            }
        }
    }

    public string InternetStateText => PauseInternet ? "Paused" : "Active";

    public bool IsProtected
    {
        get => isProtected;
        private set
        {
            if (SetField(ref isProtected, value))
            {
                OnPropertyChanged(nameof(CanControl));
                OnPropertyChanged(nameof(HasActiveRule));
            }
        }
    }

    public bool IsLocalDevice
    {
        get => isLocalDevice;
        private set
        {
            if (SetField(ref isLocalDevice, value))
            {
                OnPropertyChanged(nameof(CanControl));
                OnPropertyChanged(nameof(HasActiveRule));
            }
        }
    }

    public bool CanControl => !IsProtected && !IsLocalDevice;

    public bool IsOnline
    {
        get => isOnline;
        private set => SetField(ref isOnline, value);
    }

    public bool HasActiveRule =>
        CanControl && (PauseInternet || DownloadLimit > 0 || UploadLimit > 0);

    public bool HasSpeedLimit => DownloadLimit > 0 || UploadLimit > 0;

    public string SpeedLimitStatus => HasSpeedLimit ? "Speed caps active" : "Unlimited";

    public long TodayUsageBytes
    {
        get => todayUsageBytes;
        private set
        {
            if (SetField(ref todayUsageBytes, Math.Max(0, value)))
            {
                OnPropertyChanged(nameof(TodayUsageText));
            }
        }
    }

    public string TodayUsageText => FormatBytes(TodayUsageBytes);

    public void SetTodayUsage(long totalBytes) => TodayUsageBytes = totalBytes;

    public string ProtectedReason
    {
        get => protectedReason;
        private set => SetField(ref protectedReason, value);
    }

    public void Initialize(
        DeviceSnapshot snapshot,
        DevicePreferences? preferences,
        bool isProtectedDevice,
        string protectedDeviceReason,
        bool isLocalDevice = false)
    {
        IsLocalDevice = isLocalDevice;
        MacKey = snapshot.MacAddress.ToString();
        MacAddress = FormatMac(MacKey);
        alias = string.IsNullOrWhiteSpace(preferences?.Alias) ? null : preferences.Alias.Trim();
        downloadLimit = preferences?.DownloadLimitEnabled == true
            ? Math.Max(0, preferences.DownloadKiloBytesPerSecond)
            : 0;
        uploadLimit = preferences?.UploadLimitEnabled == true
            ? Math.Max(0, preferences.UploadKiloBytesPerSecond)
            : 0;
        pauseInternet = !isProtectedDevice && (preferences?.PauseInternet ?? false);
        OnPropertyChanged(nameof(DownloadLimit));
        OnPropertyChanged(nameof(UploadLimit));
        OnPropertyChanged(nameof(DownloadLimitMegabytesPerSecond));
        OnPropertyChanged(nameof(UploadLimitMegabytesPerSecond));
        OnPropertyChanged(nameof(DownloadLimitDisplayValue));
        OnPropertyChanged(nameof(DownloadLimitUnit));
        OnPropertyChanged(nameof(UploadLimitDisplayValue));
        OnPropertyChanged(nameof(UploadLimitUnit));
        OnPropertyChanged(nameof(SpeedLimitStatus));
        OnPropertyChanged(nameof(PauseInternet));
        OnPropertyChanged(nameof(HasActiveRule));
        IsProtected = isProtectedDevice;
        ProtectedReason = protectedDeviceReason;
        Update(snapshot, preferences?.Alias);
    }

    public void Update(DeviceSnapshot snapshot, string? alias)
    {
        IpAddress = snapshot.IpAddress.ToString();
        if (this.alias is null && !string.IsNullOrWhiteSpace(alias))
        {
            this.alias = alias.Trim();
            OnPropertyChanged(nameof(Alias));
        }

        hostName = snapshot.HostName;
        physicalAddress = snapshot.MacAddress;
        var identity = DeviceClassifier.Identify(null, hostName, physicalAddress, IsLocalDevice);
        automaticName = !string.IsNullOrWhiteSpace(hostName)
            ? identity.FriendlyName
            : $"{identity.FriendlyName} #{LastOctet(IpAddress)}";
        DisplayName = this.alias ?? automaticName;
#if WINDOWS
        RefreshDeviceIcon();
#endif
        DownloadBytesPerSecond = snapshot.DownloadBytesPerSecond;
        UploadBytesPerSecond = snapshot.UploadBytesPerSecond;
        DownloadRate = FormatRate(snapshot.DownloadBytesPerSecond);
        UploadRate = FormatRate(snapshot.UploadBytesPerSecond);
        TotalRate = snapshot.TotalBytesPerSecond;
    }

    private static string LastOctet(string ip)
    {
        var dot = ip.LastIndexOf('.');
        return dot >= 0 && dot < ip.Length - 1 ? ip[(dot + 1)..] : ip;
    }

#if WINDOWS
    private void RefreshDeviceIcon()
    {
        var next = DeviceClassifier.Identify(alias, hostName, physicalAddress, IsLocalDevice).Kind;
        if (next != deviceIconKind)
        {
            deviceIconKind = next;
            OnPropertyChanged(nameof(DeviceType));
            OnPropertyChanged(nameof(DeviceTypeLabel));
            OnPropertyChanged(nameof(DeviceIconGeometry));
        }
    }
#endif

    public void SetDeviceRole(
        bool isProtectedDevice,
        string protectedDeviceReason,
        bool isLocalDevice = false)
    {
        IsLocalDevice = isLocalDevice;
        IsProtected = isProtectedDevice;
        ProtectedReason = protectedDeviceReason;
#if WINDOWS
        RefreshDeviceIcon();
#endif
    }

    public void SetPresence(bool online)
    {
        IsOnline = online;
        if (!IsProtected)
        {
            ProtectedReason = online ? "Online" : "Offline";
        }
    }

    public static string FormatRate(double bytesPerSecond)
    {
        return bytesPerSecond switch
        {
            >= 1_000_000 => $"{bytesPerSecond / 1_000_000:0.0} MB/s",
            >= 1_000 => $"{bytesPerSecond / 1_000:0.0} KB/s",
            _ => $"{bytesPerSecond:0} B/s",
        };
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1_000_000_000 => $"{bytes / 1_000_000_000D:0.##} GB",
        >= 1_000_000 => $"{bytes / 1_000_000D:0.##} MB",
        >= 1_000 => $"{bytes / 1_000D:0.##} KB",
        _ => $"{bytes} B",
    };

    private static int ToKiloBytesPerSecond(double megabytesPerSecond)
    {
        if (!double.IsFinite(megabytesPerSecond) || megabytesPerSecond <= 0)
        {
            return 0;
        }

        var kiloBytesPerSecond = Math.Round(
            megabytesPerSecond * 1_000D,
            MidpointRounding.AwayFromZero);
        return kiloBytesPerSecond >= int.MaxValue
            ? int.MaxValue
            : (int)kiloBytesPerSecond;
    }

    private static string FormatMac(string value) =>
        string.Join(":", Enumerable.Range(0, 6).Select(index => value.Substring(index * 2, 2)));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
