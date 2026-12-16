using Lantern.Core.Devices;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Lantern.Core.Usage;

namespace Lantern.App.ViewModels;

/// <summary>One of the three blocks (today / week / month) shown on a device card.</summary>
public sealed class UsagePeriodViewModel : INotifyPropertyChanged
{
    private readonly Func<double> readQuota;
    private readonly Action<double> writeQuota;
    private string usedText = "0 B";
    private string limitText = "No limit";
    private double percent;
    private bool isFull;

    public UsagePeriodViewModel(string label, Func<double> readQuota, Action<double> writeQuota)
    {
        Label = label;
        this.readQuota = readQuota;
        this.writeQuota = writeQuota;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Label { get; }

    public string UsedText
    {
        get => usedText;
        private set => SetField(ref usedText, value);
    }

    public string LimitText
    {
        get => limitText;
        private set => SetField(ref limitText, value);
    }

    /// <summary>0-100, how much of the allowance is used (0 when there is no limit).</summary>
    public double Percent
    {
        get => percent;
        private set => SetField(ref percent, value);
    }

    public bool IsFull
    {
        get => isFull;
        private set => SetField(ref isFull, value);
    }

    /// <summary>The allowance in GB that the person types in. 0 means no limit.</summary>
    public double QuotaGb
    {
        get => readQuota();
        set
        {
            writeQuota(value);
            OnPropertyChanged();
        }
    }

    public void RefreshQuota() => OnPropertyChanged(nameof(QuotaGb));

    /// <summary>Changes the quota using a step that grows with its current size.</summary>
    public void AdjustQuota(int direction)
    {
        if (direction == 0)
        {
            return;
        }

        var current = Math.Max(0, QuotaGb);
        var step = current < 10 ? 0.1 : current < 100 ? 1 : 10;
        QuotaGb = Math.Round(
            Math.Clamp(current + Math.Sign(direction) * step, 0, 1_000_000),
            2,
            MidpointRounding.AwayFromZero);
    }

    public void Update(long usedBytes, long limitBytes)
    {
        UsedText = UsageUnits.Format(usedBytes);
        LimitText = limitBytes > 0 ? $"of {UsageUnits.Format(limitBytes)}" : "No limit";
        Percent = limitBytes > 0
            ? Math.Min(100D, usedBytes * 100D / limitBytes)
            : 0;
        IsFull = limitBytes > 0 && usedBytes >= limitBytes;
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        OnPropertyChanged(propertyName);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>One device card on the Usage page: identity, usage per period, and its allowance.</summary>
public sealed class DeviceUsageViewModel : INotifyPropertyChanged
{
    private readonly Func<DeviceUsageViewModel, Task> changed;
    private readonly Func<DeviceUsageViewModel, string, Task> renamed;
    private string displayName = string.Empty;
    private string details = string.Empty;
    private string statusText = "No limit";
    private bool isExceeded;
    private bool isOnline;
    private double dailyQuotaGb;
    private double weeklyQuotaGb;
    private double monthlyQuotaGb;
    private bool throttleInsteadOfBlock;
    private int throttleKiloBytesPerSecond;
    private bool isLocalDevice;
#if WINDOWS
    private DeviceKind deviceIconKind = DeviceKind.Unknown;
#endif

    public DeviceUsageViewModel(
        string macKey,
        Func<DeviceUsageViewModel, Task> changed,
        Func<DeviceUsageViewModel, string, Task> renamed)
    {
        MacKey = macKey;
        this.changed = changed;
        this.renamed = renamed;
        Periods =
        [
            new UsagePeriodViewModel("TODAY", () => DailyQuotaGb, value => DailyQuotaGb = value),
            new UsagePeriodViewModel("THIS WEEK", () => WeeklyQuotaGb, value => WeeklyQuotaGb = value),
            new UsagePeriodViewModel("THIS MONTH", () => MonthlyQuotaGb, value => MonthlyQuotaGb = value),
        ];
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string MacKey { get; }

    public IReadOnlyList<UsagePeriodViewModel> Periods { get; }

#if WINDOWS
    public DeviceKind DeviceType => deviceIconKind;

    public System.Windows.Media.Geometry DeviceIconGeometry =>
        DeviceIconCatalog.GetGeometry(deviceIconKind);
#endif

    /// <summary>The device name. Typing a new one saves it as the device's alias.</summary>
    public string DisplayName
    {
        get => displayName;
        set
        {
            var trimmed = (value ?? string.Empty).Trim();
            if (trimmed.Length == 0 || string.Equals(displayName, trimmed, StringComparison.Ordinal))
            {
                OnPropertyChanged();
                return;
            }

            displayName = trimmed;
            OnPropertyChanged();
#if WINDOWS
            RefreshDeviceIcon();
#endif
            _ = renamed(this, trimmed);
        }
    }

    public string Details
    {
        get => details;
        private set => SetField(ref details, value);
    }

    public string StatusText
    {
        get => statusText;
        private set => SetField(ref statusText, value);
    }

    public bool IsExceeded
    {
        get => isExceeded;
        private set => SetField(ref isExceeded, value);
    }

    public bool IsOnline
    {
        get => isOnline;
        private set => SetField(ref isOnline, value);
    }

    public double DailyQuotaGb
    {
        get => dailyQuotaGb;
        set => SetQuotaField(ref dailyQuotaGb, SanitizeGb(value));
    }

    public double WeeklyQuotaGb
    {
        get => weeklyQuotaGb;
        set => SetQuotaField(ref weeklyQuotaGb, SanitizeGb(value));
    }

    public double MonthlyQuotaGb
    {
        get => monthlyQuotaGb;
        set => SetQuotaField(ref monthlyQuotaGb, SanitizeGb(value));
    }

    public bool ThrottleInsteadOfBlock
    {
        get => throttleInsteadOfBlock;
        set => SetQuotaField(ref throttleInsteadOfBlock, value);
    }

    public int ThrottleKiloBytesPerSecond
    {
        get => throttleKiloBytesPerSecond;
        set
        {
            if (SetField(ref throttleKiloBytesPerSecond, Math.Clamp(value, 0, 10_000_000)))
            {
                OnPropertyChanged(nameof(ThrottleSpeedDisplayValue));
                OnPropertyChanged(nameof(ThrottleSpeedUnit));
                _ = changed(this);
            }
        }
    }

    public double ThrottleSpeedDisplayValue
    {
        get => Lantern.Core.Control.SpeedLimitDisplay.ToDisplayValue(throttleKiloBytesPerSecond);
        set => ThrottleKiloBytesPerSecond =
            Lantern.Core.Control.SpeedLimitDisplay.FromDisplayValue(value, throttleKiloBytesPerSecond);
    }

    public string ThrottleSpeedUnit =>
        Lantern.Core.Control.SpeedLimitDisplay.GetUnit(throttleKiloBytesPerSecond);

    public bool IsLocalDevice
    {
        get => isLocalDevice;
        private set
        {
            if (SetField(ref isLocalDevice, value))
            {
                OnPropertyChanged(nameof(CanEditQuota));
#if WINDOWS
                RefreshDeviceIcon();
#endif
            }
        }
    }

    public bool CanEditQuota => !IsLocalDevice;

    public void SetLocalDevice(bool value) => IsLocalDevice = value;

    public void AdjustThrottleSpeed(int direction)
    {
        if (CanEditQuota)
        {
            ThrottleKiloBytesPerSecond =
                Lantern.Core.Control.SpeedLimitDisplay.Adjust(throttleKiloBytesPerSecond, direction);
        }
    }

    public QuotaAction Action =>
        ThrottleInsteadOfBlock ? QuotaAction.Throttle : QuotaAction.Block;

    /// <summary>Loads saved quota values without triggering a save.</summary>
    public void LoadQuota(
        double daily,
        double weekly,
        double monthly,
        QuotaAction action,
        int throttleKbps)
    {
        dailyQuotaGb = SanitizeGb(daily);
        weeklyQuotaGb = SanitizeGb(weekly);
        monthlyQuotaGb = SanitizeGb(monthly);
        throttleInsteadOfBlock = action == QuotaAction.Throttle;
        throttleKiloBytesPerSecond = Math.Max(0, throttleKbps);
        foreach (var period in Periods)
        {
            period.RefreshQuota();
        }

        OnPropertyChanged(nameof(ThrottleInsteadOfBlock));
        OnPropertyChanged(nameof(ThrottleKiloBytesPerSecond));
        OnPropertyChanged(nameof(ThrottleSpeedDisplayValue));
        OnPropertyChanged(nameof(ThrottleSpeedUnit));
    }

    /// <summary>Updates what is shown about the device (not the name while it is being edited).</summary>
    public void SetIdentity(string name, string ip, string mac, bool online)
    {
        if (!string.Equals(displayName, name, StringComparison.Ordinal))
        {
            displayName = name;
            OnPropertyChanged(nameof(DisplayName));
        }

#if WINDOWS
        RefreshDeviceIcon();
#endif
        Details = string.IsNullOrWhiteSpace(ip) ? mac : $"{ip}   ·   {mac}";
        IsOnline = online;
    }

#if WINDOWS
    private void RefreshDeviceIcon()
    {
        System.Net.NetworkInformation.PhysicalAddress.TryParse(MacKey, out var parsedMac);
        var next = DeviceClassifier.Identify(displayName, null, parsedMac, IsLocalDevice).Kind;
        if (next != deviceIconKind)
        {
            deviceIconKind = next;
            OnPropertyChanged(nameof(DeviceType));
            OnPropertyChanged(nameof(DeviceIconGeometry));
        }
    }
#endif

    public void Update(QuotaProgress progress)
    {
        Periods[0].Update(progress.Today.TotalBytes, progress.Quota.DailyBytes);
        Periods[1].Update(progress.Week.TotalBytes, progress.Quota.WeeklyBytes);
        Periods[2].Update(progress.Month.TotalBytes, progress.Quota.MonthlyBytes);
        IsExceeded = progress.Enforcement.IsExceeded;
        StatusText = progress.Enforcement.State switch
        {
            QuotaState.Blocked =>
                $"Cut off: {PeriodName(progress.Enforcement.Period)} quota used up",
            QuotaState.Throttled =>
                $"Slowed to {Lantern.Core.Control.SpeedLimitDisplay.ToDisplayValue(progress.Enforcement.ThrottleKiloBytesPerSecond):0.##} {Lantern.Core.Control.SpeedLimitDisplay.GetUnit(progress.Enforcement.ThrottleKiloBytesPerSecond)}: {PeriodName(progress.Enforcement.Period)} quota used up",
            _ => progress.Quota.HasLimit ? "Within quota" : "No limit set",
        };
    }

    private static string PeriodName(UsagePeriod? period) =>
        period switch
        {
            UsagePeriod.Today => "daily",
            UsagePeriod.Week => "weekly",
            UsagePeriod.Month => "monthly",
            _ => "data",
        };

    private static double SanitizeGb(double value) =>
        double.IsNaN(value) || double.IsInfinity(value) || value < 0
            ? 0
            : Math.Round(Math.Min(value, 1_000_000), 3);

    private void SetQuotaField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (SetField(ref field, value, propertyName))
        {
            _ = changed(this);
        }
    }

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

/// <summary>An entry of the usage chart's device picker ("All devices" has no MAC).</summary>
public sealed class UsageChartChoice : INotifyPropertyChanged
{
    private string name;

    public UsageChartChoice(string? macKey, string name)
    {
        MacKey = macKey;
        this.name = name;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string? MacKey { get; }

    public string Name
    {
        get => name;
        set
        {
            if (!string.Equals(name, value, StringComparison.Ordinal))
            {
                name = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        }
    }
}
